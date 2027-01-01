namespace RemoteApps.Kit;

public enum TransferState
{
    Waiting,
    /// <summary>Čeká na odpověď, co s cílem, který už existuje.</summary>
    Asking,
    Running, Done, Skipped, Cancelled, Failed,
}

public enum ConflictAnswer { Replace, KeepBoth, Skip }

/// <summary>V cíli už něco se stejným názvem je.</summary>
/// <param name="CanReplace">Je to taky soubor, takže jde přepsat.</param>
public sealed record TransferConflict(FileTransfer Transfer, bool CanReplace);

/// <summary>Jeden přenášený soubor.</summary>
public sealed class FileTransfer
{
    private long _transferred;

    internal FileTransfer(bool isUpload, string source, string name, string folder, long size) =>
        (IsUpload, Source, Name, Folder, Size) = (isUpload, source, name, folder, size);

    public bool IsUpload { get; }
    /// <summary>Celá cesta, odkud se bere.</summary>
    internal string Source { get; }
    /// <summary>Jméno, jak ho dal zdroj.</summary>
    internal string Name { get; }
    /// <summary>Složka, kam patří.</summary>
    public string Folder { get; }
    /// <summary>Pod jakým názvem se ukládá; může se lišit od původního.</summary>
    public string Title { get; internal set; } = "";
    public long Size { get; internal set; }
    public long Transferred => Interlocked.Read(ref _transferred);
    public TransferState State { get; internal set; }
    /// <summary>Proč se nepovedl.</summary>
    public string? Problem { get; internal set; }

    public bool IsFinished => State is TransferState.Done or TransferState.Skipped or TransferState.Cancelled or TransferState.Failed;
    /// <summary>Jde pustit znovu.</summary>
    public bool CanRetry => State is TransferState.Skipped or TransferState.Cancelled or TransferState.Failed;

    /// <summary>Původní soubor, který po přerušené výměně čeká na serveru pod jiným jménem.</summary>
    public RemoteBackup? Backup { get; internal set; }

    internal CancellationTokenSource? Cancellation { get; set; }
    /// <summary>Kolikrát se při něm přerušilo spojení.</summary>
    internal int Losses { get; set; }
    internal void Report(long bytes) => Interlocked.Exchange(ref _transferred, bytes);
}

/// <summary>
/// Fronta přenosů jednoho okna. Přenáší se po jednom; co čeká, přežije i přerušené spojení. Patří vláknu rozhraní: volá se
/// z něj a události na něm chodí.
/// </summary>
public sealed class TransferQueue
{
    /// <summary>Kolikrát se přenos po přerušeném spojení začne znovu sám.</summary>
    internal const int MostLosses = 3;

    private readonly List<FileTransfer> _items = [];
    private RemoteFiles? _files;
    private FileTransfer? _current;
    private TaskCompletionSource<ConflictAnswer>? _answer;
    /// <summary>Odpověď „pro všechny další“. Platí, dokud se fronta nevyprázdní.</summary>
    private ConflictAnswer? _standing;

    internal TransferQueue() { }

    public IReadOnlyList<FileTransfer> Items => _items;
    /// <summary>Otázka, která čeká na odpověď. Ostatní přenosy zatím stojí.</summary>
    public TransferConflict? Conflict { get; private set; }
    public bool IsActive => _items.Exists(item => !item.IsFinished);

    /// <summary>Změnil se seznam, stav některého přenosu nebo <see cref="Conflict"/>. Průběh se neohlašuje.</summary>
    public event Action? Changed;
    /// <summary>Soubor je na místě.</summary>
    internal event Action<FileTransfer>? Finished;

    public void Download(IEnumerable<RemoteItem> items, string folder) =>
        Add(items.Select(item => new FileTransfer(false, item.Path, item.Entry.Name, folder, item.Kind == RemoteKind.File ? item.Entry.Size : 0) { Title = item.Title }));

