// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopTransport/TCPByteStream.swift), upraveno pro RemoteApps.

using System.Net;
using System.Net.Sockets;
using Rfb.Core.Desktop;

namespace Rfb.Core.Session;

/// <summary>Otevře TCP spojení. Adresy, na které se jméno přeloží, zkouší s malým odstupem souběžně a vezme první, která odpoví.</summary>
internal static class TcpConnector
{
    /// <summary>Uspaný Mac přijme spojení až 9–11 s po prvním pokusu.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    /// <summary>První paket do VPN na vyžádání tunel teprve probudí, proto se neúspěch zkouší znovu.</summary>
    private static readonly TimeSpan[] RedialDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];
    private static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(250);

    public static async Task<Stream> ConnectAsync(Endpoint server, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Limit);
        SocketException? last = null;
        try
        {
            for (var round = 0; ; round++)
            {
                try
                {
                    return new NetworkStream(await DialAsync(server, limit.Token).ConfigureAwait(false), ownsSocket: true);
                }
                catch (SocketException error)
                {
                    last = error;
                    if (round == RedialDelays.Length) throw Failure(server, error);
                }
                await Task.Delay(RedialDelays[round], limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw last is null ? new ConnectionFailedException(FailureKind.TimedOut) : Failure(server, last);
        }
    }

    private static ConnectionFailedException Failure(Endpoint server, SocketException error) => error.SocketErrorCode switch
    {
        SocketError.TimedOut => new(FailureKind.TimedOut, null, error),
        SocketError.ConnectionRefused => new(FailureKind.Unreachable, $"Počítač na portu {server.Port} spojení odmítl.", error),
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => new(FailureKind.Unreachable, $"Adresu {server.Host} se nepodařilo najít.", error),
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostDown =>
            new(FailureKind.Unreachable, "K počítači nevede cesta.", error),
        _ => new(FailureKind.Unreachable, error.Message, error),
    };

    private static async Task<Socket> DialAsync(Endpoint server, CancellationToken cancellation)
    {
        var addresses = Interleaved(await Dns.GetHostAddressesAsync(server.Host, cancellation).ConfigureAwait(false));
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        List<Task> running = [];
        var error = new SocketException((int)SocketError.HostNotFound);
        try
        {
            for (var next = 0; ;)
            {
                if (next < addresses.Count) running.Add(OpenAsync(new(addresses[next++], server.Port), race.Token));
                else if (running.Count == 0) throw error;
                // Další adresa se zkusí po chvíli, nebo hned, když některá selže.
                var pause = Task.Delay(next < addresses.Count ? Stagger : Timeout.InfiniteTimeSpan, race.Token);
                var finished = await Task.WhenAny([.. running, pause]).ConfigureAwait(false);
                if (finished is not Task<Socket> attempt)
                {
                    await finished.ConfigureAwait(false);
                    continue;
                }
                running.Remove(attempt);
                try { return await attempt.ConfigureAwait(false); }
                catch (SocketException failure) { error = failure; }
            }
        }
        finally
        {
            await race.CancelAsync().ConfigureAwait(false);
            foreach (var attempt in running.OfType<Task<Socket>>()) _ = DisposeLateAsync(attempt);
        }
    }

    /// <summary>Střídá IPv6 a IPv4, aby jedna nefunkční rodina nezdržela druhou; začíná tím, co systém dal první.</summary>
    internal static List<IPAddress> Interleaved(IPAddress[] addresses)
    {
        if (addresses.Length == 0) return [];
        var preferred = addresses.Where(address => address.AddressFamily == addresses[0].AddressFamily).ToList();
        var others = addresses.Except(preferred).ToList();
        List<IPAddress> order = [];
        for (var index = 0; index < Math.Max(preferred.Count, others.Count); index++)
        {
            if (index < preferred.Count) order.Add(preferred[index]);
            if (index < others.Count) order.Add(others[index]);
        }
        return order;
    }

    private static async Task<Socket> OpenAsync(IPEndPoint address, CancellationToken cancellation)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            // Zmizelý počítač se pozná asi za 90 s. Kratší časy ukončovaly zdravá spojení přes úspornou Wi-Fi.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 6);
            await socket.ConnectAsync(address, cancellation).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task DisposeLateAsync(Task<Socket> attempt)
    {
        try { (await attempt.ConfigureAwait(false)).Dispose(); }
        catch (Exception) { /* Prohrála závod; na její chybě nezáleží. */ }
    }
}
