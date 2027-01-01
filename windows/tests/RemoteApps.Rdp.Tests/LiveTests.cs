using System.Diagnostics;
using System.Runtime.CompilerServices;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp.Tests;

/// <summary>Relace proti místnímu FreeRDP. Ve třídě běží testy po jednom, server jich naráz moc neunese.</summary>
[Collection("live")]
public class LiveTests
{
    private const uint Red = 0xC02020, Green = 0x20A040, Blue = 0x2040C0;
    private static readonly Endpoint Server = new("127.0.0.1", Live.Port);
    private readonly InMemoryKnownServers _servers = new();

    [LiveFact]
    public async Task ShowsTheRightPictureAndLeavesCleanly()
    {
        var phases = new Phases();
        await using var session = await Live.ConnectAsync(servers: _servers, progress: phases);
        Assert.Equal([ConnectionPhase.ReachingHost, ConnectionPhase.Authenticating, ConnectionPhase.PreparingDisplays], phases.Seen);
        Assert.Equal("TLS, NTLM", session.Info.SecurityDescription);
        Assert.Equal((Live.Size, 1), (session.Layout.Size, session.Layout.Generation));
        // Okna, která na serveru opravdu jsou.
        await Live.UntilAsync("barvy oken", () => session.HasColor(660, 360, Red) && session.HasColor(299, 200, Green) && session.HasColor(1399, 200, Blue));
        Assert.False(session.Completion.IsCompleted);
        var statistics = session.Statistics;
        Assert.True(statistics is { ReceivedBytes: > 1000, Frames: > 0, Encoding: "běžný obraz" }, statistics.ToString());
        Assert.Equal(FolderSharing.None, ((IFolderSharing)session).SharedFolder);

        await session.DisposeAsync();
        Assert.True(session.Statistics.ReceivedBytes >= statistics.ReceivedBytes);
        Assert.True(((RdpSession)session).Closed.IsCompleted);
        Assert.Equal(EndKind.UserInitiated, (await session.Completion).Kind);
        // Po konci se všechno tiše zahodí a poslední obraz zůstává.
        session.SendText("pozdě");
        session.SendPointer(new(1, 1), PointerButtons.Left, 1);
        ((IResizableDesktop)session).Resize(new(new(800, 600), 100));
        ((ILockKeys)session).SynchronizeLocks(true, true, true);
        session.SendClipboard(new("pozdě", false));
        Assert.Null(await session.FetchClipboardAsync());
        Assert.True(session.HasColor(660, 360, Red));
        await session.DisposeAsync();
    }

    [LiveFact]
    public async Task RemembersTheApprovedCertificate()
    {
        Prompts first = new(), second = new() { Passwords = new(["špatné", Live.Password]) };
        await (await Live.ConnectAsync(first, _servers)).DisposeAsync();
        var question = Assert.Single(first.Certificates);
        Assert.Equal((KnownServer.RdpCertificate, null), (question.Algorithm, question.PreviousFingerprint));
        Assert.Equal(question.Fingerprint, _servers.Find(Server)!.Fingerprint);
        await (await Live.ConnectAsync(second, _servers)).DisposeAsync();
        Assert.Empty(second.Certificates);
    }

