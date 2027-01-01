using System.Net.Sockets;
using System.Runtime.CompilerServices;
using RemoteApps.Kit;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh;

/// <summary>Soubory na serveru přes jedno spojení SFTP.</summary>
internal sealed class SftpFiles : IRemoteFileSystem
{
    private readonly SshConnection _connection;
    private readonly SftpClient _client;
    private readonly object _files;
    private readonly TimeSpan _stall;
    private readonly CancellationTokenSource _closed = new();
    /// <summary>Od poslední kontroly něco přišlo.</summary>
    private int _heard;
    private readonly TaskCompletionSource<SessionEnd> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="connection">Otevřené klientem <see cref="SftpClient"/>. Spojení si převezme.</param>
    public SftpFiles(SshConnection connection, SshTimeouts timeouts, string? unlockedPassphrase, string? notice)
    {
        (_connection, _stall, UnlockedPassphrase, Notice) = (connection, timeouts.Stall, unlockedPassphrase, notice);
        _client = (SftpClient)connection.Client;
        _files = SshInternals.Files(_client)!;
        // Jak dlouho smí co trvat, hlídá LimitAsync. Limit SSH.NET by u pomalé linky skončil, i když data pořád odcházejí.
        _client.OperationTimeout = Timeout.InfiniteTimeSpan;
        Home = _client.WorkingDirectory;
        connection.Session.ErrorOccured += (_, error) => End(SshFailures.Describe(error.Exception));
        connection.Session.Disconnected += (_, _) => End("Server spojení ukončil.");
        // Spadnout mohlo i dřív, než se na to tady začalo čekat.
        if (!_client.IsConnected) End("Server spojení ukončil.");
        _ = WatchAsync(timeouts.KeepAlive);
    }

    public string Home { get; }
    public string? UnlockedPassphrase { get; }
    public string? Notice { get; }
    public Task<SessionEnd> Completion => _completion.Task;

    private void End(string reason) => _completion.TrySetResult(new(EndKind.ConnectionLost, reason));

    public ValueTask DisposeAsync()
    {
        _completion.TrySetResult(new(EndKind.UserInitiated));
        _closed.Cancel();
        return _connection.DisposeAsync();
    }

