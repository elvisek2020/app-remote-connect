// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopTransport/SSHConnection.swift), upraveno pro RemoteApps.

using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh;

/// <summary>Server se prokázal jiným klíčem, než jakému věříme. Nic kromě výměny klíčů neproběhlo.</summary>
internal sealed class UntrustedServerException(KnownServer presented) : Exception
{
    public KnownServer Presented { get; } = presented;
}

/// <summary>Přihlášené spojení SSH.</summary>
internal sealed class SshConnection : IAsyncDisposable
{
    /// <summary>Jak dlouho se při zavírání čeká, než se server rozloučí. Mrtvý server neodpoví nikdy.</summary>
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(2);

    private readonly BaseClient _client;
    private readonly Lazy<Task> _closing;

    private SshConnection(BaseClient client, Session session)
    {
        _client = client;
        Session = session;
        _closing = new(CloseAsync);
    }

    /// <summary>Kvůli událostem. Chodí z vlákna, které čte ze sítě, a nesmí ho zdržet.</summary>
    public Session Session { get; }

    /// <summary>Klient, který vyrobil `create` v <see cref="OpenAsync"/>.</summary>
    public BaseClient Client => _client;

    /// <param name="trusted">Jediný klíč, který smí server ukázat. Null: zatím žádný.</param>
    /// <param name="skipsCheck">Uživatel u připojení zapnul „Neověřovat server“: platí první klíč, který server v tomhle spojení
    /// ukáže. Nikam se neukládá.</param>
    /// <param name="create">Čím se bude se serverem mluvit; <see cref="SftpClient"/> si hned po přihlášení otevře přenos souborů.</param>
    /// <exception cref="UntrustedServerException"/>
    /// <exception cref="ConnectionFailedException"/>
    public static async Task<SshConnection> OpenAsync(
        Endpoint server, string username, KnownServer? trusted, bool skipsCheck, SshLogin login, SshTimeouts timeouts,
        Func<ConnectionInfo, BaseClient> create, IProgress<ConnectionPhase> progress, CancellationToken cancellation)
    {
        Session? session = null;
        KnownServer? presented = null;
        byte[]? accepted = null;
        var methods = login.Methods(started =>
        {
            cancellation.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref session, started) is null) progress.Report(ConnectionPhase.Authenticating);
        });
        var info = new ConnectionInfo(server.Host, server.Port, username, methods) { Timeout = timeouts.Connect };
        SshAlgorithms.Restrict(info, trusted?.Algorithm);
        var client = create(info);
        client.ServerIdentificationReceived += (_, _) =>
        {
            info.Timeout = timeouts.Answer;
            progress.Report(ConnectionPhase.Negotiating);
        };
        // Přijde až po ověření podpisu, a znovu při každé obnově klíčů. Na uživatele se tu čekat nedá: výměna klíčů má
        // svůj časový limit, a přihlášení nesmí začít dřív, než je rozhodnuto.
        client.HostKeyReceived += (_, received) =>
        {
            var allowed = skipsCheck ? accepted ??= received.HostKey : trusted?.KeyData;
            received.CanTrust = allowed is not null && allowed.AsSpan().SequenceEqual(received.HostKey);
            if (!received.CanTrust && !skipsCheck) presented = new(KindOf(received.HostKeyName), received.HostKey, SshKeys.Fingerprint(received.HostKey));
        };

        var connecting = client.ConnectAsync(cancellation);
        try
        {
            await connecting.WaitAsync(cancellation).ConfigureAwait(false);
            return new(client, (Session)SshInternals.Session(client)!);
        }
        catch (Exception error)
        {
            // Zrušení nečeká, až to SSH.NET zjistí. Než začne přihlašování, skončí její vlákno nejpozději s časovým limitem.
            Abort(session);
            _ = DisposeLaterAsync(connecting, client);
            if (presented is { } untrusted && !cancellation.IsCancellationRequested) throw new UntrustedServerException(untrusted);
            // Přihlášení prošlo, jen server nespustil podsystém SFTP. Terminál si kanál otevírá až potom a sám.
            if (client is SftpClient && !cancellation.IsCancellationRequested && (error.GetType() == typeof(SshException) || error is NotSupportedException))
                throw new ConnectionFailedException(FailureKind.PermissionDenied, "Server nespustil přenos souborů (SFTP).", error);
            throw SshFailures.Translate(error, cancellation);
        }
    }

    private static async Task DisposeLaterAsync(Task connecting, BaseClient client)
    {
        await connecting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        client.Dispose();
    }

    /// <summary>Podpis a klíč se u RSA jmenují různě; změna podpisu není změna klíče.</summary>
    private static string KindOf(string algorithm) => algorithm is SshAlgorithms.RsaSha256 or SshAlgorithms.RsaSha512 ? SshAlgorithms.Rsa : algorithm;

    public void Send(Message message) => SshInternals.SendMessage(Session, message);

    /// <summary>Zavře spojení hned a bez rozloučení. Přeruší i odesílání, které uvázlo.</summary>
    public void Abort() => Abort(Session);

    private static void Abort(Session? session)
    {
        if (session is not null) SshInternals.Socket(session)?.Dispose();
    }

    public ValueTask DisposeAsync() => new(_closing.Value);

    private async Task CloseAsync()
    {
        var goodbye = Task.Run(_client.Dispose);
        if (await Task.WhenAny(goodbye, Task.Delay(CloseGrace)).ConfigureAwait(false) != goodbye) Abort();
        await goodbye.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
