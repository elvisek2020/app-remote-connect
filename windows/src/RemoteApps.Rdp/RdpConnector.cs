using System.Net.Sockets;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp;

/// <summary>Vzdálená plocha Windows přes RDP. Přihlašuje se jen přes NLA a certifikát, kterému nevěří systém, musí
/// schválit uživatel. Heslo odejde až potom.</summary>
public static class RdpConnector
{
    private const int MaximumAttempts = 3;
    /// <summary>Přihlášení i první obraz dohromady. Přihlášení k účtu může Windows chvíli trvat.</summary>
    private static readonly TimeSpan FirstPictureLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReachLimit = TimeSpan.FromSeconds(30);
    /// <summary>První paket do VPN na vyžádání tunel teprve probudí, proto se neúspěch zkouší znovu.</summary>
    private static readonly TimeSpan[] RedialDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    /// <summary>Jestli tenhle počítač umí rozbalit H.264. Zjišťuje se jednou, mimo vlákno volajícího.</summary>
    public static Task<bool> IsH264AvailableAsync() => Task.Run(() =>
    {
        try { return Native.IsH264Available(); }
        // Že knihovna chybí, řekne až připojení. Tady by to vypadalo, že chybí jen H.264.
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return true; }
    });

    /// <summary>Připojí se a vrátí relaci, až má první obraz.</summary>
    /// <exception cref="ConnectionFailedException">Připojení se nepovedlo nebo bylo zrušeno.</exception>
    public static async Task<IDesktopSession> ConnectAsync(
        ConnectRequest request, IKnownServers servers, RdpPreferences preferences, IProgress<ConnectionPhase> progress, CancellationToken cancellation)
    {
        var server = request.Profile.Endpoint;
        // Tunel se nesmí tiše obejít přímým spojením.
        if (request.Profile.UsesTunnel) throw new ConnectionFailedException(FailureKind.UnsupportedServer, "RDP přes SSH tunel aplikace zatím neumí.");
        try
        {
            progress.Report(ConnectionPhase.ReachingHost);
            await ReachAsync(server, cancellation).ConfigureAwait(false);
            var certificate = new CertificatePolicy(server, servers, request.Prompts);
            string? previousFailure = null;
            for (var attempt = 1; attempt <= MaximumAttempts; attempt++)
            {
                var credentials = await request.Prompts.CredentialsAsync(new(server, attempt, previousFailure), cancellation).AsTask()
                    .WaitAsync(cancellation).ConfigureAwait(false) ?? throw new ConnectionFailedException(FailureKind.Cancelled);
                progress.Report(ConnectionPhase.Authenticating);
                try
                {
                    return await LogInAsync(request, preferences, credentials, certificate, progress, cancellation).ConfigureAwait(false);
                }
                catch (ConnectionFailedException error) when (error.Kind == FailureKind.AuthenticationFailed)
                {
                    previousFailure = error.Detail ?? "";
                }
            }
            throw new ConnectionFailedException(FailureKind.AuthenticationFailed, previousFailure);
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
        {
            throw new ConnectionFailedException(FailureKind.Cancelled, null, error);
        }
    }

    private static async Task<IDesktopSession> LogInAsync(
        ConnectRequest request, RdpPreferences preferences, Credentials credentials, CertificatePolicy certificate, IProgress<ConnectionPhase> progress, CancellationToken cancellation)
    {
        var (domain, username) = Account(credentials.Username);
        // Nula by v C jméno nebo heslo potichu zkrátila.
        if ((credentials.Username + request.Profile.Host).Contains('\0') || credentials.Password.Contains('\0'))
            throw new ConnectionFailedException(FailureKind.AuthenticationFailed, "Jméno nebo heslo obsahuje nepovolený znak.");
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var session = new RdpSession(
                new(request.Profile.Endpoint, domain, username, (request.Display ?? new(new(1440, 900), 100)).Normalized(),
                    request.KeyboardLayout, request.Profile.SharesClipboard, certificate.Trusted, request.Profile.SkipsServerCheck, preferences),
                () => progress.Report(ConnectionPhase.PreparingDisplays));
            (RdpEnd Reason, string Detail)? end;
            try
            {
                session.Start(credentials.Password);
                end = await session.Started.WaitAsync(FirstPictureLimit, cancellation).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // Rozloučení se serverem doběhne samo, zrušení na něj čekat nemusí.
                _ = session.DisposeAsync();
                throw error switch
                {
                    TimeoutException => new ConnectionFailedException(FailureKind.TimedOut, null, error),
                    DllNotFoundException or EntryPointNotFoundException or BadImageFormatException =>
                        new ConnectionFailedException(FailureKind.ProtocolViolation, "Knihovnu pro RDP se nepodařilo načíst. Nainstaluj aplikaci znovu.", error),
                    InvalidOperationException => new ConnectionFailedException(FailureKind.ProtocolViolation, error.Message, error),
                    _ => error,
                };
            }
            if (end is not var (reason, detail)) return session;
            await session.DisposeAsync().ConfigureAwait(false);
            if (reason != RdpEnd.CertificateRefused) throw FailureOf(reason, detail);
            await certificate.SettleAsync(session.PresentedCertificate, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>Zkusí port sama aplikace: o nedostupném počítači se tak uživatel dozví dřív, než zadá heslo.</summary>
    private static async Task ReachAsync(Endpoint server, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(ReachLimit);
        SocketException? last = null;
        try
        {
            for (var round = 0; ; round++)
            {
                try
                {
                    using var probe = new TcpClient();
                    await probe.ConnectAsync(server.Host, server.Port, limit.Token).ConfigureAwait(false);
                    return;
                }
                catch (SocketException error)
                {
                    last = error;
                    if (round == RedialDelays.Length) throw Unreachable(server, error);
                }
                await Task.Delay(RedialDelays[round], limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw last is null ? new(FailureKind.TimedOut) : Unreachable(server, last);
        }
    }

    private static ConnectionFailedException Unreachable(Endpoint server, SocketException error) => error.SocketErrorCode switch
    {
        SocketError.TimedOut => new(FailureKind.TimedOut, null, error),
        SocketError.ConnectionRefused => new(FailureKind.Unreachable, $"Počítač na portu {server.Port} spojení odmítl.", error),
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => new(FailureKind.Unreachable, $"Adresu {server.Host} se nepodařilo najít.", error),
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostDown =>
            new(FailureKind.Unreachable, "K počítači nevede cesta.", error),
        _ => new(FailureKind.Unreachable, error.Message, error),
    };

    /// <summary>FIRMA\jana na doménu a jméno. Tvar jana@firma.cz zvládnou Windows samy.</summary>
    internal static (string? Domain, string Name) Account(string username) =>
        username.IndexOf('\\') is var separator and >= 0 ? (username[..separator], username[(separator + 1)..]) : (null, username);

    internal static ConnectionFailedException FailureOf(RdpEnd reason, string detail) => new(reason switch
    {
        RdpEnd.WrongCredentials => FailureKind.AuthenticationFailed,
        RdpEnd.AccountRefused => FailureKind.PermissionDenied,
        RdpEnd.NlaUnavailable => FailureKind.UnsupportedServer,
        RdpEnd.TimedOut => FailureKind.TimedOut,
        RdpEnd.Unreachable or RdpEnd.ConnectionLost => FailureKind.Unreachable,
        RdpEnd.CertificateRefused => FailureKind.HostKeyRejected,
        RdpEnd.ClosedLocally => FailureKind.Cancelled,
        _ when RdpSession.RedirectionTarget(reason, detail) is not null => FailureKind.Redirected,
        _ => FailureKind.ProtocolViolation,
    }, RdpSession.RedirectionTarget(reason, detail) ?? (detail.Length == 0 ? null : detail));
}

/// <summary>Kterému certifikátu se při jednom připojování věří, když ho neověřil systém.</summary>
internal sealed class CertificatePolicy(Endpoint server, IKnownServers servers, ISessionPrompts prompts)
{
    private readonly KnownServer? _known = servers.Find(server);
    private byte[]? _approved;

    public byte[]? Trusted => _approved ?? (_known is { Algorithm: KnownServer.RdpCertificate } known ? known.KeyData : null);

    /// <summary>Zeptá se na certifikát, který server předložil. Vrátí se, jen když mu má další pokus věřit.</summary>
    public async Task SettleAsync(byte[]? presented, CancellationToken cancellation)
    {
        // Během jednoho připojování se schvaluje jen jednou; na jiný certifikát už se neptáme.
        if (presented is null || _approved is not null) throw new ConnectionFailedException(FailureKind.HostKeyRejected, "Server během přihlašování vyměnil certifikát.");
        var fingerprint = Fingerprint(presented);
        var answer = await prompts.TrustAsync(new(server, KnownServer.RdpCertificate, fingerprint, _known?.Fingerprint), cancellation).AsTask()
            .WaitAsync(cancellation).ConfigureAwait(false);
        // Zrušená otázka může vrátit i odmítnutí.
        cancellation.ThrowIfCancellationRequested();
        // Změněný certifikát se nedá odkliknout, ať je odpověď jakákoli.
        if (_known is not null) throw new ConnectionFailedException(FailureKind.HostKeyRejected, $"Certifikát se změnil. Schválený: {_known.Fingerprint}. Teď: {fingerprint}.");
        if (answer is not (TrustAnswer.Once or TrustAnswer.Remember)) throw new ConnectionFailedException(FailureKind.HostKeyRejected);
        if (answer == TrustAnswer.Remember) servers.Remember(server, new(KnownServer.RdpCertificate, presented, fingerprint));
        _approved = presented;
    }

    internal static string Fingerprint(byte[] digest) => "SHA256:" + BitConverter.ToString(digest).Replace('-', ':');
}