    /// <summary>Mrtvé spojení by se jinak poznalo, až když uživatel něco udělá. Během přenosu stačí, že se hýbe.</summary>
    private async Task WatchAsync(TimeSpan interval)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            for (var silence = 0; await timer.WaitForNextTickAsync(_closed.Token).ConfigureAwait(false);)
            {
                silence = Interlocked.Exchange(ref _heard, 0) != 0 ? 0 : silence + 1;
                if (silence == SshTimeouts.MaximumSilence)
                {
                    End("Server přestal odpovídat.");
                    _connection.Abort();
                    return;
                }
                _ = QuietlyAsync(ResolveAsync(".", _closed.Token));
            }
        }
        catch (OperationCanceledException) { }
    }

    // Procházení

    public async IAsyncEnumerable<RemoteEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken cancellation)
    {
        var handle = await AskAsync(token => SshInternals.OpenDirectory(_files, path, token), cancellation).ConfigureAwait(false);
        try
        {
            // Prázdná část místo konce by se od podivného serveru dala číst donekonečna.
            while (await AskAsync(token => SshInternals.ReadDirectory(_files, handle, token), cancellation).ConfigureAwait(false) is { Length: > 0 } part)
                foreach (var (name, attributes) in part) yield return Entry(name, attributes);
        }
        finally
        {
            // Výsledek nikoho nezajímá, ale bez zavření by serveru došla místa.
            _ = QuietlyAsync(AskAsync(token => SshInternals.Close(_files, handle, token), CancellationToken.None));
        }
    }

    public async Task<RemoteEntry?> FindAsync(string path, bool followsLinks, CancellationToken cancellation)
    {
        try
        {
            var attributes = await AskAsync(token => followsLinks ? _client.GetAttributesAsync(path, token) : SshInternals.Attributes(_files, path, token), cancellation).ConfigureAwait(false);
            // Mrtvý odkaz přeložit nejde a zbyl z něj odkaz sám.
            return followsLinks && attributes.IsSymbolicLink ? null : Entry(path[(path.LastIndexOf('/') + 1)..], attributes);
        }
        catch (RemoteFileException error) when (error.Problem == RemoteFileProblem.NotFound) { return null; }
    }

    private static RemoteEntry Entry(string name, SftpFileAttributes attributes)
    {
        var kind = attributes switch { { IsDirectory: true } => RemoteKind.Folder, { IsSymbolicLink: true } => RemoteKind.Link, { IsRegularFile: true } => RemoteKind.File, _ => RemoteKind.Other };
        // Server čas ani velikost poslat nemusí.
        var modified = attributes.LastWriteTimeUtc;
        return new(name, kind, Math.Max(0, attributes.Size), modified > DateTime.UnixEpoch ? new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc)) : null, Permissions(attributes));
    }

    private static int Permissions(SftpFileAttributes attributes) => new[]
    {
        attributes.OwnerCanRead, attributes.OwnerCanWrite, attributes.OwnerCanExecute,
        attributes.GroupCanRead, attributes.GroupCanWrite, attributes.GroupCanExecute,
        attributes.OthersCanRead, attributes.OthersCanWrite, attributes.OthersCanExecute,
    }.Aggregate(0, (bits, isSet) => bits << 1 | (isSet ? 1 : 0));

    public Task<string> ResolveAsync(string path, CancellationToken cancellation) => AskAsync(token => SshInternals.Resolve(_files, path, token), cancellation);

    // Úpravy

    public Task CreateFolderAsync(string path, CancellationToken cancellation) => AskAsync(token => SshInternals.CreateDirectory(_files, path, token), cancellation);
    public Task RemoveFileAsync(string path, CancellationToken cancellation) => AskAsync(token => SshInternals.RemoveFile(_files, path, token), cancellation);
    public Task RemoveFolderAsync(string path, CancellationToken cancellation) => AskAsync(token => SshInternals.RemoveDirectory(_files, path, token), cancellation);

    public Task RenameAsync(string from, string to, bool replaces, CancellationToken cancellation) => AskAsync(token =>
    {
        if (!replaces) return SshInternals.Rename(_files, from, to, token);
        SshInternals.Replace(_files, from, to);
        return Task.CompletedTask;
    }, cancellation);

    public Task SetPermissionsAsync(string path, int permissions, CancellationToken cancellation) => AskAsync(_ =>
    {
        // SSH.NET chce osmičkové číslice zapsané jako desítkové číslo: 755.
        _client.ChangePermissions(path, short.Parse(Convert.ToString(permissions & 0x1FF, 8)));
        return Task.CompletedTask;
    }, cancellation);

    // Přenos

    public Task ReadAsync(string path, Stream output, Action<long> progress, CancellationToken cancellation) => LimitAsync((token, moved) =>
        Done(_client.DownloadFileAsync(path, output, new Progress<DownloadFileProgressReport>(report => moved((long)report.TotalBytesDownloaded)), token)), progress, cancellation);

    public Task WriteNewAsync(string path, Stream input, Action<long> progress, CancellationToken cancellation) => WriteAsync(path, input, isNew: true, progress, cancellation);
    public Task OverwriteAsync(string path, Stream input, Action<long> progress, CancellationToken cancellation) => WriteAsync(path, input, isNew: false, progress, cancellation);

    private Task WriteAsync(string path, Stream input, bool isNew, Action<long> progress, CancellationToken cancellation) => LimitAsync((token, moved) =>
        Done(_client.UploadFileAsync(input, path, canOverride: !isNew, new Progress<UploadFileProgressReport>(report => moved((long)report.TotalBytesUploaded)), token)), progress, cancellation);

    private sealed class Progress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    // Limity a chyby

    private Task AskAsync(Func<CancellationToken, Task> ask, CancellationToken cancellation) => AskAsync(token => Done(ask(token)), cancellation);
    private Task<T> AskAsync<T>(Func<CancellationToken, Task<T>> ask, CancellationToken cancellation) => LimitAsync((token, _) => ask(token), _ => { }, cancellation);

    private static async Task<bool> Done(Task task)
    {
        await task.ConfigureAwait(false);
        return true;
    }

    /// <summary>Spustí dotaz nebo přenos, který skončí, když se delší dobu nic nehne. SSH.NET při plné frontě blokuje a na
    /// zrušení nereaguje, proto běží stranou a nečeká se na ni.</summary>
    private async Task<T> LimitAsync<T>(Func<CancellationToken, Action<long>, Task<T>> work, Action<long> progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = limit.Token;
        limit.CancelAfter(_stall);
        var task = Task.Run(() => work(token, bytes =>
        {
            // Opozdilé potvrzení chodí z vlákna, které čte ze sítě; výjimka by ukončila celé spojení.
            try { limit.CancelAfter(_stall); } catch (ObjectDisposedException) { return; }
            Volatile.Write(ref _heard, 1);
            progress(bytes);
        }), CancellationToken.None);
        // Zdroj zrušení práce potřebuje, dokud opravdu neskončí.
        _ = task.ContinueWith(_ => limit.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            var result = await task.WaitAsync(token).ConfigureAwait(false);
            Volatile.Write(ref _heard, 1);
            return result;
        }
        catch (Exception error)
        {
            if (error is SftpException) Volatile.Write(ref _heard, 1);
            _ = QuietlyAsync(task);
            cancellation.ThrowIfCancellationRequested();
            throw Translate(error);
        }
    }

    /// <summary>Chyba opuštěné práce se nemá hlásit jako neošetřená.</summary>
    private static async Task QuietlyAsync(Task task) => await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private Exception Translate(Exception error)
    {
        switch (error)
        {
            // Místní soubor.
            case RemoteFileException or IOException or UnauthorizedAccessException: return error;
            case OperationCanceledException or SshOperationTimeoutException or TimeoutException: return new RemoteFileException(RemoteFileProblem.TimedOut, null, error);
            case SftpPermissionDeniedException: return new RemoteFileException(RemoteFileProblem.Denied, null, error);
            case SftpPathNotFoundException: return new RemoteFileException(RemoteFileProblem.NotFound, null, error);
            case NotSupportedException: return new RemoteFileException(RemoteFileProblem.Unsupported, null, error);
            case SftpException sftp:
                return sftp.StatusCode switch
                {
                    StatusCode.OperationUnsupported => new RemoteFileException(RemoteFileProblem.Unsupported, null, error),
                    StatusCode.NoConnection or StatusCode.ConnectionLost => Lost(error),
                    // Obecná chyba, ze které OpenSSH nic bližšího neřekne.
                    _ => new RemoteFileException(RemoteFileProblem.Failed, sftp.Message is "Failure" ? null : SshFailures.Clean(sftp.Message), error),
                };
            // Spojení, nebo jen kanál se soubory. Bez něj se nedá dělat nic, takže se otevře znovu.
            case SshException or SocketException or ObjectDisposedException: return Lost(error);
            default: return new RemoteFileException(RemoteFileProblem.Failed, null, error);
        }
    }

    private RemoteFileException Lost(Exception error)
    {
        End(SshFailures.Describe(error));
        return new(RemoteFileProblem.Lost, null, error);
    }
}
