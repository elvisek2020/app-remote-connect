using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Otevře relaci. Chybu hlásí jako <see cref="ConnectionFailedException"/>.</summary>
public delegate Task<IDesktopSession> SessionConnector(
    ConnectionProfile profile, CredentialProvider credentials, IProgress<ConnectionPhase> progress, CancellationToken cancellation);

public abstract record SessionState
{
    private SessionState() { }

    public sealed record Idle : SessionState;
    /// <param name="Phase">Null, dokud jádro nic neohlásilo.</param>
    public sealed record Connecting(ConnectionPhase? Phase) : SessionState;
    public sealed record Connected : SessionState;
    /// <param name="Attempt">Kolikátý pokus o obnovení čeká nebo běží, od 1.</param>
    public sealed record Reconnecting(int Attempt) : SessionState;
    public sealed record Failed(FailureKind Kind, string? Detail = null) : SessionState;
    public sealed record Ended(SessionEnd Reason) : SessionState;
}
