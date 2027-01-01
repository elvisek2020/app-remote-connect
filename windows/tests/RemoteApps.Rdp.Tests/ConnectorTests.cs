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
                () => RdpConnector.ConnectAsync(new(profile, new Prompts()), new InMemoryKnownServers(), new Phases(), default));
            Assert.Equal(FailureKind.UnsupportedServer, error.Kind);
        }
    }
}
