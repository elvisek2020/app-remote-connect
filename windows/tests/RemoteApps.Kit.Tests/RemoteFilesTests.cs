namespace RemoteApps.Kit.Tests;

public sealed class RemoteFilesTests : IDisposable
{
    private const string Home = FakeServer.Home;
    private readonly DirectoryInfo _local = Directory.CreateTempSubdirectory("ra-soubory-");
    private readonly FakeServer _server = new();
    private readonly FakeFiles _system;
    private readonly RemoteFiles _files;
    private readonly List<string> _marked = [];

    public RemoteFilesTests()
    {
        _system = new(_server);
        _files = new(_system, path =>
        {
            // Značka musí být na souboru dřív, než má své jméno.
            Assert.EndsWith(".tmp", path);
            _marked.Add(File.ReadAllText(path));
        });
    }

    public void Dispose() => _local.Delete(recursive: true);

    private string Local(string name, string? content = null)
    {
        var path = Path.Combine(_local.FullName, name);
        if (content is not null) File.WriteAllText(path, content);
        return path;
    }

    private async Task<RemoteItem> ItemAsync(string path) => (await _files.ListAsync(RemotePath.Parent(path)!)).Items.Single(item => item.Path == path);
    private static async Task<RemoteFileProblem> ProblemAsync(Func<Task> work) => (await Assert.ThrowsAsync<RemoteFileException>(work)).Problem;
    private IEnumerable<string> Leftovers => [.. _server.Nodes.Keys.Where(path => path.EndsWith(".tmp", StringComparison.Ordinal)), .. Directory.GetFiles(_local.FullName, "*.tmp")];

    // Výpis

    [Fact]
    public async Task FoldersComeFirstInNaturalOrder()
    {
        _server.File($"{Home}/soubor 10").File($"{Home}/soubor 2").Folder($"{Home}/Žluté").Folder($"{Home}/auta").Link($"{Home}/odkaz", "/").File($"{Home}/.skrytý");
        var folder = await _files.ListAsync(Home);
        Assert.Equal(["auta", "Žluté", ".skrytý", "odkaz", "soubor 2", "soubor 10"], folder.Items.Select(item => item.Title));
        Assert.Equal((Home, 0, false), (folder.Path, folder.Rejected, folder.IsCut));
        Assert.Equal([".skrytý"], folder.Items.Where(item => item.IsHidden).Select(item => item.Title));
        Assert.Equal(5, folder.Items[^1].Entry.Size);
    }

    /// <summary>Jméno s lomítkem by v seznamu vypadalo jako obyčejný soubor a vedlo jinam.</summary>
    [Fact]
    public async Task NamesLeadingElsewhereAreNotShown()
    {
        _server.Invented[Home] = [.. new[] { "../../etc/passwd", "/etc/shadow", @"..\evil", "", "a\0b", "dobrý" }.Select(name => new RemoteEntry(name, RemoteKind.File, 1, null, 0))];
        var folder = await _files.ListAsync(Home);
        Assert.Equal(["dobrý"], folder.Items.Select(item => item.Entry.Name));
        Assert.Equal(5, folder.Rejected);
    }

    [Fact]
    public async Task AnEndlessFolderIsCut()
    {
        _server.Invented[Home] = [.. Enumerable.Range(0, RemoteFiles.MostItems + 10).Select(number => new RemoteEntry($"{number}", RemoteKind.File, 1, null, 0))];
        var folder = await _files.ListAsync(Home);
        Assert.Equal((RemoteFiles.MostItems, true), (folder.Items.Count, folder.IsCut));
    }

    // Úpravy

    [Fact]
    public async Task CreatesAndRenamesWithoutOverwriting()
    {
        _server.File($"{Home}/a", "první").File($"{Home}/b", "druhý");
        await _files.CreateFolderAsync(Home, "nová");
        Assert.Equal(RemoteKind.Folder, _server.Nodes[$"{Home}/nová"].Kind);
        Assert.Equal(RemoteFileProblem.Exists, await ProblemAsync(() => _files.CreateFolderAsync(Home, "a")));
        Assert.Equal(RemoteFileProblem.BadName, await ProblemAsync(() => _files.CreateFolderAsync(Home, "../pryč")));
        var item = await ItemAsync($"{Home}/a");
        Assert.Equal(RemoteFileProblem.Exists, await ProblemAsync(() => _files.RenameAsync(item, "b")));
        Assert.Equal(RemoteFileProblem.BadName, await ProblemAsync(() => _files.RenameAsync(item, "/b")));
        await _files.RenameAsync(item, "A");
        Assert.Equal(("první", "druhý", null), (_server.Text($"{Home}/A"), _server.Text($"{Home}/b"), _server.Text($"{Home}/a")));
    }