    public void Upload(IEnumerable<string> paths, string folder) => Add(paths.Select(path =>
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return new FileTransfer(true, path, name, folder, 0) { Title = RemoteName.Shown(name) };
    }));

    private void Add(IEnumerable<FileTransfer> items)
    {
        _items.AddRange(items);
        Changed?.Invoke();
        StartNext();
    }

    /// <summary>Odpoví na <see cref="Conflict"/>. Odpověď na otázku, která už neplatí, se zahodí.</summary>
    /// <param name="forAll">Stejně se zachovat i u dalších souborů ve frontě.</param>
    public void Answer(TransferConflict conflict, ConflictAnswer answer, bool forAll)
    {
        if (Conflict != conflict || answer == ConflictAnswer.Replace && !conflict.CanReplace) return;
        if (forAll) _standing = answer;
        // Hned, ne až se přenos rozběhne: druhý klik už neplatí a na další otázku se nedá odpovědět omylem.
        Conflict = null;
        _answer!.TrySetResult(answer);
    }

    public void Cancel(FileTransfer item)
    {
        if (item == _current) item.Cancellation!.Cancel();
        else if (!item.IsFinished) Set(item, TransferState.Cancelled);
    }

    public void CancelAll()
    {
        foreach (var item in _items.Where(item => !item.IsFinished).ToList()) Cancel(item);
    }

    public void Retry(FileTransfer item)
    {
        if (!item.CanRetry || !_items.Contains(item)) return;
        // Na konec, aby nepředběhl, co už čeká.
        _items.Remove(item);
        _items.Add(item);
        item.Losses = 0;
        item.Report(0);
        Set(item, TransferState.Waiting);
        StartNext();
    }

    /// <summary>Uklidí ze seznamu, co skončilo.</summary>
    public void RemoveFinished()
    {
        _items.RemoveAll(item => item.IsFinished);
        Changed?.Invoke();
    }

    /// <summary>Spojení je otevřené, fronta se rozjede.</summary>
    internal void Attach(RemoteFiles files)
    {
        _files = files;
        StartNext();
    }

    /// <summary>Spojení skončilo. Běžící přenos skončí sám a vrátí se do fronty.</summary>
    internal void Detach() => _files = null;

    private void Set(FileTransfer item, TransferState state, string? problem = null)
    {
        // Dokud přenos pokračuje, aplikace si s odloženým souborem poradí sama.
        if (state is TransferState.Failed or TransferState.Cancelled && item.Backup is { } backup) problem = problem is null ? backup.Text() : $"{problem} {backup.Text()}";
        (item.State, item.Problem) = (state, problem);
        Changed?.Invoke();
    }

    private void StartNext()
    {
        if (_current is not null || _files is not { } files) return;
        if (_items.Find(item => item.State == TransferState.Waiting) is not { } next)
        {
            _standing = null;
            return;
        }
        _current = next;
        _ = RunAsync(next, files);
    }

    private async Task RunAsync(FileTransfer item, RemoteFiles files)
    {
        using var cancellation = item.Cancellation = new();
        var (state, problem) = (TransferState.Done, (string?)null);
        Set(item, TransferState.Running);
        try
        {
            if (!await TransferAsync(item, files, cancellation.Token)) state = TransferState.Skipped;
        }
        catch (OperationCanceledException)
        {
            // Zrušil ho uživatel, nebo se zavírá spojení a přenos počká na další.
            state = cancellation.IsCancellationRequested ? TransferState.Cancelled : TransferState.Waiting;
        }
        catch (RemoteFileException error) when (error.Problem == RemoteFileProblem.Lost && ++item.Losses < MostLosses) { state = TransferState.Waiting; }
        catch (Exception error) when (error is RemoteFileException or IOException or UnauthorizedAccessException) { (state, problem) = (TransferState.Failed, Texts.LocalProblem(error)); }
        // Neznámá výjimka by v textu mohla nést cokoli, proto jen její druh. Ostatní přenosy kvůli ní nesmí uváznout.
        catch (Exception error) { (state, problem) = (TransferState.Failed, $"{RemoteFileProblem.Failed.Text()} ({error.GetType().Name})"); }
        item.Cancellation = null;
        if (state == TransferState.Waiting) item.Report(0);
        // Ztráta spojení se sem může donést dřív než oznámení od něj. Na mrtvém by se pokusy vyplýtvaly hned.
        if (state == TransferState.Waiting && _files == files) _files = null;
        _current = null;
        Set(item, state, problem);
        if (state == TransferState.Done) Finished?.Invoke(item);
        StartNext();
    }

    /// <summary>Práce s místním diskem mimo vlákno rozhraní: síťová složka, která neodpovídá, by zastavila všechna okna.</summary>
    private static Task<T> OnDiskAsync<T>(Func<T> work, CancellationToken cancellation) => Task.Run(work, cancellation).WaitAsync(cancellation);

    /// <returns>False, když se má soubor přeskočit.</returns>
    private async Task<bool> TransferAsync(FileTransfer item, RemoteFiles files, CancellationToken cancellation)
    {
        if (item.IsUpload)
        {
            item.Size = await OnDiskAsync(() => Directory.Exists(item.Source) ? throw new RemoteFileException(RemoteFileProblem.NotAFile) : new FileInfo(item.Source).Length, cancellation);
            // Přerušená výměna: přepsání už uživatel potvrdil, a než se zopakuje, patří původní soubor i s právy zpátky.
            var (name, replaces) = (item.Name, item.Backup is not null);
            if (item.Backup is { } backup && await files.RestoreAsync(backup, cancellation)) item.Backup = null;
            if (!replaces && await files.FindAsync(RemotePath.Combine(item.Folder, name), followsLinks: true, cancellation) is { } existing)
            {
                switch (await AskAsync(item, existing.Kind == RemoteKind.File, cancellation))
                {
                    case ConflictAnswer.Skip: return false;
                    case ConflictAnswer.Replace: replaces = true; break;
                    default: name = await files.FreeNameAsync(item.Folder, name, cancellation); break;
                }
            }
            item.Title = RemoteName.Shown(name);
            try { await files.UploadAsync(item.Source, item.Folder, name, replaces, item.Report, cancellation); }
            catch (RemoteFileException error) when (error.Backup is not null)
            {
                item.Backup = error.Backup;
                throw;
            }
            if (item.Backup is { } old) await files.RemoveAsync(old);
            item.Backup = null;
            return true;
        }

        if (await files.FindAsync(item.Source, followsLinks: true, cancellation) is not { } source) throw new RemoteFileException(RemoteFileProblem.NotFound);
        if (source.Kind != RemoteKind.File) throw new RemoteFileException(RemoteFileProblem.NotAFile);
        item.Size = source.Size;
        var (path, overwrites) = (RemoteName.LocalPath(item.Folder, item.Name), false);
        var (exists, isFolder) = await OnDiskAsync(() => (Path.Exists(path), Directory.Exists(path)), cancellation);
        if (exists)
        {
            switch (await AskAsync(item, !isFolder, cancellation))
            {
                case ConflictAnswer.Skip: return false;
                case ConflictAnswer.Replace: overwrites = true; break;
                default: path = await OnDiskAsync(() => RemoteFiles.FreeLocalPath(path), cancellation); break;
            }
        }
        item.Title = Path.GetFileName(path);
        await files.DownloadAsync(item.Source, path, overwrites, item.Report, cancellation);
        return true;
    }

    private async Task<ConflictAnswer> AskAsync(FileTransfer item, bool canReplace, CancellationToken cancellation)
    {
        if (_standing is { } standing && (canReplace || standing != ConflictAnswer.Replace)) return standing;
        _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Conflict = new(item, canReplace);
        Set(item, TransferState.Asking);
        try { return await _answer.Task.WaitAsync(cancellation); }
        finally
        {
            Conflict = null;
            Set(item, TransferState.Running);
        }
    }
}
