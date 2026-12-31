using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rfb.Core.Desktop;
using Rfb.Core.Session;

namespace Rfb.Core.Tests.Session;

public class TcpConnectorTests
{
    private static ushort FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return (ushort)((IPEndPoint)probe.LocalEndpoint).Port;
    }

    [Fact]
    public async Task ReachesTheServerThroughWhicheverAddressAnswers()
    {
        // Jméno localhost má IPv6 i IPv4, server poslouchá jen na druhé.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        await using var stream = Assert.IsType<NetworkStream>(await TcpConnector.ConnectAsync(new("localhost", port), default));
        using var accepted = await listener.AcceptSocketAsync();
        Assert.True(stream.Socket.NoDelay);
        Assert.NotEqual(0, (int)stream.Socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Equal(30, (int)stream.Socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
        await stream.WriteAsync(new byte[] { 7 });
        var received = new byte[1];
        Assert.Equal(1, await accepted.ReceiveAsync(received));
    }

    /// <summary>VPN na vyžádání první pokus teprve probudí.</summary>
    [Fact]
    public async Task TriesAgainWhenTheFirstAttemptIsRefused()
    {
        var port = FreePort();
        var connecting = TcpConnector.ConnectAsync(new("127.0.0.1", port), default);
        await Task.Delay(300);
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        await using var stream = await connecting.WaitAsync(SessionRig.Patience);
    }

    [Fact]
    public async Task ARefusedConnectionSaysSo()
    {
        var failure = await Assert.ThrowsAsync<ConnectionFailedException>(() => TcpConnector.ConnectAsync(new("127.0.0.1", FreePort()), default));
        Assert.Equal(FailureKind.Unreachable, failure.Kind);
        Assert.Contains("odmítl", failure.Detail);
    }

    [Fact]
    public async Task CancellingStopsWaitingAtOnce()
    {
        using var cancel = new CancellationTokenSource(100);
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TcpConnector.ConnectAsync(new("127.0.0.1", FreePort()), cancel.Token));
        Assert.True(watch.ElapsedMilliseconds < 900);
    }

    [Fact]
    public void FamiliesTakeTurns()
    {
        IPAddress[] addresses = [.. new[] { "::1", "::2", "::3", "1.1.1.1" }.Select(IPAddress.Parse)];
        Assert.Equal(["::1", "1.1.1.1", "::2", "::3"], TcpConnector.Interleaved(addresses).Select(address => address.ToString()));
        Assert.Empty(TcpConnector.Interleaved([]));
    }
}
