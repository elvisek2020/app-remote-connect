using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Threading.Channels;
using RemoteApps.Kit;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages;
using Renci.SshNet.Messages.Connection;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh;

/// <summary>
/// Shell na vlastním kanálu spojení. `ShellStream` z SSH.NET na to nestačí: serveru dovolí poslat 2 GB dopředu a všechno
/// drží v paměti, zahazuje chybový výstup a nerozliší konec shellu od ztraceného spojení.
/// </summary>
internal sealed class SshTerminal : ITerminalSession
{
    /// <summary>Kolik smí server poslat napřed, než si to někdo přečte. Tím je omezená i paměť.</summary>
    internal const int Window = 2 * 1024 * 1024;
    private const int MaximumPacket = 32 * 1024;
    /// <summary>Číslo kanálu na naší straně; jiný v tomhle spojení není.</summary>
    private const uint LocalChannel = 0;

    private readonly SshConnection _connection;
    private readonly SshTimeouts _timeouts;
    private readonly CancellationTokenSource _closed = new();
    private readonly Pipe _output = new(new(pauseWriterThreshold: 0, useSynchronizationContext: false));
    /// <summary>Co uživatel napsal a změny velikosti, v tomhle pořadí. Zápis může čekat, až si server přečte předchozí.</summary>
    private readonly Channel<object> _input = Channel.CreateUnbounded<object>(new() { SingleReader = true });
    /// <summary>Povolení k dalšímu výstupu a kontrola spojení. Na <see cref="_input"/> čekat nesmějí: program, kterému došlo
    /// místo pro výstup, by nepřečetl vstup, a obojí by stálo navždy.</summary>
    private readonly Channel<Message> _control = Channel.CreateUnbounded<Message>(new() { SingleReader = true });
    private readonly SemaphoreSlim _creditArrived = new(0, 1);

    private readonly Lock _gate = new();
    private TaskCompletionSource<Message>? _answer;
    private bool _isEnded;
    private string? _loss;

    private uint _remoteChannel, _remotePacket;
    /// <summary>Kolik bajtů ještě smíme poslat my, kolik server a kolik už si čtenář odebral a server o tom neví.</summary>
    private long _credit, _allowance = Window, _consumed;
    private int _heard;
    private int _isDisposed;

    private SshTerminal(SshConnection connection, SshTimeouts timeouts, string? unlockedPassphrase, string? notice)
    {
        (_connection, _timeouts, UnlockedPassphrase, Notice) = (connection, timeouts, unlockedPassphrase, notice);
        var session = connection.Session;
        session.ChannelOpenConfirmationReceived += OnOpened;
        session.ChannelOpenFailureReceived += OnRefused;
        session.ChannelSuccessReceived += OnSuccess;
        session.ChannelFailureReceived += OnFailure;
        session.ChannelDataReceived += OnData;
        session.ChannelExtendedDataReceived += OnErrorData;
        session.ChannelWindowAdjustReceived += OnCredit;
        session.ChannelRequestReceived += OnRequest;
        session.ChannelEofReceived += OnEof;
        session.ChannelCloseReceived += OnClose;
        session.RequestSuccessReceived += OnAlive;
        session.RequestFailureReceived += OnAlive;
        session.ErrorOccured += OnError;
        session.Disconnected += OnDisconnected;
    }

    public string? UnlockedPassphrase { get; }
    public string? Notice { get; private set; }
    public bool IsInTmux { get; private set; }

    /// <summary>Spustí shell. Spojení si převezme, i když se to nepovede.</summary>
    /// <param name="tmux">Název relace `tmux`, ve které se má pokračovat, nebo null.</param>
    /// <exception cref="ConnectionFailedException"/>
    public static async Task<SshTerminal> OpenAsync(
        SshConnection connection, Func<TerminalSize> size, SshTimeouts timeouts, string? unlockedPassphrase, string? notice, string? tmux, CancellationToken cancellation)
    {
        var terminal = new SshTerminal(connection, timeouts, unlockedPassphrase, notice);
        try
        {
            await terminal.StartAsync(size, tmux, cancellation).ConfigureAwait(false);
            return terminal;
        }
        catch (Exception error)
        {
            // Rozloučení se serverem, který neodpovídá, nesmí zdržet zrušení.
            _ = terminal.DisposeAsync().AsTask();
            throw error is LostException lost ? new ConnectionFailedException(FailureKind.Unreachable, lost.Message, lost) : SshFailures.Translate(error, cancellation);
        }
    }