    /// <summary>Jiný soubor, který se liší jen velikostí písmen, by některé servery při přejmenování přepsaly.</summary>
    [Fact]
    public async Task ChangingOnlyTheCaseDoesNotOverwriteAnotherFile()
    {
        _server.File($"{Home}/readme.txt", "první").File($"{Home}/README.txt", "druhý");
        _server.RenameOverwrites = true;
        Assert.Equal(RemoteFileProblem.Exists, await ProblemAsync(async () => await _files.RenameAsync(await ItemAsync($"{Home}/readme.txt"), "README.txt")));
        Assert.Equal(("první", "druhý"), (_server.Text($"{Home}/readme.txt"), _server.Text($"{Home}/README.txt")));
    }

    /// <summary>Server, který velikost písmen nerozlišuje, pod novým jménem ukáže tentýž soubor. To přejmenování nebrání.</summary>
    [Fact]
    public async Task TheCaseCanBeChangedWhereItDoesNotMatter()
    {
        _server.File($"{Home}/readme.txt", "první");
        var item = await ItemAsync($"{Home}/readme.txt");
        _server.Aliases[$"{Home}/README.txt"] = $"{Home}/readme.txt";
        _server.Before = (what, _) =>
        {
            if (what.StartsWith("mv", StringComparison.Ordinal)) _server.Aliases.Clear();
            return Task.CompletedTask;
        };
        await _files.RenameAsync(item, "README.txt");
        Assert.Equal([$"{Home}/README.txt"], _server.Under(Home));
    }

    [Fact]
    public async Task AFolderWithContentsNeedsConsent()
    {
        _server.Folder($"{Home}/plná").File($"{Home}/plná/a").Folder($"{Home}/prázdná");
        var (full, empty) = (await ItemAsync($"{Home}/plná"), await ItemAsync($"{Home}/prázdná"));
        Assert.Equal((false, true), (await _files.IsEmptyAsync(full), await _files.IsEmptyAsync(empty)));
        Assert.Equal(RemoteFileProblem.NotEmpty, await ProblemAsync(() => _files.DeleteAsync(full, withContents: false)));
        await _files.DeleteAsync(empty, withContents: false);
        Assert.Equal([$"{Home}/plná"], _server.Under(Home));
    }

    /// <summary>Mazání složky nesmí projít odkazem ven.</summary>
    [Fact]
    public async Task DeletingAFolderDoesNotFollowLinks()
    {
        _server.Folder("/cenné").File("/cenné/fotky").Folder($"{Home}/x").Folder($"{Home}/x/y").File($"{Home}/x/y/z").Link($"{Home}/x/ven", "/cenné").Link($"{Home}/x/y/soubor", "/cenné/fotky");
        await _files.DeleteAsync(await ItemAsync($"{Home}/x"), withContents: true);
        Assert.Empty(_server.Under(Home));
        Assert.Equal("obsah", _server.Text("/cenné/fotky"));
    }

    /// <summary>Složku mezi výpisem a smazáním někdo vyměnil za odkaz.</summary>
    [Fact]
    public async Task ASwappedFolderIsOnlyUnlinked()
    {
        _server.Folder("/cenné").File("/cenné/fotky").Folder($"{Home}/x").Folder($"{Home}/x/y");
        var item = await ItemAsync($"{Home}/x");
        _server.Before = (what, _) =>
        {
            if (what == $"find {Home}/x/y") _server.Link($"{Home}/x/y", "/cenné");
            return Task.CompletedTask;
        };
        await _files.DeleteAsync(item, withContents: true);
        Assert.Empty(_server.Under(Home));
        Assert.Equal("obsah", _server.Text("/cenné/fotky"));
    }

    [Fact]
    public async Task AnEndlessTreeIsNotDeletedForever()
    {
        _server.Folder($"{Home}/x");
        var path = $"{Home}/x";
        for (var depth = 0; depth < RemoteFiles.DeepestFolder + 5; depth++) _server.Folder(path += "/x");
        Assert.Equal(RemoteFileProblem.TooDeep, await ProblemAsync(async () => await _files.DeleteAsync(await ItemAsync($"{Home}/x"), withContents: true)));
    }

