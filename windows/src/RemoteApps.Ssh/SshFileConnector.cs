using RemoteApps.Kit;
using Renci.SshNet;

namespace RemoteApps.Ssh;

/// <summary>Soubory na serveru SSH přes SFTP. Přihlašuje se stejně jako terminál, ale vlastním spojením.</summary>
public static class SshFileConnector
{
    /// <inheritdoc cref="SshTerminalConnector.Create(IKnownServers, ISshKeyStore)"/>
    public static FileConnector Create(IKnownServers servers, ISshKeyStore keys) => Create(servers, keys, SshTimeouts.Standard);

    internal static FileConnector Create(IKnownServers servers, ISshKeyStore keys, SshTimeouts timeouts) => async (request, progress, cancellation) =>
    {
        var (connection, passphrase, notice) = await SshOpening.OpenAsync(
            request, servers, keys, timeouts, info => new SftpClient(info) { OperationTimeout = timeouts.Answer }, progress, cancellation).ConfigureAwait(false);
        return new SftpFiles(connection, timeouts, passphrase, notice);
    };
}
