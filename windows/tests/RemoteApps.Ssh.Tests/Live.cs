using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh.Tests;

/// <summary>Servery z testing/ssh/test.sh windows. Bez nich se testy přeskočí.</summary>
internal static class Live
{
    public static readonly string? Password = Environment.GetEnvironmentVariable("SSH_TEST_PASSWORD");
    public static readonly ushort Port = Number("SSH_TEST_PORT");
    public static readonly ushort RudePort = Number("SSH_TEST_RUDE_PORT");
    public static readonly ushort OddPort = Number("SSH_TEST_ODD_PORT");
    public static readonly ushort SpecialPort = Number("SSH_TEST_SPECIAL_PORT");
    private static readonly string Container = Environment.GetEnvironmentVariable("SSH_TEST_CONTAINER") ?? "";

    public static string? Skip => Password is null || Port == 0 || RudePort == 0 || OddPort == 0 || SpecialPort == 0
        ? "Není spuštěný zkušební server. Spusť testing/ssh/test.sh windows."
        : null;

    private static ushort Number(string name) => ushort.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : (ushort)0;

    public static ConnectionProfile Profile(string user = "tester", ushort? port = null) =>
        ConnectionProfile.Create(ProfileKind.Ssh) with { Host = "127.0.0.1", Port = port ?? Port, Username = user };

    public static string InContainer(params string[] command) => KeyFactory.Run("docker", ["exec", Container, .. command]);

    /// <summary>Zapíše klíče, které smí uživatele `tester` (a podle nastavení serveru i `oboje`) přihlásit.</summary>
    public static void Authorize(params string[] lines) => InContainer(["sh", "-c",
        """d=/home/tester/.ssh; mkdir -p $d; for line in "$@"; do echo "$line"; done > $d/authorized_keys; chown -R tester $d; chmod -R go= $d""", "sh", .. lines]);

    /// <summary>Další OpenSSH v témže kontejneru s vlastním nastavením, vždy jen jeden.</summary>
    public sealed class SpecialServer : IDisposable
    {
        public SpecialServer(params string[] options)
        {
            Stop();
            KeyFactory.Run("docker", ["exec", "-d", Container, "/usr/sbin/sshd", "-D", "-p", "2224", .. options.SelectMany(option => new[] { "-o", option })]);
            // Port přijímá spojení i bez serveru, protože ho drží Docker; rozhoduje až pozdrav.
            for (var attempt = 0; attempt < 100; attempt++)
            {
                try
                {
                    using var client = new TcpClient("127.0.0.1", SpecialPort) { ReceiveTimeout = 2000 };
                    if (client.GetStream().ReadByte() == 'S') return;
                }
                catch (IOException) { }
                Thread.Sleep(50);
            }
            Assert.Fail("Zvláštní server se nespustil: " + string.Join(' ', options));
        }

        private static void Stop() => InContainer("sh", "-c", "pkill -f '[p] 2224' || true");
        public void Dispose() => Stop();
    }
}

internal sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute() => Skip = Live.Skip;
}

internal sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute() => Skip = Live.Skip;
}

/// <summary>Testy, které používají zkušební server, běží po jednom.</summary>
[CollectionDefinition(Name)]
public sealed class LiveCollection
{
    public const string Name = "server";
}

/// <summary>Uživatel, který odpovídá podle scénáře.</summary>
internal sealed class Answers : ISessionPrompts
{
    public readonly ConcurrentQueue<object> Asked = [];
    public Func<CredentialRequest, string?> Password = _ => Live.Password;
    public Func<TrustRequest, TrustAnswer> Trust = _ => TrustAnswer.Remember;
    public Func<PassphraseRequest, string?> Passphrase = _ => null;
    /// <summary>Počká před každou odpovědí; tady jde připojení zrušit během otázky.</summary>
    public Func<object, CancellationToken, Task> Before = (_, _) => Task.CompletedTask;

    public IEnumerable<T> Of<T>() => Asked.OfType<T>();

    public async ValueTask<Credentials?> CredentialsAsync(CredentialRequest request, CancellationToken cancellation) =>
        await Ask(request, () => Password(request) is { } password ? new Credentials("kdokoli", password) : null, cancellation);

    public async ValueTask<TrustAnswer> TrustAsync(TrustRequest request, CancellationToken cancellation) => await Ask(request, () => Trust(request), cancellation);
    public async ValueTask<string?> PassphraseAsync(PassphraseRequest request, CancellationToken cancellation) => await Ask(request, () => Passphrase(request), cancellation);

