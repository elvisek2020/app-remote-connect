using System.Net.Sockets;
using System.Text;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Co terminál potřebuje zvenčí.</summary>
/// <param name="Ui">Vlákno rozhraní. Chodí na něm všechny události a volají se z něj všechny metody.</param>
public sealed record TerminalServices(TerminalConnector Connector, ISecretStore Secrets, SynchronizationContext Ui)
{
    /// <summary>Odkud se bere uložené heslo k importovanému klíči.</summary>
    public ISshKeyStore? Keys { get; init; }
    /// <inheritdoc cref="SessionServices.Logins"/>
    public LoginStore? Logins { get; init; }
    /// <inheritdoc cref="LoginBroker.IsTemporary"/>
    public bool IsTemporary { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>Prodlevy před pokusy o obnovení spojení; jejich počet je počet pokusů.</summary>
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } = SessionServices.StandardDelays;
}

/// <summary>Jedno připojení SSH s terminálem.</summary>
public sealed class TerminalController : RemoteConnection<ITerminalSession>
{
    /// <summary>Vrátí terminál do běžného stavu po programu, který se nestihl uklidit: vypne druhou obrazovku,
    /// hlášení myši a vkládání v závorkách a ukáže kurzor.</summary>
    internal const string ResetSequence =
        "\e[?1049l\e[!p\e[?1000l\e[?1002l\e[?1003l\e[?1006l\e[?1004l\e[?2004l\e[?1l\e>\e[=0u\e[r\e[0m\e[?25h\e[9999;1H";
    private const string LostPrograms = " Programy běžící mimo tmux nebo screen skončily.";

    /// <summary>Po téhle době se spojení bere jako obnovené a pokusy se počítají od začátku.</summary>
    internal static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(30);

    /// <summary>Kolik bajtů smí čekat na zobrazení, než se přestane číst a server se tím přibrzdí.</summary>
    internal const int MaximumUnacknowledged = 256 * 1024;
    private const int MaximumTitle = 120;

    private sealed class Shell(ITerminalSession session)
    {
        public ITerminalSession Session => session;
        public readonly CancellationTokenSource Reading = new();
        public readonly byte[] Buffer = new byte[64 * 1024];
        public bool IsReading;
    }

    private readonly TerminalServices _services;
    private readonly Lock _sizeGate = new();
    private TerminalSize _size = new(80, 24);
    private Shell? _shell;
    private long _connectedAt;
    /// <summary>Kam se posílá výstup. Než se obrazovka připojí, čeká v <see cref="_undisplayed"/>.</summary>
    private Action<ReadOnlyMemory<byte>>? _display;
    private readonly List<byte[]> _undisplayed = [];
    private int _unacknowledged;

    /// <exception cref="ArgumentException">Plocha patří do <see cref="SessionController"/>.</exception>
    public TerminalController(ConnectionProfile profile, TerminalServices services)
        : base(profile, new(profile, services.Secrets, services.Ui, services.Keys, services.Logins, services.IsTemporary), services.Ui, services.Time, services.ReconnectDelays)
    {
        if (profile.Kind != ProfileKind.Ssh) throw new ArgumentException("Terminál umí jen SSH.", nameof(profile));
        _services = services;
    }

    /// <summary>Název okna, který nastavil program na serveru, nebo null.</summary>
    public string? Title { get; private set; }
    public event Action? TitleChanged;

    // Obrazovka

    /// <summary>Připojí zobrazení terminálu a předá mu, co mezitím přišlo. Data už nikdo nezmění, takže si je smí nechat.</summary>
    /// <param name="display">Každý bajt je potřeba po zobrazení potvrdit přes <see cref="Acknowledge"/>, jinak výstup časem ustane.</param>
    public void Attach(Action<ReadOnlyMemory<byte>> display)
    {
        Detach();
        _display = display;
        byte[][] waiting = [.. _undisplayed];
        _undisplayed.Clear();
        foreach (var data in waiting) display(data);
    }

    public void Detach()
    {
        if (_display is null) return;
        _display = null;
        // Co si zobrazení odneslo, už nepotvrdí.
        _unacknowledged = 0;
        ReadNext();
    }

    /// <summary>Zobrazení zpracovalo další část výstupu. Volat až po vykreslení, ne hned po převzetí.</summary>
    public void Acknowledge(int bytes)
    {
        _unacknowledged = Math.Max(0, _unacknowledged - Math.Max(0, bytes));
        ReadNext();
    }

    private void Show(byte[] data)
    {
        _unacknowledged += data.Length;
        if (_display is { } display) display(data); else _undisplayed.Add(data);
    }