    private sealed class LostException(string reason) : Exception(reason);

    private async Task StartAsync(Func<TerminalSize> size, string? tmux, CancellationToken cancellation)
    {
        switch (await AskAsync(new ChannelOpenMessage(LocalChannel, Window, MaximumPacket, new SessionChannel()), cancellation).ConfigureAwait(false))
        {
            case ChannelOpenConfirmationMessage { MaximumPacketSize: > 0 } opened:
                _remoteChannel = opened.RemoteChannelNumber;
                _remotePacket = Math.Min(opened.MaximumPacketSize, MaximumPacket);
                Interlocked.Add(ref _credit, opened.InitialWindowSize);
                break;
            case ChannelOpenFailureMessage refused:
                throw Refused($"Server nechce otevřít terminál. {SshFailures.Clean(refused.Description)}");
            default:
                throw Refused("Server nechce otevřít terminál.");
        }
        if (await AskAsync(new ChannelRequestMessage(_remoteChannel, new TerminalRequest(size())), cancellation).ConfigureAwait(false) is not ChannelSuccessMessage)
            throw Refused("Server nepřidělil terminál.");
        IsInTmux = await ContinueInTmuxAsync(tmux, cancellation).ConfigureAwait(false);
        if (!IsInTmux
            && await AskAsync(new ChannelRequestMessage(_remoteChannel, new ShellRequest()), cancellation).ConfigureAwait(false) is not ChannelSuccessMessage)
            throw Refused("Server nespustil shell.");
        _ = PumpInputAsync();
        _ = PumpControlAsync();
        _ = WatchAsync();
    }

    /// <summary>False znamená, že se má spustit obyčejný shell.</summary>
    private async Task<bool> ContinueInTmuxAsync(string? name, CancellationToken cancellation)
    {
        // Název se kontroluje i tady, těsně před odesláním.
        if (TmuxSession.Command(name) is not { } command) return false;
        if (await AskAsync(new ChannelRequestMessage(_remoteChannel, new CommandRequest(command)), cancellation).ConfigureAwait(false) is ChannelSuccessMessage) return true;
        const string refusal = "Server nedovolil spustit tmux, otevřel se běžný terminál.";
        Notice = Notice is null ? refusal : $"{Notice} {refusal}";
        return false;
    }

    private static ConnectionFailedException Refused(string detail) => new(FailureKind.PermissionDenied, detail);