    private async Task<T?> Ask<T>(object request, Func<T?> answer, CancellationToken cancellation)
    {
        Asked.Enqueue(request);
        try { await Before(request, cancellation); } catch (OperationCanceledException) { return default; }
        return answer();
    }
}

/// <summary>Jeden počítač s aplikací: co si pamatuje a jak odpovídá.</summary>
internal sealed class Machine
{
    public readonly InMemoryKnownServers Servers = new();
    public readonly InMemorySshKeyStore Keys = new();
    public readonly Answers Answers = new();
    public readonly ConcurrentQueue<ConnectionPhase> Phases = [];
    public SshTimeouts Timeouts = SshTimeouts.Standard;
    public TerminalSize Size = new(80, 24);

    private sealed class Progress(Machine machine) : IProgress<ConnectionPhase>
    {
        public void Report(ConnectionPhase value) => machine.Phases.Enqueue(value);
    }

    public Task<ITerminalSession> OpenAsync(ConnectionProfile? profile = null, CancellationToken cancellation = default) =>
        SshTerminalConnector.Create(Servers, Keys, Timeouts)(new(profile ?? Live.Profile(), Answers), () => Size, new Progress(this), cancellation);

    public Task<IRemoteFileSystem> OpenFilesAsync(ConnectionProfile? profile = null, CancellationToken cancellation = default) =>
        SshFileConnector.Create(Servers, Keys, Timeouts)(new(profile ?? Live.Profile(), Answers), new Progress(this), cancellation);

    public async Task<ConnectionFailedException> FailAsync(ConnectionProfile? profile = null, CancellationToken cancellation = default) =>
        await Assert.ThrowsAsync<ConnectionFailedException>(() => OpenAsync(profile, cancellation));

    /// <summary>Připojí se a připraví čistý shell bez výzvy.</summary>
    /// <param name="isReal">False: na druhé straně není bash, jen se počká na spojení.</param>
    public async Task<Shell> ShellAsync(ConnectionProfile? profile = null, bool isReal = true)
    {
        var shell = new Shell(await OpenAsync(profile));
        if (!isReal) return shell;
        shell.Type("PS1= PS2=; bind 'set enable-bracketed-paste off'; stty -echo; echo re''ady\n");
        await shell.ThroughAsync("ready\r\n");
        return shell;
    }
}

/// <summary>Spuštěný shell a výstup, který test ještě nespotřeboval.</summary>
internal sealed class Shell(ITerminalSession session) : IAsyncDisposable
{
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly byte[] _buffer = new byte[32 * 1024];
    private readonly StringBuilder _text = new();

    public ITerminalSession Session => session;

    public void Type(string text) => session.Send(Encoding.UTF8.GetBytes(text));

    public async Task<string> ThroughAsync(string end, int seconds = 15)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (true)
        {
            var text = _text.ToString();
            var index = text.IndexOf(end, StringComparison.Ordinal);
            if (index >= 0)
            {
                _text.Remove(0, index + end.Length);
                return text[..index];
            }
            try { Assert.True(await ReadAsync(limit.Token), $"Shell skončil před „{end}“: {text}"); }
            catch (OperationCanceledException) { Assert.Fail($"Nedočkal jsem se „{end}“: {(text.Length > 500 ? text[^500..] : text)}"); }
        }
    }

    private async Task<bool> ReadAsync(CancellationToken cancellation)
    {
        var count = await session.ReadAsync(_buffer, cancellation);
        var characters = new char[_buffer.Length];
        _text.Append(characters, 0, _decoder.GetChars(_buffer, 0, count, characters, 0));
        return count > 0;
    }

    public async Task<string> RunAsync(string command, int seconds = 15)
    {
        Type(command + "; echo e''nd\n");
        return await ThroughAsync("end\r\n", seconds);
    }

    /// <summary>Dočte výstup a vrátí ho i s chybou; null znamená řádný konec.</summary>
    public async Task<(string Text, IOException? Loss)> ToEndAsync(int seconds = 15)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { while (await ReadAsync(limit.Token)) { } }
        catch (IOException loss) { return (_text.ToString(), loss); }
        return (_text.ToString(), null);
    }

    public ValueTask DisposeAsync() => session.DisposeAsync();
}
