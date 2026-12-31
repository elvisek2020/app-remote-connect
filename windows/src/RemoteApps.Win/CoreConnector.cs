using RemoteApps.Kit;
using RemoteApps.Rdp;
using Rfb.Core.Desktop;
using Rfb.Core.Session;

namespace RemoteApps.Win;

/// <summary>Jediné místo, kde aplikace otevírá spojení k ploše. Terminál má vlastní konektor v RemoteApps.Ssh.</summary>
internal static class CoreConnector
{
    public static Task<IDesktopSession> ConnectAsync(
        ConnectRequest request, IKnownServers servers, IProgress<ConnectionPhase> progress, CancellationToken cancellation) => request.Profile switch
    {
        { Kind: ProfileKind.Demo } => DemoSession.ConnectAsync(request, progress, cancellation),
        { Kind: ProfileKind.Windows } => RdpConnector.ConnectAsync(request, servers, progress, cancellation),
        // Profil s tunelem sem relace nepustí; kdyby ano, nesmí se připojit napřímo.
        { Kind: ProfileKind.MacScreenSharing, Tunnel: null } profile => MacSession.ConnectAsync(
            profile.Endpoint, new MacSessionOptions { WantsClipboard = profile.SharesClipboard, ClientName = "RemoteApps" },
            request.Prompts.CredentialsAsync, progress, cancellation),
        var profile => throw new ConnectionFailedException(FailureKind.OtherProtocol, Texts.Limitation(profile)),
    };
}
