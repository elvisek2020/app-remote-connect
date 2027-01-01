using System.Runtime.InteropServices;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp.Tests;

public class ConnectorTests
{
    private static readonly byte[] First = [.. Enumerable.Range(0, 32).Select(value => (byte)value)], Second = [.. First.Reverse()];

    [Fact]
    public void Accounts()
    {
        Assert.Equal(("FIRMA", "jana"), RdpConnector.Account(@"FIRMA\jana"));
        Assert.Equal((null, "jana@firma.cz"), RdpConnector.Account("jana@firma.cz"));
        Assert.StartsWith("SHA256:00:01:02:", CertificatePolicy.Fingerprint(First));
    }

    /// <summary>Totéž v knihovně hlídá test structures_keep_their_layout. Kratší struktura by znamenala čtení cizí paměti.</summary>
    [Fact]
    public unsafe void StructuresMatchTheLibrary()
    {
        static int Offset<T>(string field) => (int)Marshal.OffsetOf<T>(field);
        Assert.Equal((72, 24), (sizeof(RdpOptions), sizeof(RdpStatistics)));
        Assert.Equal((8, 32, 44, 48), (Offset<RdpOptions>("Port"), Offset<RdpOptions>("Password"), Offset<RdpOptions>("ScalePercent"), Offset<RdpOptions>("KeyboardLayout")));
        Assert.Equal((52, 56, 64), (Offset<RdpOptions>("Clipboard"), Offset<RdpOptions>("Graphics"), Offset<RdpOptions>("SharedFolder")));
        Assert.Equal((8, 16, 20), (Offset<RdpStatistics>("Frames"), Offset<RdpStatistics>("Encoding"), Offset<RdpStatistics>("Folder")));
        Assert.Equal((0u, 1u, 2u), ((uint)RdpGraphics.Classic, (uint)RdpGraphics.Pipeline, (uint)RdpGraphics.H264));
    }

    [Fact]
    public void OnlyALostNetworkIsWorthReconnecting()
    {
        foreach (var reason in Enum.GetValues<RdpEnd>())
        {
            var isLost = reason is RdpEnd.ConnectionLost or RdpEnd.Unreachable or RdpEnd.TimedOut;
            Assert.Equal(isLost, RdpSession.EndOf(reason, "").Kind == EndKind.ConnectionLost);
        }
    }

    [Fact]
    public void FailuresKeepTheirMeaning()
    {
        Assert.Equal(FailureKind.AuthenticationFailed, RdpConnector.FailureOf(RdpEnd.WrongCredentials, "").Kind);
        Assert.Equal(FailureKind.PermissionDenied, RdpConnector.FailureOf(RdpEnd.AccountRefused, "").Kind);
        Assert.Equal(FailureKind.UnsupportedServer, RdpConnector.FailureOf(RdpEnd.NlaUnavailable, "").Kind);
        Assert.Equal("proč", RdpConnector.FailureOf(RdpEnd.Failed, "proč").Detail);
        Assert.Null(RdpConnector.FailureOf(RdpEnd.Failed, "").Detail);
    }

    /// <summary>Důvod se pozná jen podle textu z knihovny, takže se nesmí rozejít s jejími zdrojáky.</summary>
    [Fact]
    public void ARedirectionIsExplained()
    {
        const string text = "Server připojení předává jinému počítači (pc2.firma.local:3389). Heslo mu aplikace neposlala. Jestli se k němu chceš připojit, přidej ho jako samostatné připojení.";
        Assert.Contains(text.Replace("pc2.firma.local:3389", "{}"), Source("outcome.rs"));
        Assert.Equal(new SessionEnd(EndKind.Redirected, "Cíl: pc2.firma.local:3389"), RdpSession.EndOf(RdpEnd.Failed, text));
        var failure = RdpConnector.FailureOf(RdpEnd.Failed, text);
        Assert.Equal((FailureKind.Redirected, "Cíl: pc2.firma.local:3389"), (failure.Kind, failure.Detail));
        Assert.Equal(EndKind.ProtocolViolation, RdpSession.EndOf(RdpEnd.Failed, "něco jiného").Kind);
        Assert.Equal(EndKind.ConnectionLost, RdpSession.EndOf(RdpEnd.ConnectionLost, text).Kind);
    }

