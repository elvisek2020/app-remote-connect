using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Položka ve složce na serveru.</summary>
/// <param name="Folder">Cesta ke složce, ve které je.</param>
public sealed record RemoteItem(string Folder, RemoteEntry Entry)
{
    public string Path => RemotePath.Combine(Folder, Entry.Name);
    /// <inheritdoc cref="RemoteName.Shown"/>
    public string Title => RemoteName.Shown(Entry.Name);
    public RemoteKind Kind => Entry.Kind;
    public bool IsHidden => Entry.Name.StartsWith('.');
}

/// <param name="Items">Složky, pak ostatní, obojí podle názvu.</param>
/// <param name="Rejected">Kolik položek má jméno, které by vedlo jinam, takže se neukazují.</param>
/// <param name="IsCut">Položek bylo víc, než aplikace načte.</param>
public sealed record RemoteFolder(string Path, IReadOnlyList<RemoteItem> Items, int Rejected, bool IsCut);

/// <summary>
/// Otevřené soubory na serveru a práce s nimi, při které nezůstane nic napůl: přenáší se pod dočasným jménem vedle cíle a na
/// své místo se soubor dostane, až když je celý. Volá se z libovolného vlákna.
/// </summary>
public sealed class RemoteFiles : IAsyncDisposable
{
    /// <summary>Víc položek v jedné složce nikdo neprochází a zákeřný server by jich mohl poslat nekonečno.</summary>
    internal const int MostItems = 50_000;
    /// <summary>Hlubší strom je spíš smyčka, kterou si server vymýšlí.</summary>
    internal const int DeepestFolder = 100;
    /// <summary>Kolik jmen s číslem se zkusí, než to aplikace vzdá.</summary>
    private const int MostCopies = 1000;
    /// <summary>Úklid po zrušeném přenosu nesmí zdržet další práci ani zavření okna.</summary>
    private static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(5), ClosingLimit = TimeSpan.FromSeconds(1.5);

    private readonly IRemoteFileSystem _system;
    private readonly Action<string>? _markDownloaded;
    private readonly CancellationTokenSource _closing = new();
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _running = [];

    /// <param name="markDownloaded">Označí soubor jako stažený z internetu. Volá se, než dostane své jméno.</param>
    public RemoteFiles(IRemoteFileSystem system, Action<string>? markDownloaded = null) => (_system, _markDownloaded) = (system, markDownloaded);

    public string Home => _system.Home;
    internal string? UnlockedPassphrase => _system.UnlockedPassphrase;
    internal string? Notice => _system.Notice;
    /// <inheritdoc cref="IRemoteFileSystem.Completion"/>
    public Task<SessionEnd> Completion => _system.Completion;

    /// <summary>Přeruší běžící práci, chvíli počká na její úklid a zavře spojení.</summary>
    public async ValueTask DisposeAsync()
    {
        Task[] running;
        lock (_gate)
        {
            _closing.Cancel();
            running = [.. _running];
        }
        await Task.WhenAll(running).WaitAsync(ClosingLimit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _system.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Spustí práci mimo vlákno volajícího tak, aby na ni zavření počkalo.</summary>
    private async Task RunAsync(Func<CancellationToken, Task> work, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closing.Token);
        var token = linked.Token;
        Task task;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            _running.Add(task = Task.Run(() => work(token), CancellationToken.None));
        }
        try { await task.ConfigureAwait(false); }
        finally { lock (_gate) _running.Remove(task); }
    }

    // Procházení

    /// <exception cref="RemoteFileException"/>
    public async Task<RemoteFolder> ListAsync(string path, CancellationToken cancellation = default)
    {
        List<RemoteItem> items = [];
        int rejected = 0, seen = 0;
        await foreach (var entry in _system.ListAsync(path, cancellation).ConfigureAwait(false))
        {
            if (entry.Name is "." or "..") continue;
            if (++seen > MostItems) break;
            if (RemoteName.IsInside(entry.Name)) items.Add(new(path, entry)); else rejected++;
        }
        items.Sort((left, right) => (right.Kind == RemoteKind.Folder).CompareTo(left.Kind == RemoteKind.Folder) is var byKind and not 0 ? byKind
            : NaturalOrder.Compare(left.Title, right.Title) is var byTitle and not 0 ? byTitle : string.CompareOrdinal(left.Entry.Name, right.Entry.Name));
        return new(path, items, rejected, seen > MostItems);
    }

