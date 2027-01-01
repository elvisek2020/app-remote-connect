namespace RemoteApps.Kit.Tests;

public sealed class TransferQueueTests : IDisposable
{
    private const string Home = FakeServer.Home;
    private readonly DirectoryInfo _local = Directory.CreateTempSubdirectory("ra-fronta-");
    private readonly TestUi _ui = new();
    private readonly FakeServer _server = new();
    private readonly TransferQueue _queue = new();
    private FakeFiles? _system;

    public void Dispose() => _local.Delete(recursive: true);

    private void Attach()
    {
        _ui.Install();
        _queue.Attach(new(_system = new(_server)));
    }

    private string Local(string name, string? content = null)
    {
        var path = Path.Combine(_local.FullName, name);
        if (content is not null) File.WriteAllText(path, content);
        return path;
    }

    private static RemoteItem Item(string name, RemoteKind kind = RemoteKind.File) => new(Home, new(name, kind, 5, null, 0));
    private void UntilIdle() => _ui.Until("konec přenosů", () => !_queue.IsActive);
    private TransferConflict UntilAsked()
    {
        _ui.Until("otázka", () => _queue.Conflict is not null);
        return _queue.Conflict!;
    }
    private TransferState[] States => [.. _queue.Items.Select(item => item.State)];
    private IEnumerable<string> Leftovers => [.. _server.Nodes.Keys.Where(path => path.EndsWith(".tmp", StringComparison.Ordinal)), .. Directory.GetFiles(_local.FullName, "*.tmp")];

    [Fact]
    public void MovesFilesBothWaysOneByOne()
    {
        _server.File($"{Home}/a", "první").File($"{Home}/b", "druhý");
        Attach();
        var running = 0;
        _queue.Changed += () => running = Math.Max(running, _queue.Items.Count(item => item.State == TransferState.Running));
        _queue.Download([Item("a"), Item("b")], _local.FullName);
        _queue.Upload([Local("c", "třetí")], Home);
        UntilIdle();
        Assert.Equal([TransferState.Done, TransferState.Done, TransferState.Done], States);
        Assert.Equal(("první", "druhý", "třetí"), (File.ReadAllText(Local("a")), File.ReadAllText(Local("b")), _server.Text($"{Home}/c")));
        Assert.Equal(1, running);
        Assert.All(_queue.Items, item => Assert.Equal(item.Size, item.Transferred));
        Assert.Empty(Leftovers);
        _queue.RemoveFinished();
        Assert.Empty(_queue.Items);
    }

    /// <summary>Ať si server jméno vymyslí jakkoli, soubor skončí ve vybrané složce.</summary>
    [Fact]
    public void ADownloadStaysInTheChosenFolder()
    {
        _server.File($"{Home}/CON").File($"{Home}/a:b").File($"{Home}/konec. ");
        Attach();
        _queue.Download([Item("CON"), Item("a:b"), Item("konec. ")], _local.FullName);
        UntilIdle();
        Assert.Equal(["_CON", "a_b", "konec._"], Directory.GetFiles(_local.FullName).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["_CON", "a_b", "konec._"], _queue.Items.Select(item => item.Title));
    }

    [Theory]
    [InlineData(true, ConflictAnswer.Replace), InlineData(true, ConflictAnswer.KeepBoth), InlineData(true, ConflictAnswer.Skip)]
    [InlineData(false, ConflictAnswer.Replace), InlineData(false, ConflictAnswer.KeepBoth), InlineData(false, ConflictAnswer.Skip)]
    public void AnExistingFileIsAskedAbout(bool isUpload, ConflictAnswer answer)
    {
        _server.File($"{Home}/a.txt", isUpload ? "starý" : "nový");
        Local("a.txt", isUpload ? "nový" : "starý");
        // Číslo 2 je taky obsazené.
        if (isUpload) _server.File($"{Home}/a (2).txt", "jiný"); else Local("a (2).txt", "jiný");
        Attach();
        if (isUpload) _queue.Upload([Local("a.txt")], Home); else _queue.Download([Item("a.txt")], _local.FullName);
        var conflict = UntilAsked();
        Assert.True(conflict.CanReplace);
        Assert.Equal(TransferState.Asking, conflict.Transfer.State);
        _queue.Answer(conflict, answer, forAll: false);
        UntilIdle();
        Assert.Null(_queue.Conflict);
        string? Text(string name) => isUpload ? _server.Text($"{Home}/{name}") : File.Exists(Local(name)) ? File.ReadAllText(Local(name)) : null;
        Assert.Equal(answer switch
        {
            ConflictAnswer.Replace => ("nový", "jiný", null, TransferState.Done),
            ConflictAnswer.KeepBoth => ("starý", "jiný", "nový", TransferState.Done),
            _ => ("starý", "jiný", (string?)null, TransferState.Skipped),
        }, (Text("a.txt"), Text("a (2).txt"), Text("a (3).txt"), States[0]));
    }