    private void Show(string text) => Show(Encoding.UTF8.GetBytes(text));

    /// <summary>Co uživatel napsal nebo co terminál odpověděl na dotaz programu.</summary>
    /// <param name="data">Volající ho už nesmí měnit.</param>
    public void Send(ReadOnlyMemory<byte> data)
    {
        if (State is SessionState.Connected && !data.IsEmpty) _shell?.Session.Send(data);
    }

    public void Resize(TerminalSize size)
    {
        if (size.Columns <= 0 || size.Rows <= 0 || size == _size) return;
        lock (_sizeGate) _size = size;
        _shell?.Session.Resize(size);
    }

    /// <summary>Název posílá program na serveru, proto jen jeden krátký řádek.</summary>
    public void SetTitle(string? title)
    {
        var line = string.Concat((title ?? "").Where(unit => !char.IsControl(unit) && unit is not ('\u2028' or '\u2029')));
        if (line.Length > MaximumTitle) line = line[..(char.IsHighSurrogate(line[MaximumTitle - 1]) ? MaximumTitle - 1 : MaximumTitle)];
        line = line.Trim();
        var shown = line.Length == 0 ? null : line;
        if (Title == shown) return;
        Title = shown;
        TitleChanged?.Invoke();
    }

    // Připojení

    private protected override bool HasSession => _shell is not null;

    private protected override Func<IProgress<ConnectionPhase>, CancellationToken, Task<ITerminalSession>> PrepareToOpen(ISessionPrompts prompts)
    {
        var request = new ConnectRequest(Resolved, prompts);
        return (progress, cancellation) => _services.Connector(request, CurrentSize, progress, cancellation);
    }

    /// <summary>Ptá se na ni vlákno jádra.</summary>
    private TerminalSize CurrentSize() { lock (_sizeGate) return _size; }

    private protected override void Adopt(ITerminalSession session)
    {
        var shell = _shell = new(session);
        _connectedAt = Time.GetTimestamp();
        var notice = Login.Commit(session.UnlockedPassphrase) ?? session.Notice;
        // Okno se mohlo změnit, zatímco se shell spouštěl.
        session.Resize(_size);
        SetState(new SessionState.Connected());
        if (_shell == shell && !string.IsNullOrEmpty(notice)) Tell(new(NoticeKind.Message, notice));
        ReadNext();
    }

    /// <summary>Čte se vždy jen jednou naráz a jen dokud zobrazení stíhá.</summary>
    private void ReadNext()
    {
        if (_shell is not { IsReading: false } shell || _unacknowledged > MaximumUnacknowledged) return;
        shell.IsReading = true;
        _ = Task.Run(() => ReadAsync(shell));
    }

    private async Task ReadAsync(Shell shell)
    {
        byte[] data = [];
        SessionEnd? end = null;
        try
        {
            var count = await shell.Session.ReadAsync(shell.Buffer, shell.Reading.Token).ConfigureAwait(false);
            if (count > 0) data = shell.Buffer[..count]; else end = new(EndKind.RemoteClosed);
        }
        catch (Exception error) when (error is IOException or SocketException) { end = new(EndKind.ConnectionLost, error.Message); }
        catch (Exception error) { end = new(EndKind.ProtocolViolation, error.GetType().Name); }
        Ui.Post(_ =>
        {
            if (_shell != shell) return;
            shell.IsReading = false;
            if (end is not null)
            {
                ShellEnded(shell, end);
                return;
            }
            Show(data);
            ReadNext();
        }, null);
    }

    private void ShellEnded(Shell shell, SessionEnd end)
    {
        DetachSession();
        _ = DisposeQuietlyAsync(shell.Session);
        // Obsluha události mohla připojení zavřít.
        if (State is not SessionState.Connected) return;
        // Server, který spojení vždycky hned zavře, se nesmí zkoušet donekonečna.
        if (Time.GetElapsedTime(_connectedAt) > StableAfter) ForgetReconnects();
        if (end.Kind == EndKind.ConnectionLost && CanReconnect)
        {
            Show($"\r\n\e[2mSpojení se přerušilo, obnovuji ho.{(shell.Session.IsInTmux ? "" : LostPrograms)}\e[0m\r\n");
            if (State is SessionState.Connected) Reconnect();
        }
        else SetState(new SessionState.Ended(end));
    }

    private protected override ITerminalSession? DetachSession()
    {
        if (_shell is not { } shell) return null;
        _shell = null;
        _ = shell.Reading.CancelAsync();
        SetTitle(null);
        // I po odpojení uživatelem: v okně zůstává poslední výstup a další připojení v něm pokračuje.
        Show(ResetSequence);
        return shell.Session;
    }
}