    /// <inheritdoc cref="IRemoteFileSystem.FindAsync"/>
    public Task<RemoteEntry?> FindAsync(string path, bool followsLinks = false, CancellationToken cancellation = default) => _system.FindAsync(path, followsLinks, cancellation);

    public Task<string> ResolveAsync(string path, CancellationToken cancellation = default) => _system.ResolveAsync(path, cancellation);

    public async Task<bool> IsEmptyAsync(RemoteItem folder, CancellationToken cancellation = default)
    {
        await foreach (var entry in _system.ListAsync(folder.Path, cancellation).ConfigureAwait(false)) if (entry.Name is not ("." or "..")) return false;
        return true;
    }

    // Úpravy

    /// <exception cref="RemoteFileException"/>
    public async Task CreateFolderAsync(string folder, string name, CancellationToken cancellation = default)
    {
        var path = await FreePathAsync(folder, name, cancellation).ConfigureAwait(false);
        await _system.CreateFolderAsync(path, cancellation).ConfigureAwait(false);
    }

    /// <summary>Přejmenuje ve stejné složce. Co už tu pod novým jménem je, nepřepíše.</summary>
    /// <exception cref="RemoteFileException"/>
    public async Task RenameAsync(RemoteItem item, string name, CancellationToken cancellation = default)
    {
        if (name == item.Entry.Name) return;
        string path;
        try { path = await FreePathAsync(item.Folder, name, cancellation).ConfigureAwait(false); }
        // Server, který nerozlišuje velikost písmen, na nové jméno odpoví tou samou položkou. Jestli je to ona, řekne až výpis.
        catch (RemoteFileException error) when (error.Problem == RemoteFileProblem.Exists && string.Equals(name, item.Entry.Name, StringComparison.OrdinalIgnoreCase))
        {
            var folder = await ListAsync(item.Folder, cancellation).ConfigureAwait(false);
            if (folder.IsCut || folder.Items.Any(other => other.Entry.Name == name)) throw;
            path = RemotePath.Combine(item.Folder, name);
        }
        await _system.RenameAsync(item.Path, path, replaces: false, cancellation).ConfigureAwait(false);
    }

    private async Task<string> FreePathAsync(string folder, string name, CancellationToken cancellation)
    {
        if (!RemoteName.IsValid(name)) throw new RemoteFileException(RemoteFileProblem.BadName);
        var path = RemotePath.Combine(folder, name);
        // Server by odmítl taky, ale neřekl by proč.
        return await _system.FindAsync(path, followsLinks: false, cancellation).ConfigureAwait(false) is null ? path : throw new RemoteFileException(RemoteFileProblem.Exists);
    }

    /// <summary>Smaže položku. Odkaz zmizí sám, na to, kam vede, se nesahá.</summary>
    /// <param name="withContents">Smaže i složku, ve které něco je. Jinak skončí chybou.</param>
    /// <exception cref="RemoteFileException"/>
    public Task DeleteAsync(RemoteItem item, bool withContents, CancellationToken cancellation = default) => RunAsync(async token =>
    {
        if (item.Kind != RemoteKind.Folder) await _system.RemoveFileAsync(item.Path, token).ConfigureAwait(false);
        else if (withContents) await DeleteFolderAsync(item.Path, 1, token).ConfigureAwait(false);
        else if (await IsEmptyAsync(item, token).ConfigureAwait(false)) await _system.RemoveFolderAsync(item.Path, token).ConfigureAwait(false);
        else throw new RemoteFileException(RemoteFileProblem.NotEmpty);
    }, cancellation);

    private async Task DeleteFolderAsync(string path, int depth, CancellationToken cancellation)
    {
        if (depth > DeepestFolder) throw new RemoteFileException(RemoteFileProblem.TooDeep);
        // Od výpisu nadřazené složky uplynul čas a složku mohl někdo vyměnit za odkaz jinam.
        if (await _system.FindAsync(path, followsLinks: false, cancellation).ConfigureAwait(false) is not { } current) return;
        if (current.Kind != RemoteKind.Folder)
        {
            await _system.RemoveFileAsync(path, cancellation).ConfigureAwait(false);
            return;
        }
        while (true)
        {
            var folder = await ListAsync(path, cancellation).ConfigureAwait(false);
            if (folder.Rejected > 0) throw new RemoteFileException(RemoteFileProblem.BadName);
            foreach (var item in folder.Items)
            {
                cancellation.ThrowIfCancellationRequested();
                if (item.Kind == RemoteKind.Folder) await DeleteFolderAsync(item.Path, depth + 1, cancellation).ConfigureAwait(false);
                else await _system.RemoveFileAsync(item.Path, cancellation).ConfigureAwait(false);
            }
            if (!folder.IsCut) break;
        }
        await _system.RemoveFolderAsync(path, cancellation).ConfigureAwait(false);
    }

