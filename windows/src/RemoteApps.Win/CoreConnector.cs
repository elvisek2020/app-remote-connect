using RemoteApps.Kit;
using Rfb.Core.Desktop;
using Rfb.Core.Session;

namespace RemoteApps.Win;

/// <summary>Jediné místo, kde aplikace otevírá spojení.</summary>
internal static class CoreConnector
{
    public static Task<IDesktopSession> ConnectAsync(
        ConnectionProfile profile, CredentialProvider credentials, IProgress<ConnectionPhase> progress, CancellationToken cancellation) => profile switch
    {
        { Kind: ProfileKind.Demo } => DemoSession.ConnectAsync(profile, credentials, progress, cancellation),
        // Profil s tunelem sem relace nepustí; kdyby ano, nesmí se připojit napřímo.
        { Kind: ProfileKind.MacScreenSharing, Tunnel: null } => MacSession.ConnectAsync(
            profile.Endpoint, new MacSessionOptions { WantsClipboard = profile.SharesClipboard, ClientName = "RemoteApps" }, credentials, progress, cancellation),
        _ => throw new ConnectionFailedException(FailureKind.OtherProtocol, Texts.Limitation(profile)),
    };
}