    [Fact]
    public void OneAnswerCanServeTheWholeQueue()
    {
        foreach (var name in new[] { "a", "b", "c" })
        {
            _server.File($"{Home}/{name}", "starý");
            Local(name, "nový");
        }
        _server.Folder($"{Home}/složka");
        Local("složka", "nový");
        Attach();
        _queue.Upload([Local("a"), Local("b"), Local("složka"), Local("c")], Home);
        _queue.Answer(UntilAsked(), ConflictAnswer.Replace, forAll: true);
        // Složku souborem přepsat nejde, takže se na ni odpověď nevztahuje.
        var conflict = UntilAsked();
        Assert.Equal(("složka", false), (conflict.Transfer.Title, conflict.CanReplace));
        _queue.Answer(conflict, ConflictAnswer.Replace, forAll: false);
        Assert.Same(conflict, _queue.Conflict);
        _queue.Answer(conflict, ConflictAnswer.Skip, forAll: false);
        UntilIdle();
        Assert.Equal([TransferState.Done, TransferState.Done, TransferState.Skipped, TransferState.Done], States);
        Assert.Equal("nový", _server.Text($"{Home}/c"));

        // Další dávka se ptá znovu.
        _queue.Upload([Local("a")], Home);
        UntilAsked();
        _queue.CancelAll();
        UntilIdle();
        Assert.Equal(TransferState.Cancelled, States[^1]);
    }

    [Fact]
    public void CancellingCleansUpAndGoesOn()
    {
        _server.Before = (what, token) => what.StartsWith("write", StringComparison.Ordinal) && _queue.Items[0].State == TransferState.Running ? Task.Delay(-1, token) : Task.CompletedTask;
        Attach();
        _queue.Upload([Local("a", "1"), Local("b", "2"), Local("c", "3")], Home);
        _ui.Until("nahrávání", () => _server.Log.Any(what => what.StartsWith("write", StringComparison.Ordinal)));
        _queue.Cancel(_queue.Items[2]);
        _queue.Cancel(_queue.Items[0]);
        UntilIdle();
        Assert.Equal([TransferState.Cancelled, TransferState.Done, TransferState.Cancelled], States);
        Assert.Equal([$"{Home}/b"], _server.Under(Home));

        _queue.Retry(_queue.Items[0]);
        UntilIdle();
        Assert.Equal([TransferState.Done, TransferState.Cancelled, TransferState.Done], States);
        Assert.Equal("1", _server.Text($"{Home}/a"));
    }

    [Fact]
    public void AFailureDoesNotStopTheOthers()
    {
        _server.File($"{Home}/b");
        Directory.CreateDirectory(Local("složka"));
        Attach();
        _queue.Download([Item("není"), Item("roura", RemoteKind.Other)], _local.FullName);
        _queue.Upload([Local("složka"), Local("chybí")], Home);
        _server.Nodes[$"{Home}/roura"] = new(RemoteKind.Other, []);
        _queue.Download([Item("b")], _local.FullName);
        UntilIdle();
        Assert.Equal([TransferState.Failed, TransferState.Failed, TransferState.Failed, TransferState.Failed, TransferState.Done], States);
        Assert.Equal([RemoteFileProblem.NotFound.Text(), RemoteFileProblem.NotAFile.Text(), RemoteFileProblem.NotAFile.Text()], _queue.Items.Take(3).Select(item => item.Problem));
        Assert.Equal("V tomhle počítači už není.", _queue.Items[3].Problem);
    }

    [Fact]
    public void AnInterruptedTransferContinuesAfterReconnecting()
    {
        _server.File($"{Home}/a", "celý obsah");
        _server.Before = (what, _) =>
        {
            if (what.StartsWith("read", StringComparison.Ordinal)) _system!.Lose();
            return Task.CompletedTask;
        };
        Attach();
        _queue.Download([Item("a")], _local.FullName);
        _ui.Until("zpátky ve frontě", () => _server.Log.Count == 2 && States[0] == TransferState.Waiting);
        // Bez nového spojení se nic nezkouší.
        _ui.Settle();
        Assert.Equal(2, _server.Log.Count);
        Assert.Equal(0, _queue.Items[0].Transferred);
        _server.Before = (_, _) => Task.CompletedTask;
        Attach();
        UntilIdle();
        Assert.Equal((TransferState.Done, "celý obsah"), (States[0], File.ReadAllText(Local("a"))));
        Assert.Empty(Leftovers);
    }