    // Přenos

    /// <summary>První volné jméno s číslem ve složce na serveru.</summary>
    /// <exception cref="RemoteFileException"/>
    internal async Task<string> FreeNameAsync(string folder, string name, CancellationToken cancellation)
    {
        for (var number = 2; number < MostCopies; number++)
        {
            var copy = RemoteName.Numbered(name, number);
            if (await _system.FindAsync(RemotePath.Combine(folder, copy), followsLinks: false, cancellation).ConfigureAwait(false) is null) return copy;
        }
        throw new RemoteFileException(RemoteFileProblem.Exists);
    }

    /// <summary>První volná cesta s číslem v místní složce.</summary>
    /// <exception cref="RemoteFileException"/>
    internal static string FreeLocalPath(string path)
    {
        var (folder, name) = (Path.GetDirectoryName(path)!, Path.GetFileName(path));
        for (var number = 2; number < MostCopies; number++)
        {
            var copy = Path.Combine(folder, RemoteName.Numbered(name, number));
            if (!Path.Exists(copy)) return copy;
        }
        throw new RemoteFileException(RemoteFileProblem.Exists);
    }

    /// <summary>Stáhne soubor.</summary>
    /// <param name="local">Celá cesta, kde má být.</param>
    /// <param name="replaces">Smí přepsat soubor, který tam už je.</param>
    /// <exception cref="RemoteFileException"/>
    /// <exception cref="IOException">Místní soubor nejde zapsat, nebo tam mezitím nějaký přibyl.</exception>
    /// <exception cref="UnauthorizedAccessException"/>
    public Task DownloadAsync(string path, string local, bool replaces, Action<long> progress, CancellationToken cancellation) => RunAsync(async token =>
    {
        var temporary = Path.Combine(Path.GetDirectoryName(local)!, RemoteName.Temporary());
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                await _system.ReadAsync(path, output, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _markDownloaded?.Invoke(temporary);
            File.Move(temporary, local, replaces);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Důležitější je první chyba. */ }
            throw;
        }
    }, cancellation);

    /// <summary>Nahraje soubor.</summary>
    /// <param name="replaces">Smí přepsat soubor, který tam už je. Práva mu nechá; když je to odkaz, přepíše soubor, na který vede.</param>
    /// <exception cref="RemoteFileException"/>
    /// <exception cref="IOException">Místní soubor nejde přečíst.</exception>
    /// <exception cref="UnauthorizedAccessException"/>
    public Task UploadAsync(string local, string folder, string name, bool replaces, Action<long> progress, CancellationToken cancellation) => RunAsync(async token =>
    {
        if (!RemoteName.IsInside(name)) throw new RemoteFileException(RemoteFileProblem.BadName);
        await using var input = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        var target = RemotePath.Combine(folder, name);
        var old = await _system.FindAsync(target, followsLinks: false, token).ConfigureAwait(false);
        if (old is not null && !replaces) throw new RemoteFileException(RemoteFileProblem.Exists);
        if (old is { Kind: RemoteKind.Link })
        {
            target = await _system.ResolveAsync(target, token).ConfigureAwait(false);
            old = await _system.FindAsync(target, followsLinks: false, token).ConfigureAwait(false);
        }
        if (old is { Kind: not RemoteKind.File }) throw new RemoteFileException(RemoteFileProblem.Exists);

        var beside = RemotePath.Parent(target) ?? RemotePath.Root;
        var temporary = RemotePath.Combine(beside, RemoteName.Temporary());
        try
        {
            if (old is null or { Permissions: 0 }) await _system.WriteNewAsync(temporary, input, progress, token).ConfigureAwait(false);
            else
            {
                // Než se začne zapisovat, musí soubor být nejmíň tak chráněný jako ten původní.
                await _system.WriteNewAsync(temporary, Stream.Null, _ => { }, token).ConfigureAwait(false);
                await ProtectAsync(temporary, old.Permissions, token).ConfigureAwait(false);
                await _system.OverwriteAsync(temporary, input, progress, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            // Odtud už zrušit nejde: po napůl provedené výměně by nebylo jasné, který soubor na serveru je.
            if (old is null) await _system.RenameAsync(temporary, target, replaces: false, CancellationToken.None).ConfigureAwait(false);
            else await ReplaceAsync(temporary, target, old, beside).ConfigureAwait(false);
        }
        catch
        {
            await CleanAsync(temporary).ConfigureAwait(false);
            throw;
        }
    }, cancellation);

    /// <summary>Nový soubor nechá přístupný jen majiteli. Některé servery práva změnit neumí a jiné to neřeknou, proto rozhoduje výsledek.</summary>
    /// <param name="permissions">Práva souboru, který se přepisuje.</param>
    private async Task ProtectAsync(string path, int permissions, CancellationToken cancellation)
    {
        const int ownerOnly = 0b110_000_000;
        try { await _system.SetPermissionsAsync(path, ownerOnly, cancellation).ConfigureAwait(false); }
        catch (RemoteFileException error) when (error.Problem != RemoteFileProblem.Lost) { }
        if (await _system.FindAsync(path, followsLinks: false, cancellation).ConfigureAwait(false) is { } created && (created.Permissions & ~(permissions | ownerOnly)) != 0)
            throw new RemoteFileException(RemoteFileProblem.Exposed);
    }

    private async Task ReplaceAsync(string temporary, string target, RemoteEntry old, string beside)
    {
        // Skript má zůstat spustitelný. Server, který práva nemá, to odmítne a o nic nejde.
        try { if (old.Permissions != 0) await _system.SetPermissionsAsync(temporary, old.Permissions, CancellationToken.None).ConfigureAwait(false); }
        catch (RemoteFileException error) when (error.Problem != RemoteFileProblem.Lost) { }
        try
        {
            await _system.RenameAsync(temporary, target, replaces: true, CancellationToken.None).ConfigureAwait(false);
            return;
        }
        catch (RemoteFileException error) when (error.Problem == RemoteFileProblem.Unsupported) { }
        // Výměna nadvakrát: dokud není nový soubor na místě, starý se nesmaže.
        var backup = new RemoteBackup(RemotePath.Combine(beside, RemoteName.Temporary()), target);
        try
        {
            await _system.RenameAsync(target, backup.Path, replaces: false, CancellationToken.None).ConfigureAwait(false);
            await _system.RenameAsync(temporary, target, replaces: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (RemoteFileException error)
        {
            // Při ztrátě spojení se ani nepozná, který z kroků ještě proběhl.
            var isRestored = false;
            try { isRestored = await RestoreAsync(backup, CancellationToken.None).ConfigureAwait(false); }
            catch (RemoteFileException) { /* Důležitější je první chyba. */ }
            if (isRestored) throw;
            throw new RemoteFileException(error.Problem, null, error) { Backup = backup };
        }
        await RemoveAsync(backup).ConfigureAwait(false);
    }

    /// <summary>Vrátí původní soubor na místo, pokud tam po přerušené výměně není.</summary>
    /// <returns>False, když na jeho místě už je jiný a původní zůstává odložený.</returns>
    /// <exception cref="RemoteFileException"/>
    internal async Task<bool> RestoreAsync(RemoteBackup backup, CancellationToken cancellation)
    {
        if (await _system.FindAsync(backup.Path, followsLinks: false, cancellation).ConfigureAwait(false) is null) return true;
        if (await _system.FindAsync(backup.Target, followsLinks: false, cancellation).ConfigureAwait(false) is not null) return false;
        await _system.RenameAsync(backup.Path, backup.Target, replaces: false, cancellation).ConfigureAwait(false);
        return true;
    }

    /// <summary>Smaže odložený původní soubor, když už je na místě nový.</summary>
    internal Task RemoveAsync(RemoteBackup backup) => CleanAsync(backup.Path);

    /// <summary>Smaže dočasný soubor na serveru, pokud to jde.</summary>
    private async Task CleanAsync(string temporary)
    {
        using var limit = new CancellationTokenSource(CleanupLimit);
        try { await _system.RemoveFileAsync(temporary, limit.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is RemoteFileException or OperationCanceledException) { }
    }
}
