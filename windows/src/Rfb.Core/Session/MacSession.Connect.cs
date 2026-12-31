// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/AppleScreenSharingBackend.swift), upraveno pro RemoteApps.

using Rfb.Core.Crypto;
using Rfb.Core.Desktop;

namespace Rfb.Core.Session;

public sealed record MacSessionOptions
{
    /// <summary>False: Mac naši schránku nedostane, svou neohlásí a <see cref="IDesktopSession.FetchClipboardAsync"/> vrací null.</summary>
    public bool WantsClipboard { get; init; } = true;
    /// <summary>Jméno aplikace. Mac ho v režimu Standard bez výběru relace nemá kde ukázat, zatím se tedy neposílá.</summary>
    public string ClientName { get; init; } = "RemoteApps";
}

public sealed partial class MacSession
{
    private const int MaximumAttempts = 3;

    /// <summary>Připojí se a vrátí relaci, až má první obraz.</summary>
    /// <exception cref="ConnectionFailedException">Připojení se nepovedlo nebo bylo zrušeno.</exception>
    public static Task<IDesktopSession> ConnectAsync(
        Endpoint server, MacSessionOptions options, CredentialProvider credentials, IProgress<ConnectionPhase>? progress, CancellationToken cancellation) =>
        ConnectAsync(token => TcpConnector.ConnectAsync(server, token), server, options, credentials, progress, new(), cancellation);

    /// <param name="open">Otevře nové spojení; volá se pro každý pokus o heslo znovu.</param>
    internal static async Task<IDesktopSession> ConnectAsync(
        Func<CancellationToken, Task<Stream>> open, Endpoint server, MacSessionOptions options, CredentialProvider credentials,
        IProgress<ConnectionPhase>? progress, SessionTuning tuning, CancellationToken cancellation)
    {
        progress?.Report(ConnectionPhase.ReachingHost);
        string? previousFailure = null;
        for (var attempt = 1; ; attempt++)
        {
            MacConnection? connection = null;
            var hasAsked = false;
            try
            {
                connection = new(await open(cancellation).ConfigureAwait(false), tuning.Time);
                if (attempt == 1) progress?.Report(ConnectionPhase.Negotiating);
                await LimitedAsync(async token => { await connection.ExpectAppleServerAsync(token).ConfigureAwait(false); return true; }).ConfigureAwait(false);

                hasAsked = true;
                // Odpověď uživatele limit nemá.
                var answer = await AskAsync(credentials, new(server, attempt, previousFailure), cancellation).ConfigureAwait(false)
                    ?? throw new ConnectionFailedException(FailureKind.Cancelled);
                progress?.Report(ConnectionPhase.Authenticating);
                var serverInit = await LimitedAsync(token => connection.LogInAsync(answer, token)).ConfigureAwait(false);
                var cipher = await LimitedAsync(token => connection.OpenAsync(options.WantsClipboard, token)).ConfigureAwait(false);

                progress?.Report(ConnectionPhase.PreparingDisplays);
                var session = new MacSession(connection, cipher, serverInit, server, options, tuning);
                // Zavřít ji od teď umí už jen ona sama.
                var opened = connection;
                connection = null;
                await session.WaitForPictureAsync(opened, cancellation).ConfigureAwait(false);
                return session;
            }
            catch (Exception error)
            {
                // Po zrušení nečeká zavření na nic, takže soket zmizí hned.
                if (connection is not null) await connection.CloseAsync(TimeSpan.Zero).ConfigureAwait(false);
                if (cancellation.IsCancellationRequested) throw new ConnectionFailedException(FailureKind.Cancelled, null, error);
                var failure = error is OperationCanceledException ? new(FailureKind.TimedOut, null, error) : SessionErrors.ToFailure(error);
                if (failure is null) throw;
                // Heslo odmítl už předchozí pokus. Chyba dalšího spojení to nesmí zakrýt, jinak by se totéž heslo poslalo znovu.
                if (previousFailure is not null && !hasAsked) throw new ConnectionFailedException(FailureKind.AuthenticationFailed, previousFailure, error);
                if (failure.Kind != FailureKind.AuthenticationFailed) throw failure;
                // Mac důvod neříká a po odmítnutí spojení zavře, takže další pokus potřebuje nové.
                previousFailure = error is SrpException { Error: SrpError.CredentialTooLong }
                    ? "Jméno nebo heslo je příliš dlouhé."
                    : "Jméno nebo heslo nesedí, nebo tenhle účet nesmí sdílet obrazovku.";
                if (attempt == MaximumAttempts) throw new ConnectionFailedException(FailureKind.AuthenticationFailed, previousFailure, error);
            }
        }

        async Task<T> LimitedAsync<T>(Func<CancellationToken, Task<T>> step)
        {
            using var limit = new CancellationTokenSource(tuning.HandshakeTimeout, tuning.Time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellation);
            return await step(either.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Na zrušení reaguje hned, i když na něj dotaz sám nereaguje.</summary>
    private static async Task<Credentials?> AskAsync(CredentialProvider credentials, CredentialRequest request, CancellationToken cancellation)
    {
        var question = credentials(request, cancellation).AsTask();
        try
        {
            return await question.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = question.ContinueWith(late => late.Exception, TaskScheduler.Default);
            throw new ConnectionFailedException(FailureKind.Cancelled);
        }
    }

    private async Task WaitForPictureAsync(MacConnection connection, CancellationToken cancellation)
    {
        ConnectionFailedException? failure;
        try
        {
            failure = await _ready.Task.WaitAsync(_tuning.FirstPictureTimeout, _tuning.Time, cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            failure = new(error is TimeoutException ? FailureKind.TimedOut : FailureKind.Cancelled, null, error);
            await connection.CloseAsync(TimeSpan.Zero).ConfigureAwait(false);
        }
        if (failure is null) return;
        await DisposeAsync().ConfigureAwait(false);
        throw failure;
    }
}
