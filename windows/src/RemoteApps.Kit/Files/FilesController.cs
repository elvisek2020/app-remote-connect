using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Co okno se soubory potřebuje zvenčí.</summary>
/// <param name="Ui">Vlákno rozhraní. Chodí na něm všechny události a volají se z něj všechny metody.</param>
public sealed record FileServices(FileConnector Connector, ISecretStore Secrets, SynchronizationContext Ui)
{
    /// <inheritdoc cref="TerminalServices.Keys"/>
    public ISshKeyStore? Keys { get; init; }
    /// <inheritdoc cref="SessionServices.Logins"/>
    public LoginStore? Logins { get; init; }
    /// <inheritdoc cref="LoginBroker.IsTemporary"/>
    public bool IsTemporary { get; init; }
    /// <summary>Terminál ke stejnému serveru, jehož přihlášení stačí zopakovat.</summary>
    public LoginBroker? SignedIn { get; init; }
    /// <summary>Dosavadní připojení téhož okna, už zavřené. Nedokončené přenosy se z něj převezmou, pokud vedlo ke stejnému účtu na
    /// stejném serveru, jinak se zruší.</summary>
    public FilesController? Previous { get; init; }
    /// <summary>Označí soubor jako stažený z internetu.</summary>
    public Action<string>? MarkDownloaded { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>Prodlevy před pokusy o obnovení spojení; jejich počet je počet pokusů.</summary>
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } = SessionServices.StandardDelays;
}

/// <summary>Jedno okno se soubory na serveru SSH. Má vlastní spojení, aby velký přenos nezdržoval psaní v terminálu.</summary>
public sealed class FilesController : RemoteConnection<RemoteFiles>
{
    private readonly FileServices _services;
    private readonly Stack<string> _visited = [];
    private RemoteFiles? _files;
    private long _connectedAt;
    /// <summary>Právě běžící výpis. Výsledky starších se zahodí.</summary>
    private CancellationTokenSource? _listing;

    /// <exception cref="ArgumentException">Soubory jsou jen u SSH.</exception>
    public FilesController(ConnectionProfile profile, FileServices services)
        : base(profile, new(profile, services.Secrets, services.Ui, services.Keys, services.Logins, services.IsTemporary), services.Ui, services.Time, services.ReconnectDelays)
    {
        if (profile.Kind != ProfileKind.Ssh) throw new ArgumentException("Soubory umí jen SSH.", nameof(profile));
        _services = services;
        if (services.SignedIn is { } signedIn) Login.TakeOver(signedIn);
        if (services.Previous is { } previous)
        {
            previous.Queue.Finished -= previous.OnFinished;
            if (previous.Profile.LeadsLike(profile) && previous.Resolved.Username == (services.Logins?.Resolve(profile) ?? profile).Username) Queue = previous.Queue;
            else previous.Queue.CancelAll();
        }
        Queue.Finished += OnFinished;
    }

    public TransferQueue Queue { get; } = new();

    /// <summary>Složka, která je vidět; null, než se načte první.</summary>
    public RemoteFolder? Folder { get; private set; }
    public bool IsListing => _listing is not null;
    /// <summary>Proč se poslední výpis nepovedl. <see cref="Folder"/> zůstává předchozí.</summary>
    public string? Problem { get; private set; }
    /// <summary>Změnila se složka nebo stav výpisu.</summary>
    public event Action? FolderChanged;

    // Procházení

    public bool CanGoBack => _visited.Count > 0;
    public bool CanGoUp => Folder is not null && RemotePath.Parent(Folder.Path) is not null;

    public void Open(string path) => _ = ListAsync(_ => Task.FromResult(path), remembers: true);
    public void Refresh() => Open(Folder?.Path ?? _files?.Home ?? RemotePath.Root);

    public void Back()
    {
        if (_visited.TryPeek(out var path)) _ = ListAsync(_ => Task.FromResult(path), remembers: false);
    }

    public void Up()
    {
        if (Folder is not null && RemotePath.Parent(Folder.Path) is { } parent) Open(parent);
    }

    /// <summary>Cesta, kterou napsal uživatel; smí být i s tečkami, od téhle složky nebo od domovské (~).</summary>
    public void GoTo(string text)
    {
        if (_files is not { } files) return;
        var path = RemotePath.Typed(text, Folder?.Path ?? files.Home, files.Home);
        _ = ListAsync(token => files.ResolveAsync(path, token), remembers: true);
    }

