using RemoteApps.Kit;
using RemoteApps.Rdp;
using Rfb.Core.Desktop;
using Rfb.Core.Session;

namespace RemoteApps.Win;

/// <summary>Jediné místo, kde aplikace otevírá spojení k ploše. Terminál má vlastní konektor v RemoteApps.Ssh.</summary>
internal static class CoreConnector
{
    public static Task<IDesktopSession> ConnectAsync(
        ConnectRequest request, IKnownServers servers, RdpPreferences preferences, IProgress<ConnectionPhase> progress, CancellationToken cancellation) => request.Profile switch
    {
        // Profil s tunelem sem relace nepustí; kdyby ano, nesmí se připojit napřímo.
        { UsesTunnel: true } profile => throw new ConnectionFailedException(FailureKind.OtherProtocol, Texts.Limitation(profile)),
        { Kind: ProfileKind.Windows } => RdpConnector.ConnectAsync(request, servers, preferences, progress, cancellation),
        { Kind: ProfileKind.MacScreenSharing } profile => MacSession.ConnectAsync(
            profile.Endpoint, new MacSessionOptions { WantsClipboard = profile.SharesClipboard, ClientName = "RemoteApps" },
            request.Prompts.CredentialsAsync, progress, cancellation),
        _ => throw new ConnectionFailedException(FailureKind.OtherProtocol),
    };
}