    /// <summary>Kontrola místních souborů nesmí běžet ve vlákně rozhraní: nad nedostupnou síťovou složkou by stála všechna okna.</summary>
    [Fact]
    public void LocalFilesAreNotTouchedFromTheUi()
    {
        Attach();
        _queue.Upload(Enumerable.Range(0, 20).Select(number => Local($"chybí {number}")), Home);
        // Ve vlákně rozhraní by se neúspěch všech poznal dřív, než se volání vrátí.
        Assert.True(_queue.IsActive);
        UntilIdle();
        Assert.All(_queue.Items, item => Assert.Equal("V tomhle počítači už není.", item.Problem));
    }

    /// <summary>Spojení spadlo ve chvíli, kdy byl původní soubor odložený stranou a nový ještě nebyl na místě, nebo se nepoznalo, že už je.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public void AnInterruptedReplacementIsFinishedAfterReconnecting(bool isNewInPlace)
    {
        _server.ReplacesAtOnce = false;
        _server.File($"{Home}/skript", "starý", 0b111_101_101);
        Local("skript", "nový");
        _server.Before = (what, _) =>
        {
            if (!what.StartsWith("mv", StringComparison.Ordinal) || !what.EndsWith("/skript", StringComparison.Ordinal)) return Task.CompletedTask;
            if (isNewInPlace && _server.Nodes.TryRemove(what.Split(' ')[1], out var node)) _server.Nodes[$"{Home}/skript"] = node;
            _system!.Lose();
            return Task.CompletedTask;
        };
        Attach();
        _queue.Upload([Local("skript")], Home);
        _queue.Answer(UntilAsked(), ConflictAnswer.Replace, forAll: false);
        _ui.Until("zpátky ve frontě", () => States[0] == TransferState.Waiting);
        var backup = _queue.Items[0].Backup!;
        Assert.Equal(("starý", isNewInPlace ? "nový" : null), (_server.Text(backup.Path), _server.Text($"{Home}/skript")));

        _server.Before = (_, _) => Task.CompletedTask;
        Attach();
        // Na přepsání se znovu neptá, to už uživatel potvrdil.
        UntilIdle();
        Assert.Equal((TransferState.Done, null, null), (States[0], _queue.Items[0].Problem, _queue.Items[0].Backup));
        Assert.Equal(("nový", 0b111_101_101), (_server.Text($"{Home}/skript"), _server.Nodes[$"{Home}/skript"].Permissions));
        Assert.Null(_server.Text(backup.Path));
    }

    /// <summary>Když se k souboru aplikace už nevrátí, musí uživatel vědět, kde ten původní je.</summary>
    [Fact]
    public void AnAbandonedReplacementSaysWhereTheOldFileIs()
    {
        _server.ReplacesAtOnce = false;
        _server.File($"{Home}/a", "starý");
        _server.Before = (what, _) =>
        {
            if (what.StartsWith("mv", StringComparison.Ordinal) && what.EndsWith("/a", StringComparison.Ordinal)) _system!.Lose();
            return Task.CompletedTask;
        };
        Attach();
        _queue.Upload([Local("a", "nový")], Home);
        _queue.Answer(UntilAsked(), ConflictAnswer.Replace, forAll: false);
        _ui.Until("zpátky ve frontě", () => States[0] == TransferState.Waiting);
        _queue.CancelAll();
        var (problem, backup) = (_queue.Items[0].Problem!, _queue.Items[0].Backup!.Path);
        Assert.Contains($"ve složce {Home} ", problem);
        Assert.Contains(backup[(backup.LastIndexOf('/') + 1)..], problem);
    }

    /// <summary>Soubor, na kterém spojení padá pokaždé, nesmí vést k nekonečnému obnovování.</summary>
    [Fact]
    public void AnAlwaysInterruptedTransferGivesUp()
    {
        _server.File($"{Home}/a");
        _server.Before = (what, _) =>
        {
            if (what.StartsWith("read", StringComparison.Ordinal)) _system!.Lose();
            return Task.CompletedTask;
        };
        Attach();
        _queue.Download([Item("a")], _local.FullName);
        for (var loss = 1; loss < TransferQueue.MostLosses; loss++)
        {
            _ui.Until("výpadek", () => _server.Log.Count == 2 * loss && States[0] == TransferState.Waiting);
            Attach();
        }
        UntilIdle();
        Assert.Equal((TransferState.Failed, RemoteFileProblem.Lost.Text()), (States[0], _queue.Items[0].Problem));
    }
}