    // Stažení

    [Fact]
    public async Task ADownloadAppearsOnlyWhenItIsWhole()
    {
        _server.File($"{Home}/a", "celý obsah");
        List<long> progress = [];
        _server.Before = (what, _) =>
        {
            if (what.StartsWith("read", StringComparison.Ordinal)) Assert.Equal([".tmp"], Directory.GetFiles(_local.FullName).Select(Path.GetExtension));
            return Task.CompletedTask;
        };
        await _files.DownloadAsync($"{Home}/a", Local("a"), replaces: false, progress.Add, default);
        Assert.Equal("celý obsah", File.ReadAllText(Local("a")));
        Assert.Equal(["celý obsah"], _marked);
        Assert.Equal(_server.Nodes[$"{Home}/a"].Content.Length, progress[^1]);
        Assert.Empty(Leftovers);
    }

    [Fact]
    public async Task AFailedOrCancelledDownloadLeavesTheOldFile()
    {
        _server.File($"{Home}/a", "nový");
        Local("a", "starý");
        _server.Before = (_, _) => throw new RemoteFileException(RemoteFileProblem.Failed);
        Assert.Equal(RemoteFileProblem.Failed, await ProblemAsync(() => _files.DownloadAsync($"{Home}/a", Local("a"), replaces: true, _ => { }, default)));
        using var cancellation = new CancellationTokenSource();
        _server.Before = (_, token) =>
        {
            cancellation.Cancel();
            return Task.Delay(-1, token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _files.DownloadAsync($"{Home}/a", Local("a"), replaces: true, _ => { }, cancellation.Token));
        // Soubor, který mezitím přibyl, se bez svolení nepřepíše.
        _server.Before = (_, _) => Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() => _files.DownloadAsync($"{Home}/a", Local("a"), replaces: false, _ => { }, default));
        Assert.Equal("starý", File.ReadAllText(Local("a")));
        Assert.Empty(Leftovers);
        await _files.DownloadAsync($"{Home}/a", Local("a"), replaces: true, _ => { }, default);
        Assert.Equal("nový", File.ReadAllText(Local("a")));
    }

    // Nahrání

    [Fact]
    public async Task AnUploadAppearsOnlyWhenItIsWhole()
    {
        _server.Before = (what, _) =>
        {
            if (what.StartsWith("write", StringComparison.Ordinal)) Assert.False(_server.Nodes.ContainsKey($"{Home}/a"));
            return Task.CompletedTask;
        };
        await _files.UploadAsync(Local("zdroj", "obsah ž"), Home, "a", replaces: false, _ => { }, default);
        Assert.Equal("obsah ž", _server.Text($"{Home}/a"));
        Assert.Empty(Leftovers);
        Assert.Equal(RemoteFileProblem.Exists, await ProblemAsync(() => _files.UploadAsync(Local("zdroj"), Home, "a", replaces: false, _ => { }, default)));
        Assert.Equal(RemoteFileProblem.BadName, await ProblemAsync(() => _files.UploadAsync(Local("zdroj"), Home, "../a", replaces: true, _ => { }, default)));
        await Assert.ThrowsAsync<FileNotFoundException>(() => _files.UploadAsync(Local("není"), Home, "b", replaces: false, _ => { }, default));
    }

    /// <summary>Přepsaný skript zůstane spustitelný, i na serveru, který neumí vyměnit soubor najednou.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public async Task ReplacingKeepsThePermissions(bool replacesAtOnce)
    {
        _server.ReplacesAtOnce = replacesAtOnce;
        _server.File($"{Home}/skript", "starý", 0b111_101_101);
        await _files.UploadAsync(Local("zdroj", "nový"), Home, "skript", replaces: true, _ => { }, default);
        Assert.Equal(("nový", 0b111_101_101), (_server.Text($"{Home}/skript"), _server.Nodes[$"{Home}/skript"].Permissions));
        Assert.Empty(Leftovers);
    }