    /// <summary>Zdroják knihovny RDP.</summary>
    private static string Source(string file)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (Path.Combine(folder.FullName, "rdp", "core", "src", file) is var path && File.Exists(path)) return File.ReadAllText(path);
        throw new FileNotFoundException(file);
    }

    /// <summary>Po rozbitém dekodéru se další spojení z téhož okna obejde bez H.264. Obyčejný výpadek na tom nic nemění.</summary>
    [Fact]
    public async Task ABrokenDecoderIsNotUsedAgain()
    {
        Assert.Contains($"\"{DecoderWatch.Broken}\"", Source("session.rs"));
        var (watch, preferences) = (new DecoderWatch(), new RdpPreferences(RdpGraphics.H264, "/složka"));
        await watch.WatchAsync(Task.FromResult(new SessionEnd(EndKind.ConnectionLost, "výpadek")));
        await watch.WatchAsync(Task.FromException<SessionEnd>(new IOException()));
        Assert.Equal(preferences, watch.Adjust(preferences));
        await watch.WatchAsync(Task.FromResult(RdpSession.EndOf(RdpEnd.ConnectionLost, DecoderWatch.Broken)));
        Assert.Equal(preferences with { Graphics = RdpGraphics.Pipeline }, watch.Adjust(preferences));
        Assert.Equal(new(), watch.Adjust(new()));
        Assert.Equal(preferences, new DecoderWatch().Adjust(preferences));
    }

    [Fact]
    public async Task OneCertificateIsApprovedPerAttempt()
    {
        var (servers, prompts, server) = (new InMemoryKnownServers(), new Prompts { Trust = TrustAnswer.Once }, new Endpoint("pc", 3389));
        var policy = new CertificatePolicy(server, servers, prompts);
        Assert.Null(policy.Trusted);
        await policy.SettleAsync(First, default);
        Assert.Equal(First, policy.Trusted);
        Assert.Null(servers.Find(server));
        var error = await Assert.ThrowsAsync<ConnectionFailedException>(() => policy.SettleAsync(Second, default));
        Assert.Equal(FailureKind.HostKeyRejected, error.Kind);
        Assert.Single(prompts.Certificates);
    }

    /// <summary>Ani kladná odpověď změněný certifikát nepustí a nic nepřepíše.</summary>
    [Fact]
    public async Task AChangedCertificateCannotBeApproved()
    {
        var (servers, prompts, server) = (new InMemoryKnownServers(), new Prompts { Trust = TrustAnswer.Remember }, new Endpoint("pc", 3389));
        servers.Remember(server, new(KnownServer.RdpCertificate, First, "starý"));
        var policy = new CertificatePolicy(server, servers, prompts);
        Assert.Equal(First, policy.Trusted);
        await Assert.ThrowsAsync<ConnectionFailedException>(() => policy.SettleAsync(Second, default));
        Assert.Equal("starý", Assert.Single(prompts.Certificates).PreviousFingerprint);
        Assert.Equal(First, servers.Find(server)!.KeyData);
        Assert.Equal(First, policy.Trusted);
    }

    [Fact]
    public async Task AKeyOfAnotherKindIsNotTrusted()
    {
        var (servers, server) = (new InMemoryKnownServers(), new Endpoint("pc", 3389));
        servers.Remember(server, new("ssh-ed25519", First, "klíč SSH"));
        var policy = new CertificatePolicy(server, servers, new Prompts());
        Assert.Null(policy.Trusted);
        await Assert.ThrowsAsync<ConnectionFailedException>(() => policy.SettleAsync(First, default));
    }

    [Fact]
    public async Task AClosedPortFailsWithoutAsking()
    {
        var prompts = new Prompts();
        var error = await Assert.ThrowsAsync<ConnectionFailedException>(() => Live.ConnectAsync(prompts, port: 1));
        Assert.Equal((FailureKind.Unreachable, 0), (error.Kind, prompts.Asked.Count));
    }

    [Fact]
    public async Task ATunnelIsNotBypassed()
    {
        foreach (var profile in new ConnectionProfile[]
        {
            new() { Kind = ProfileKind.Windows, Host = "127.0.0.1", Port = 1, Tunnel = new("brana") },
            new() { Kind = ProfileKind.Windows, Host = "127.0.0.1", Port = 1, SshTunnel = Guid.NewGuid() },
        })
        {
            var error = await Assert.ThrowsAsync<ConnectionFailedException>(
                () => RdpConnector.ConnectAsync(new(profile, new Prompts()), new InMemoryKnownServers(), new(), new Phases(), default));
            Assert.Equal(FailureKind.UnsupportedServer, error.Kind);
        }
    }
}