    /// <summary>Celá cesta aplikace: účet i heslo z přístupových údajů, odmítnuté heslo a uložení nového.</summary>
    [LiveFact]
    public async Task ASharedLoginLogsIn()
    {
        await Task.Yield();
        var directory = Directory.CreateTempSubdirectory("ra-login-");
        try
        {
            var (secrets, ui) = (new InMemorySecretStore(), new RemoteApps.Tests.UiThread());
            var library = new Library(directory.FullName, secrets, new InMemorySshKeyStore());
            var login = new SharedLogin { Name = "Firma", Username = Live.User };
            library.Logins.Save(login, "staré");
            var profile = new ConnectionProfile { Kind = ProfileKind.Windows, Host = "127.0.0.1", Port = Live.Port, Username = "nikdo", Login = login.Id };
            SessionController Open() => new(profile, new((request, progress, cancellation) => RdpConnector.ConnectAsync(request, _servers, new(), progress, cancellation), secrets, ui) { Logins = library.Logins });
            var first = Open();
            Assert.Equal(1, ui.Connect(first, Live.Password, remember: true));
            await first.CloseAsync();
            var second = Open();
            Assert.Equal(0, ui.Connect(second, null));
            await second.CloseAsync();
            Assert.Null(secrets.Load(profile.Id));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Schválení „jen teď“ platí pro všechna hesla v tomtéž připojování, ale nikam se neuloží.</summary>
    [LiveFact]
    public async Task AWrongPasswordAsksAgainButNotAboutTheCertificate()
    {
        var prompts = new Prompts { Passwords = new(["špatné", Live.Password]), Trust = TrustAnswer.Once };
        await (await Live.ConnectAsync(prompts, _servers)).DisposeAsync();
        Assert.Equal([1, 2], prompts.Attempts);
        Assert.Single(prompts.Certificates);
        Assert.NotNull(prompts.Asked.OfType<CredentialRequest>().Last().PreviousFailure);
        Assert.Null(_servers.Find(Server));
    }

    [LiveFact]
    public async Task ThreeWrongPasswordsAreEnough()
    {
        var prompts = new Prompts { Passwords = new(["a", "b", "c", Live.Password]) };
        var error = await Assert.ThrowsAsync<ConnectionFailedException>(() => Live.ConnectAsync(prompts, _servers));
        Assert.Equal(FailureKind.AuthenticationFailed, error.Kind);
        Assert.Equal([1, 2, 3], prompts.Attempts);
    }

    [LiveFact]
    public async Task ARefusedCertificateStops()
    {
        Assert.Equal(FailureKind.HostKeyRejected, await Live.FailureAsync(Live.ConnectAsync(new() { Trust = TrustAnswer.Refuse }, _servers)));
        Assert.Null(_servers.Find(Server));
    }

    [LiveFact]
    public async Task AChangedCertificateStopsEvenWhenApproved()
    {
        _servers.Remember(Server, new(KnownServer.RdpCertificate, new byte[32], "starý"));
        var prompts = new Prompts();
        Assert.Equal(FailureKind.HostKeyRejected, await Live.FailureAsync(Live.ConnectAsync(prompts, _servers)));
        Assert.Equal("starý", Assert.Single(prompts.Certificates).PreviousFingerprint);
        Assert.Equal("starý", _servers.Find(Server)!.Fingerprint);
    }

    /// <summary>Na certifikát se neptá, ani na změněný, a ten schválený nechá být. Bez NLA se nepřipojí ani tak.</summary>
    [LiveFact]
    public async Task AnUncheckedServerMayShowAnyCertificate()
    {
        _servers.Remember(Server, new(KnownServer.RdpCertificate, new byte[32], "starý"));
        var prompts = new Prompts();
        await using (await Live.ConnectAsync(prompts, _servers, skipsServerCheck: true)) { }
        Assert.Empty(prompts.Certificates);
        Assert.Equal("starý", _servers.Find(Server)!.Fingerprint);
        Assert.Equal(FailureKind.UnsupportedServer, await Live.FailureAsync(Live.ConnectAsync(port: Live.PortWithoutNla, skipsServerCheck: true)));
    }

    [LiveFact]
    public async Task AServerWithoutNlaGetsNothing()
    {
        var prompts = new Prompts();
        Assert.Equal(FailureKind.UnsupportedServer, await Live.FailureAsync(Live.ConnectAsync(prompts, port: Live.PortWithoutNla)));
        Assert.Empty(prompts.Certificates);
    }

    [LiveFact]
    public async Task InputReachesTheServer()
    {
        await using var session = await Live.ConnectAsync(servers: _servers);
        var generation = session.Layout.Generation;
        await Live.RunAsync(": > /tmp/xev.log");
        // Do okna xev na 100, 600. Vstup pro jiné rozložení se zahodí.
        session.SendPointer(new(150, 650), PointerButtons.Right, generation + 1);
        session.SendPointer(new(200, 700), PointerButtons.None, generation);
        session.SendPointer(new(200, 700), PointerButtons.Left, generation);
        session.SendPointer(new(210, 705), PointerButtons.Left, generation);
        session.SendPointer(new(210, 705), PointerButtons.None, generation);
        session.SendScroll(new(210, 705), new(0, 1, false), generation);
        session.SendKey(new(KeyUsage.LeftShift, KeyPhase.Down, null));
        session.SendKey(new(0x04, KeyPhase.Down, null));
        // Uvolnění zařídí až ReleaseAll.
        session.ReleaseAll();
        session.SendKey(new(0x4F, KeyPhase.Down, null));
        session.SendKey(new(0x4F, KeyPhase.Up, null));
        var log = "";
        await Live.UntilAsync("šipka vpravo", async () => (log = await Live.RunAsync("cat /tmp/xev.log")).Contains("Right)"));
        var events = Events(log);
        Assert.DoesNotContain("button 3", log);
        Assert.Contains("root:(210,705)", log);
        Assert.Equal(["ButtonPress 1", "ButtonRelease 1", "ButtonPress 4", "ButtonRelease 4"], events.Where(line => line.StartsWith("Button")));
        Assert.Equal(["KeyPress Shift_L", "KeyPress A", "KeyRelease A", "KeyRelease Shift_L", "KeyPress Right"], events.Where(line => line.StartsWith("Key")).Take(5));
    }

    /// <summary>Ze zápisu xev druh události a klávesa nebo tlačítko.</summary>
    internal static List<string> Events(string log)
    {
        List<string> events = [];
        var kind = "";
        foreach (var line in log.Split('\n'))
        {
            if (line.Contains(" event, serial")) kind = line.Split(' ')[0];
            else if (kind.StartsWith("Button") && line.Split("button ") is [_, var button]) events.Add($"{kind} {button.Split(',')[0]}");
            else if (kind.StartsWith("Key") && line.Split("(keysym ") is [_, var key]) events.Add($"{kind} {key.Split(", ")[1].Split(')')[0]}");
        }
        return events;
    }

    [LiveFact]
    public async Task AHiddenWindowGetsTheWholePictureBack()
    {
        await using var session = await Live.ConnectAsync(servers: _servers);
        var damages = new System.Collections.Concurrent.ConcurrentQueue<PixelRect>();
        session.SetSuspended(true);
        await Task.Delay(300);
        session.PictureChanged += damage => damages.Enqueue(damage.Bounds);
        // Hodiny na serveru se překreslují každou sekundu.
        await Task.Delay(2500);
        Assert.Empty(damages);
        session.SetSuspended(false);
        await Live.UntilAsync("celý obraz", () => damages.Contains(new PixelRect(Live.Size)));
        await Live.UntilAsync("další změny", () => damages.Count > 1);
    }

    // Zrušení a konec

    [LiveFact]
    public async Task CanBeCancelledAnywhere()
    {
        using (var before = new CancellationTokenSource())
        {
            before.Cancel();
            Assert.Equal(FailureKind.Cancelled, await Live.FailureAsync(Live.ConnectAsync(cancellation: before.Token)));
        }
        // Při otázce na heslo a na certifikát.
        foreach (var question in new[] { typeof(CredentialRequest), typeof(TrustRequest) })
        {
            using var cancel = new CancellationTokenSource();
            var prompts = new Prompts { OnAsked = request => { if (request.GetType() == question) cancel.Cancel(); } };
            Assert.Equal(FailureKind.Cancelled, await Live.FailureAsync(Live.ConnectAsync(prompts, cancellation: cancel.Token)));
        }
        // Při hledání počítače, na začátku přihlašování a při čekání na obraz.
        foreach (var phase in new[] { ConnectionPhase.ReachingHost, ConnectionPhase.Authenticating, ConnectionPhase.PreparingDisplays })
        {
            using var cancel = new CancellationTokenSource();
            var clock = new Stopwatch();
            var phases = new Phases(seen =>
            {
                if (seen != phase) return;
                clock.Start();
                cancel.Cancel();
            });
            Assert.Equal(FailureKind.Cancelled, await Live.FailureAsync(Live.ConnectAsync(servers: _servers, progress: phases, cancellation: cancel.Token)));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"{phase}: {clock.Elapsed}");
        }
        Assert.Equal(FailureKind.Cancelled, await Live.FailureAsync(Live.ConnectAsync(new() { Passwords = [] })));
    }

    /// <summary>Server, který spojení přijme a mlčí, zrušení nezdrží.</summary>
    [LiveFact]
    public async Task CanBeCancelledDuringTheHandshake()
    {
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        using var cancel = new CancellationTokenSource(500);
        var connecting = Live.ConnectAsync(port: (ushort)((System.Net.IPEndPoint)silent.LocalEndpoint).Port, cancellation: cancel.Token);
        Assert.Equal(FailureKind.Cancelled, await Live.FailureAsync(connecting.WaitAsync(TimeSpan.FromSeconds(2))));
        silent.Stop();
    }

    /// <summary>Obsluha události na konec relace i čeká, a přesto se nic nezasekne.</summary>
    [LiveFact]
    public async Task CanBeClosedFromACallback()
    {
        await using var session = (RdpSession)await Live.ConnectAsync(servers: _servers);
        session.PictureChanged += _ => session.DisposeAsync().AsTask().Wait();
        Assert.Equal(EndKind.UserInitiated, (await session.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        await session.Closed.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Výjimka v obsluze ukončí relaci, ne aplikaci.</summary>
    [LiveFact]
    public async Task AnExceptionInACallbackEndsTheSession()
    {
        await using var session = await Live.ConnectAsync(servers: _servers);
        session.PictureChanged += _ => throw new FormatException("tajné");
        Assert.Equal(new SessionEnd(EndKind.ProtocolViolation, "FormatException"), await session.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [LiveFact]
    public async Task ALostConnectionIsWorthReconnecting()
    {
        using var relay = new Relay(Live.Port);
        await using var session = await Live.ConnectAsync(port: relay.Port);
        relay.Break();
        Assert.Equal(EndKind.ConnectionLost, (await session.Completion.WaitAsync(TimeSpan.FromSeconds(20))).Kind);
    }

    [LiveFact]
    public async Task TwentyConnectionsLeaveNothingBehind()
    {
        List<WeakReference> sessions = [await OnceAsync()];
        using var process = Process.GetCurrentProcess();
        var threads = process.Threads.Count;
        for (var i = 0; i < 20; i++) sessions.Add(await OnceAsync());
        await Live.UntilAsync("uvolnění relací", () =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return sessions.TrueForAll(session => !session.IsAlive);
        });
        process.Refresh();
        Assert.True(process.Threads.Count < threads + 10, $"{threads} → {process.Threads.Count} vláken");

        [MethodImpl(MethodImplOptions.NoInlining)]
        async Task<WeakReference> OnceAsync()
        {
            var session = await Live.ConnectAsync(servers: _servers);
            await session.DisposeAsync();
            return new(session);
        }
    }
}