    private async Task ListAsync(Func<CancellationToken, Task<string>> find, bool remembers)
    {
        if (_files is not { } files) return;
        _listing?.Cancel();
        using var listing = new CancellationTokenSource();
        _listing = listing;
        Problem = null;
        FolderChanged?.Invoke();
        RemoteFolder? folder = null;
        string? problem = null;
        try { folder = await files.ListAsync(await find(listing.Token), listing.Token); }
        catch (OperationCanceledException) { }
        catch (RemoteFileException error) { problem = error.Message; }
        if (_listing != listing) return;
        _listing = null;
        Problem = problem;
        if (folder is not null)
        {
            if (!remembers) _visited.TryPop(out _);
            else if (Folder is { } old && old.Path != folder.Path) _visited.Push(old.Path);
            Folder = folder;
        }
        FolderChanged?.Invoke();
    }

    // Úpravy. Chyby hlásí jako RemoteFileException; výpis se obnoví, i když se povedla jen část.

    /// <summary>Kam odkaz nebo jiná položka vede; null, když nikam.</summary>
    public Task<RemoteEntry?> FollowAsync(RemoteItem item) => Files.FindAsync(item.Path, followsLinks: true);
    public Task<bool> IsEmptyAsync(RemoteItem folder) => Files.IsEmptyAsync(folder);

    public Task CreateFolderAsync(string name) => ChangeAsync(files => files.CreateFolderAsync(Folder!.Path, name));
    public Task RenameAsync(RemoteItem item, string name) => ChangeAsync(files => files.RenameAsync(item, name));

    /// <param name="withContents">I složky, ve kterých něco je.</param>
    public Task DeleteAsync(IReadOnlyList<RemoteItem> items, bool withContents) => ChangeAsync(async files =>
    {
        foreach (var item in items) await files.DeleteAsync(item, withContents);
    });

    private RemoteFiles Files => _files ?? throw new RemoteFileException(RemoteFileProblem.Lost);

    private async Task ChangeAsync(Func<RemoteFiles, Task> change)
    {
        try { await change(Files); }
        // Práci přerušilo zavření spojení.
        catch (OperationCanceledException error) { throw new RemoteFileException(RemoteFileProblem.Lost, null, error); }
        finally { Refresh(); }
    }

    /// <summary>Nahraný soubor má být vidět. Při větší dávce stačí obnovit výpis až po posledním.</summary>
    private void OnFinished(FileTransfer transfer)
    {
        if (transfer.IsUpload && transfer.Folder == Folder?.Path && !Queue.Items.Any(item => item is { IsUpload: true, State: TransferState.Waiting } && item.Folder == transfer.Folder)) Refresh();
    }

    // Připojení

    private protected override bool HasSession => _files is not null;

    private protected override Func<IProgress<ConnectionPhase>, CancellationToken, Task<RemoteFiles>> PrepareToOpen(ISessionPrompts prompts)
    {
        var request = new ConnectRequest(Resolved, prompts);
        return async (progress, cancellation) => new(await _services.Connector(request, progress, cancellation).ConfigureAwait(false), _services.MarkDownloaded);
    }

    private protected override void Adopt(RemoteFiles files)
    {
        _files = files;
        _connectedAt = Time.GetTimestamp();
        var notice = Login.Commit(files.UnlockedPassphrase) ?? files.Notice;
        SetState(new SessionState.Connected());
        // Obsluha události mohla okno zavřít.
        if (_files != files) return;
        if (!string.IsNullOrEmpty(notice)) Tell(new(NoticeKind.Message, notice));
        _ = WatchAsync(files);
        Refresh();
        Queue.Attach(files);
    }

    private async Task WatchAsync(RemoteFiles files)
    {
        var end = await files.Completion.ConfigureAwait(false);
        Ui.Post(_ => FilesEnded(files, end), null);
    }

    private void FilesEnded(RemoteFiles files, SessionEnd end)
    {
        if (_files != files) return;
        DetachSession();
        _ = DisposeQuietlyAsync(files);
        // Server, který spojení vždycky hned zavře, se nesmí zkoušet donekonečna.
        if (Time.GetElapsedTime(_connectedAt) > TerminalController.StableAfter) ForgetReconnects();
        if (end.Kind == EndKind.ConnectionLost && CanReconnect) Reconnect(); else SetState(new SessionState.Ended(end));
    }

    private protected override RemoteFiles? DetachSession()
    {
        if (_files is not { } files) return null;
        _files = null;
        _listing?.Cancel();
        _listing = null;
        Queue.Detach();
        FolderChanged?.Invoke();
        return files;
    }
}
