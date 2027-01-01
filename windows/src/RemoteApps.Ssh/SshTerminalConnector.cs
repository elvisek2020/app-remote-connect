using RemoteApps.Kit;
using Renci.SshNet;

namespace RemoteApps.Ssh;

/// <summary>Terminál na serveru SSH.</summary>
public static class SshTerminalConnector
{
    /// <param name="servers">Schválené servery. Nový se sem uloží, jen když si to uživatel přeje.</param>
    /// <param name="keys">Klíče k přihlášení. Čtou se při každém připojení, takže smazaný klíč už znovu nepřihlásí.</param>
    public static TerminalConnector Create(IKnownServers servers, ISshKeyStore keys) => Create(servers, keys, SshTimeouts.Standard);

    internal static TerminalConnector Create(IKnownServers servers, ISshKeyStore keys, SshTimeouts timeouts) => async (request, size, progress, cancellation) =>
    {
        var (connection, passphrase, notice) = await SshOpening.OpenAsync(request, servers, keys, timeouts, info => new SshClient(info), progress, cancellation).ConfigureAwait(false);
        return await SshTerminal.OpenAsync(connection, size, timeouts, passphrase, notice, request.Profile.Tmux, cancellation).ConfigureAwait(false);
    };
}