    private async Task<Message> AskAsync(Message request, CancellationToken cancellation)
    {
        TaskCompletionSource<Message> answer;
        lock (_gate)
        {
            if (_loss is not null) throw new LostException(_loss);
            if (_isEnded) throw Refused("Server terminál hned zavřel.");
            answer = _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _connection.Send(request);
        return await answer.Task.WaitAsync(_timeouts.Answer, cancellation).ConfigureAwait(false);
    }

    // Výstup

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
    {
        var result = await _output.Reader.ReadAsync(cancellation).ConfigureAwait(false);
        var count = (int)Math.Min(buffer.Length, result.Buffer.Length);
        var data = result.Buffer.Slice(0, count);
        data.CopyTo(buffer.Span);
        // Odtud už paměť pod `data` patří někomu jinému.
        _output.Reader.AdvanceTo(data.End);
        if (count == 0 && result.IsCompleted && _loss is { } loss) throw new IOException(loss);

        _consumed += count;
        if (_consumed >= Window / 2)
        {
            Interlocked.Add(ref _allowance, _consumed);
            _control.Writer.TryWrite(new ChannelWindowAdjustMessage(_remoteChannel, (uint)_consumed));
            _consumed = 0;
        }
        return count;
    }

    private void Receive(ReadOnlySpan<byte> data)
    {
        Volatile.Write(ref _heard, 1);
        var isOverrun = Interlocked.Add(ref _allowance, -data.Length) < 0;
        lock (_gate)
        {
            if (_isEnded) return;
            if (!isOverrun)
            {
                _output.Writer.Write(data);
                // Bez horní meze se dokončí hned; mez hlídá _allowance.
                _output.Writer.FlushAsync().GetAwaiter().GetResult();
                return;
            }
        }
        End("Server poslal víc dat, než směl.");
        _connection.Abort();
    }

    /// <summary>Poslední, co se na výstupu objeví. Platí jen první důvod.</summary>
    /// <param name="loss">Null: shell skončil řádně.</param>
    private void End(string? loss)
    {
        lock (_gate)
        {
            if (_isEnded) return;
            _isEnded = true;
            _loss = loss;
            _output.Writer.Complete();
            _answer?.TrySetException(loss is null ? Refused("Server terminál hned zavřel.") : new LostException(loss));
        }
    }

    // Vstup

    public void Send(ReadOnlyMemory<byte> data)
    {
        if (!data.IsEmpty) _input.Writer.TryWrite(data.ToArray());
    }

    public void Resize(TerminalSize size) => _input.Writer.TryWrite(size);

    private Task PumpInputAsync() => PumpAsync(_input.Reader, async item =>
    {
        if (item is TerminalSize size)
        {
            Deliver(new ChannelRequestMessage(_remoteChannel, new SizeChange(size)));
            return;
        }
        var data = (byte[])item;
        for (var offset = 0; offset < data.Length;)
        {
            long credit;
            while ((credit = Interlocked.Read(ref _credit)) == 0) await _creditArrived.WaitAsync(_closed.Token).ConfigureAwait(false);
            var count = (int)Math.Min(Math.Min(credit, _remotePacket), data.Length - offset);
            Interlocked.Add(ref _credit, -count);
            Deliver(new ChannelDataMessage(_remoteChannel, data, offset, count));
            offset += count;
        }
    });

    private Task PumpControlAsync() => PumpAsync(_control.Reader, message =>
    {
        Deliver(message);
        return Task.CompletedTask;
    });

    /// <summary>Během výměny klíčů SSH.NET zprávy zdrží a po časovém limitu vyhodí chybu, aniž by co odeslalo. Pomalá výměna
    /// ale není konec spojení: bez dalšího pokusu by terminál dál ukazoval výstup a klávesnici už ne. Mrtvé spojení
    /// ukončí <see cref="WatchAsync"/> a s ním i tohle čekání.</summary>
    private void Deliver(Message message)
    {
        while (true)
        {
            try
            {
                _connection.Send(message);
                return;
            }
            catch (SshOperationTimeoutException) when (!_closed.IsCancellationRequested) { }
        }
    }

    private async Task PumpAsync<T>(ChannelReader<T> items, Func<T, Task> send)
    {
        try
        {
            await foreach (var item in items.ReadAllAsync(_closed.Token).ConfigureAwait(false)) await send(item).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Konec ohlásí čtecí strana, až předá, co ještě dorazilo, nebo hlídání spojení.
        }
    }

    // Hlídání spojení

    /// <summary>Žádosti „keepalive“ odpoví každý server, aspoň odmítnutím. Samotné SSH.NET posílá zprávu bez odpovědi,
    /// takže by na mrtvé síti čekala, až to po minutách vzdá systém.</summary>
    private async Task WatchAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_timeouts.KeepAlive);
            for (var silence = 0; await timer.WaitForNextTickAsync(_closed.Token).ConfigureAwait(false);)
            {
                silence = Interlocked.Exchange(ref _heard, 0) != 0 ? 0 : silence + 1;
                if (silence == SshTimeouts.MaximumSilence)
                {
                    End("Server přestal odpovídat.");
                    _connection.Abort();
                    return;
                }
                _control.Writer.TryWrite(KeepAlive());
            }
        }
        catch (OperationCanceledException) { }
    }

    private static GlobalRequestMessage KeepAlive()
    {
        var message = new GlobalRequestMessage();
        // Název a za ním žádost o odpověď.
        message.Load([0, 0, 0, 21, .. "keepalive@openssh.com"u8, 1]);
        return message;
    }

    // Události z vlákna, které čte ze sítě. Kromě odpovědi na žádost serveru nic neposílají.

    private void OnOpened(object? sender, MessageEventArgs<ChannelOpenConfirmationMessage> e) => Resolve(e.Message);
    private void OnRefused(object? sender, MessageEventArgs<ChannelOpenFailureMessage> e) => Resolve(e.Message);
    private void OnSuccess(object? sender, MessageEventArgs<ChannelSuccessMessage> e) => Resolve(e.Message);
    private void OnFailure(object? sender, MessageEventArgs<ChannelFailureMessage> e) => Resolve(e.Message);
    private void Resolve(Message message)
    {
        Volatile.Write(ref _heard, 1);
        lock (_gate) _answer?.TrySetResult(message);
    }

    private void OnData(object? sender, MessageEventArgs<ChannelDataMessage> e) => Receive(e.Message.Data.AsSpan(e.Message.Offset, e.Message.Size));
    // Některé servery píšou chyby do chybového výstupu, i když mají terminál.
    private void OnErrorData(object? sender, MessageEventArgs<ChannelExtendedDataMessage> e) => Receive(e.Message.Data);

    private void OnCredit(object? sender, MessageEventArgs<ChannelWindowAdjustMessage> e)
    {
        Volatile.Write(ref _heard, 1);
        Interlocked.Add(ref _credit, e.Message.BytesToAdd);
        if (_creditArrived.CurrentCount == 0) _creditArrived.Release();
    }

    private void OnRequest(object? sender, MessageEventArgs<ChannelRequestMessage> e)
    {
        Volatile.Write(ref _heard, 1);
        // Takhle server sám kontroluje, že žijeme. Data začínají tím, jestli chce odpověď.
        if (e.Message.RequestData is not [not 0, ..]) return;
        try { _connection.Send(new ChannelFailureMessage(_remoteChannel)); }
        catch (Exception) { /* Ztracené spojení ohlásí čtení. */ }
    }

    private void OnAlive(object? sender, EventArgs e) => Volatile.Write(ref _heard, 1);
    private void OnEof(object? sender, EventArgs e) => End(null);
    private void OnClose(object? sender, EventArgs e) => End(null);
    private void OnError(object? sender, ExceptionEventArgs e) => End(SshFailures.Describe(e.Exception));
    private void OnDisconnected(object? sender, EventArgs e) => End("Server spojení ukončil.");

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
        {
            End(null);
            _closed.Cancel();
            _input.Writer.Complete();
            _control.Writer.Complete();
        }
        return _connection.DisposeAsync();
    }

    // Zprávy, které SSH.NET nemá veřejné.

    private sealed class SessionChannel : ChannelOpenInfo
    {
        public override string ChannelType => "session";
    }

    private sealed class ShellRequest : RequestInfo
    {
        public ShellRequest() => WantReply = true;
        public override string RequestName => "shell";
    }

    private sealed class CommandRequest : RequestInfo
    {
        private readonly byte[] _command;

        public CommandRequest(string command) => (_command, WantReply) = (Encoding.UTF8.GetBytes(command), true);
        public override string RequestName => "exec";
        protected override int BufferCapacity => -1;

        protected override void SaveData()
        {
            base.SaveData();
            WriteBinaryString(_command);
        }
    }

    private sealed class TerminalRequest : RequestInfo
    {
        /// <summary>IUTF8, aby mazání na serveru umazalo celý znak, ne jen jeho poslední bajt; pak konec seznamu.</summary>
        private static readonly byte[] Modes = [42, 0, 0, 0, 1, 0];
        private readonly TerminalSize _size;

        public TerminalRequest(TerminalSize size) => (_size, WantReply) = (size, true);
        public override string RequestName => "pty-req";
        protected override int BufferCapacity => -1;

        protected override void SaveData()
        {
            base.SaveData();
            Write("xterm-256color", Encoding.ASCII);
            WriteSize(_size, Write);
            WriteBinaryString(Modes);
        }
    }

    private sealed class SizeChange(TerminalSize size) : RequestInfo
    {
        public override string RequestName => "window-change";
        protected override int BufferCapacity => -1;

        protected override void SaveData()
        {
            base.SaveData();
            WriteSize(size, Write);
        }
    }

    /// <summary>Sloupce, řádky a nevyplněný rozměr v pixelech.</summary>
    private static void WriteSize(TerminalSize size, Action<uint> write)
    {
        write((uint)Math.Max(size.Columns, 1));
        write((uint)Math.Max(size.Rows, 1));
        write(0);
        write(0);
    }
}
