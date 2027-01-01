using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp.Tests;

/// <summary>Test proti serverům, které spouští testing/rdp/app-test.sh windows. Bez nich se přeskočí.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        Timeout = 60_000;
        if (Live.Port == 0) Skip = "Spusť testing/rdp/app-test.sh windows.";
    }
}

internal sealed class Prompts : ISessionPrompts
{
    public Queue<string?> Passwords { get; init; } = new([Live.Password]);
    public TrustAnswer Trust { get; init; } = TrustAnswer.Remember;
    public Action<object>? OnAsked { get; init; }
    public ConcurrentQueue<object> Asked { get; } = [];
    public IReadOnlyList<TrustRequest> Certificates => [.. Asked.OfType<TrustRequest>()];
    public IReadOnlyList<int> Attempts => [.. Asked.OfType<CredentialRequest>().Select(request => request.Attempt)];

    /// <summary>Když hesla dojdou, uživatel připojení zruší.</summary>
    public ValueTask<Credentials?> CredentialsAsync(CredentialRequest request, CancellationToken cancellation)
    {
        Asked.Enqueue(request);
        OnAsked?.Invoke(request);
        return new(Passwords.TryDequeue(out var password) && password is not null ? new Credentials(Live.User, password) : null);
    }

    public ValueTask<TrustAnswer> TrustAsync(TrustRequest request, CancellationToken cancellation)
    {
        Asked.Enqueue(request);
        OnAsked?.Invoke(request);
        return new(Trust);
    }

    public ValueTask<string?> PassphraseAsync(PassphraseRequest request, CancellationToken cancellation) => throw new NotSupportedException();
}

internal sealed class Phases(Action<ConnectionPhase>? onReport = null) : IProgress<ConnectionPhase>
{
    public ConcurrentQueue<ConnectionPhase> Seen { get; } = [];

    public void Report(ConnectionPhase value)
    {
        Seen.Enqueue(value);
        onReport?.Invoke(value);
    }
}

internal static class Live
{
    public const string User = "tester";
    public static readonly PixelSize Size = new(1600, 1000);
    public static readonly ushort Port = Number("RDP_TEST_PORT");
    /// <summary>Server, který NLA nenabízí.</summary>
    public static readonly ushort PortWithoutNla = Number("RDP_TEST_PORT_TLS");
    /// <summary>Server z testing/rdp/server, který píše do souboru, co dostal.</summary>
    public static readonly ushort DesktopPort = Number("RDP_TEST_PORT_DESKTOP");
    public static readonly string Password = Environment.GetEnvironmentVariable("RDP_TEST_PASSWORD") ?? "";
    private static readonly string Container = Environment.GetEnvironmentVariable("RDP_TEST_CONTAINER") ?? "";

    private static readonly string ServerLogPath = Environment.GetEnvironmentVariable("RDP_TEST_SERVER_LOG") ?? "";

    public static long ServerLogLength => File.Exists(ServerLogPath) ? new FileInfo(ServerLogPath).Length : 0;

    public static string[] ServerLog(long start)
    {
        using var file = new FileStream(ServerLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        file.Position = start;
        return new StreamReader(file).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static ushort Number(string name) => ushort.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : (ushort)0;

    public static Task<IDesktopSession> ConnectAsync(
        Prompts? prompts = null, IKnownServers? servers = null, ushort? port = null, IProgress<ConnectionPhase>? progress = null, CancellationToken cancellation = default,
        bool skipsServerCheck = false, RdpPreferences? preferences = null) =>
        RdpConnector.ConnectAsync(
            new(new() { Kind = ProfileKind.Windows, Host = "127.0.0.1", Port = port ?? Port, SkipsServerCheck = skipsServerCheck }, prompts ?? new(), new(Size, 100), 0x409),
            servers ?? new InMemoryKnownServers(), preferences ?? new(), progress ?? new Phases(), cancellation);

    public static async Task<FailureKind> FailureAsync(Task<IDesktopSession> connecting) =>
        (await Assert.ThrowsAsync<ConnectionFailedException>(() => connecting)).Kind;

    public static uint Pixel(this IDesktopSession session, int x, int y)
    {
        uint pixel = 0;
        session.ReadPicture((bytes, stride, size) =>
        {
            if (x < size.Width && y < size.Height) pixel = MemoryMarshal.Read<uint>(bytes[(y * stride + x * 4)..]);
        });
        return pixel;
    }

    /// <summary>Komprese smí barvu trochu posunout.</summary>
    public static bool HasColor(this IDesktopSession session, int x, int y, uint color)
    {
        var pixel = session.Pixel(x, y);
        return new[] { 0, 8, 16 }.All(shift => Math.Abs((int)(pixel >> shift & 0xFF) - (int)(color >> shift & 0xFF)) <= 16);
    }

    public static async Task UntilAsync(string what, Func<Task<bool>> condition)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(20);)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("Nenastalo: " + what);
    }

    public static Task UntilAsync(string what, Func<bool> condition) => UntilAsync(what, () => Task.FromResult(condition()));

    /// <summary>Spustí příkaz na serveru.</summary>
    public static async Task<string> RunAsync(string command, string input = "")
    {
        using var process = Process.Start(new ProcessStartInfo("docker", ["exec", "-i", Container, "bash", "-c", command])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }
}

/// <summary>Přeposílá spojení na zkušební server, dokud ho test nepřeruší.</summary>
internal sealed class Relay : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentBag<TcpClient> _clients = [];

    public Relay(ushort target)
    {
        _listener.Start();
        _ = AcceptAsync(target);
    }

    public ushort Port => (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Server zmizí bez rozloučení.</summary>
    public void Break()
    {
        _listener.Stop();
        foreach (var client in _clients)
        {
            // Už zavřené spojení soket nemá.
            if (client.Client is { } socket) socket.LingerState = new(true, 0);
            client.Close();
        }
    }

    public void Dispose() => Break();

    private async Task AcceptAsync(ushort target)
    {
        try
        {
            while (true)
            {
                var (near, far) = (await _listener.AcceptTcpClientAsync(), new TcpClient());
                _clients.Add(near);
                _clients.Add(far);
                await far.ConnectAsync(IPAddress.Loopback, target);
                _ = PumpAsync(near, far);
                _ = PumpAsync(far, near);
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException) { }
    }

    private static async Task PumpAsync(TcpClient from, TcpClient to)
    {
        try { await from.GetStream().CopyToAsync(to.GetStream()); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { to.Close(); }
    }
}
