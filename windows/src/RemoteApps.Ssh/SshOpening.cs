using RemoteApps.Kit;
using Renci.SshNet;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh;

/// <param name="UnlockedPassphrase">Heslo, které při přihlášení otevřelo klíč.</param>
/// <param name="Notice">Sdělení k přihlášení, třeba že klíč nešel použít a stačilo heslo.</param>
internal sealed record OpenedConnection(SshConnection Connection, string? UnlockedPassphrase, string? Notice);

/// <summary>Cesta k přihlášenému spojení, společná pro terminál i soubory: klíč serveru, účet, klíč a otázky.</summary>
internal static class SshOpening
{
    /// <param name="create"><inheritdoc cref="SshConnection.OpenAsync" path="/param[@name='create']"/></param>
    /// <exception cref="ConnectionFailedException"/>
    public static async Task<OpenedConnection> OpenAsync(
        ConnectRequest request, IKnownServers servers, ISshKeyStore keys, SshTimeouts timeouts, Func<ConnectionInfo, BaseClient> create,
        IProgress<ConnectionPhase> progress, CancellationToken cancellation)
    {
        // Tunel se nesmí tiše obejít přímým spojením.
        if (Texts.Limitation(request.Profile) is { } limitation) throw new ConnectionFailedException(FailureKind.OtherProtocol, limitation);
        var (server, username, prompts) = (request.Profile.Endpoint, request.Profile.Username, request.Prompts);
        var (identity, keyFailure) = LoadIdentity(request.Profile, keys);
        var trusted = servers.Find(server);
        string? unlockedPassphrase = null;
        while (true)
        {
            progress.Report(ConnectionPhase.ReachingHost);
            var login = new SshLogin(server, username, identity, prompts, cancellation);
            SshConnection connection;
            try
            {
                connection = await SshConnection.OpenAsync(server, username, trusted, request.Profile.SkipsServerCheck, login, timeouts, create, progress, cancellation).ConfigureAwait(false);
            }
            catch (UntrustedServerException error)
            {
                // Rozmýšlí se bez otevřeného spojení, takže rozhodnutí nespěchá. Nové pak smí ukázat už jen schválený klíč.
                trusted = await ApproveAsync(servers, prompts, server, error.Presented, trusted, cancellation).ConfigureAwait(false);
                continue;
            }
            catch (ConnectionFailedException) when (login.IsKeyUnwelcome)
            {
                (identity, unlockedPassphrase) = (null, login.UnlockedPassphrase);
                continue;
            }
            catch (ConnectionFailedException error) when (error.Kind == FailureKind.AuthenticationFailed && error.Detail is null && (keyFailure ?? login.KeyFailure) is { } reason)
            {
                throw new ConnectionFailedException(FailureKind.AuthenticationFailed, reason, error);
            }
            var notice = (keyFailure ?? login.KeyFailure) is { } failure ? $"{failure} Použilo se heslo." : null;
            return new(connection, login.UnlockedPassphrase ?? unlockedPassphrase, notice);
        }
    }

    private static async Task<KnownServer> ApproveAsync(
        IKnownServers servers, ISessionPrompts prompts, Endpoint server, KnownServer presented, KnownServer? trusted, CancellationToken cancellation)
    {
        var answer = await prompts.TrustAsync(new(server, presented.Algorithm, presented.Fingerprint, trusted?.Fingerprint), cancellation).ConfigureAwait(false);
        if (cancellation.IsCancellationRequested) throw new ConnectionFailedException(FailureKind.Cancelled);
        // Změněný klíč, i kdyby byl jiného druhu, se nedá odkliknout. Otázka jen ukáže, co se stalo.
        if (trusted is not null || answer == TrustAnswer.Refuse) throw new ConnectionFailedException(FailureKind.HostKeyRejected);
        if (answer == TrustAnswer.Remember) servers.Remember(server, presented);
        return presented;
    }

    /// <summary>Když klíč nejde načíst, zbývá přihlášení heslem.</summary>
    private static (SshIdentity? Identity, string? Failure) LoadIdentity(ConnectionProfile profile, ISshKeyStore keys)
    {
        try
        {
            switch (profile.SshLogin)
            {
                case SshLoginMethod.DeviceKey:
                    // Teď jen ověří, že klíč jde načíst; v paměti pak bude až ve chvíli, kdy se jím podepisuje.
                    SshKeyFiles.Clear(SshKeyFiles.LoadDeviceKey(keys));
                    return (new("tohoto počítače", false, _ => SshKeyFiles.LoadDeviceKey(keys)), null);
                case SshLoginMethod.ImportedKey(var id):
                    if (keys.Load(id) is not { } key) return (null, "Importovaný klíč už v aplikaci není. Jiný vybereš v úpravě připojení nebo přístupových údajů.");
                    var file = SshKeyFile.Parse(key.File);
                    return (new(key.Info.Name, file.IsEncrypted, file.Open), null);
                default:
                    return (null, null);
            }
        }
        catch (Exception error) when (error is SecretStoreException or SshKeyImportException)
        {
            var name = profile.SshLogin is SshLoginMethod.DeviceKey ? "Klíč tohoto počítače" : "Importovaný klíč";
            return (null, $"{name} nejde načíst. {error.Message}");
        }
    }
}