    /// <summary>Nový obsah soukromého souboru nesmí být čitelný pro ostatní ani po dobu nahrávání.</summary>
    [Fact]
    public async Task TheContentIsNeverMorePublicThanTheOldFile()
    {
        _server.File($"{Home}/tajne.env", "staré", 0b110_000_000);
        List<int> permissions = [];
        _server.Before = (what, _) =>
        {
            if (what.StartsWith("overwrite", StringComparison.Ordinal)) permissions.Add(_server.Nodes[what.Split(' ')[1]].Permissions);
            return Task.CompletedTask;
        };
        await _files.UploadAsync(Local("zdroj", "nové"), Home, "tajne.env", replaces: true, _ => { }, default);
        Assert.Equal([0b110_000_000], permissions);
        Assert.Equal(("nové", 0b110_000_000), (_server.Text($"{Home}/tajne.env"), _server.Nodes[$"{Home}/tajne.env"].Permissions));
    }

    /// <summary>Server, který práva změnit nedovolí, by soukromý soubor zveřejnil. U veřejného o nic nejde.</summary>
    [Fact]
    public async Task AFileThatCannotBeProtectedIsNotReplaced()
    {
        _server.File($"{Home}/tajne.env", "staré", 0b110_000_000).File($"{Home}/veřejné", "staré");
        _server.Before = (what, _) => what.StartsWith("chmod", StringComparison.Ordinal) ? throw new RemoteFileException(RemoteFileProblem.Denied) : Task.CompletedTask;
        Assert.Equal(RemoteFileProblem.Exposed, await ProblemAsync(() => _files.UploadAsync(Local("zdroj", "nové"), Home, "tajne.env", replaces: true, _ => { }, default)));
        Assert.Equal("staré", _server.Text($"{Home}/tajne.env"));
        Assert.DoesNotContain(_server.Log, what => what.StartsWith("overwrite", StringComparison.Ordinal));
        await _files.UploadAsync(Local("zdroj"), Home, "veřejné", replaces: true, _ => { }, default);
        Assert.Equal("nové", _server.Text($"{Home}/veřejné"));
        Assert.Empty(Leftovers);
    }

    [Fact]
    public async Task ReplacingALinkWritesWhereItLeads()
    {
        _server.Folder("/data").File("/data/nastavení", "staré").Link($"{Home}/odkaz", "/data/nastavení").Link($"{Home}/složka", "/data");
        await _files.UploadAsync(Local("zdroj", "nové"), Home, "odkaz", replaces: true, _ => { }, default);
        Assert.Equal(("nové", RemoteKind.Link), (_server.Text("/data/nastavení"), _server.Nodes[$"{Home}/odkaz"].Kind));
        Assert.Equal(RemoteFileProblem.Exists, await ProblemAsync(() => _files.UploadAsync(Local("zdroj"), Home, "složka", replaces: true, _ => { }, default)));
        Assert.Empty(Leftovers);
    }

    [Theory, InlineData("write", true), InlineData("replace", true), InlineData("replace", false), InlineData("mv", false)]
    public async Task AFailedUploadLeavesTheOldFile(string step, bool replacesAtOnce)
    {
        _server.ReplacesAtOnce = replacesAtOnce;
        _server.File($"{Home}/a", "starý");
        var isFailing = true;
        _server.Before = (what, _) => isFailing && what.StartsWith(step, StringComparison.Ordinal) && (step != "mv" || what.EndsWith("/a", StringComparison.Ordinal))
            ? Fail() : Task.CompletedTask;
        Task Fail()
        {
            isFailing = false;
            throw new RemoteFileException(RemoteFileProblem.Failed);
        }
        Assert.Equal(RemoteFileProblem.Failed, await ProblemAsync(() => _files.UploadAsync(Local("zdroj", "nový"), Home, "a", replaces: true, _ => { }, default)));
        Assert.Equal("starý", _server.Text($"{Home}/a"));
        Assert.Empty(Leftovers);
    }

    /// <summary>Zavření okna počká, až se po přenosu uklidí, ale ne dlouho.</summary>
    [Fact]
    public async Task ClosingCleansUpTheUnfinishedUpload()
    {
        var started = new TaskCompletionSource();
        _server.Before = (what, token) =>
        {
            if (!what.StartsWith("write", StringComparison.Ordinal)) return Task.CompletedTask;
            started.TrySetResult();
            return Task.Delay(-1, token);
        };
        var upload = _files.UploadAsync(Local("zdroj", "obsah"), Home, "a", replaces: false, _ => { }, default);
        await started.Task;
        Assert.Single(Leftovers);
        await _files.DisposeAsync();
        Assert.Empty(Leftovers);
        Assert.True(_system.IsDisposed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _files.UploadAsync(Local("zdroj"), Home, "b", replaces: false, _ => { }, default));
    }
}
