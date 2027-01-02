using System.Text.Json.Nodes;

namespace RemoteApps.Kit.Tests;

public sealed class LibraryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");
    private readonly InMemorySecretStore _secrets = new();
    private readonly InMemorySshKeyStore _keys = new();
    private readonly Library _library;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public LibraryTests(Xunit.Abstractions.ITestOutputHelper output) => (_output, _library) = (output, new(_directory, _secrets, _keys));
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private static Guid Id(int number) => new($"00000000-0000-4000-8000-{number:D12}");

    private Folder AddFolder(int number, string name, int? parent = null, long? order = null)
    {
        var folder = new Folder { Id = Id(number), Name = name, Parent = parent is { } id ? Id(id) : null, Order = order };
        _library.Folders.Restore(folder);
        return folder;
    }

    private ConnectionProfile AddProfile(int number, string name, int? folder = null, long? order = null, ProfileKind kind = ProfileKind.Windows, string username = "jana", Guid? login = null)
    {
        var profile = ConnectionProfile.Create(kind) with
        {
            Id = Id(number), Name = name, Host = "pc", Username = username, Folder = folder is { } id ? Id(id) : null, Order = order, Login = login,
        };
        _library.Profiles.Save(profile);
        return _library.Profiles.Find(profile.Id)!;
    }

    private SharedLogin AddLogin(int number, string name, string username, string? password = null)
    {
        var login = new SharedLogin { Id = Id(number), Name = name, Username = username };
        _library.Logins.Save(login, password);
        return login;
    }

    private string[] Names(int? folder = null) => [.. _library.Tree.ProfilesIn(folder is { } id ? Id(id) : null).Select(profile => profile.Name)];
    private string[] FolderNames(int? parent = null) => [.. _library.Tree.FoldersIn(parent is { } id ? Id(id) : null).Select(node => node.Folder.Name)];

    // Strom

    private static IEnumerable<JsonObject> Rows(IReadOnlyList<FolderNode> folders, IReadOnlyList<ConnectionProfile> profiles, Guid? parent) =>
    [
        .. folders.SelectMany(node => Rows(node.Folders, node.Profiles, node.Folder.Id).Prepend(new()
        {
            ["folder"] = JsonFile.Text(node.Folder.Id), ["level"] = node.Level, ["parent"] = node.Parent is { } id ? JsonFile.Text(id) : null,
        })),
        .. profiles.Select(profile => new JsonObject { ["profile"] = JsonFile.Text(profile.Id), ["in"] = parent is { } id ? JsonFile.Text(id) : null }),
    ];

    /// <summary>Případy z nezávislého modelu testing/export/tree-cases.mjs, společné s aplikací pro Apple.</summary>
    [Fact]
    public void ArrangesTheSharedCases()
    {
        var cases = JsonNode.Parse(File.ReadAllText(Fixture.Path("testing", "export", "tree-cases.json")))!["cases"]!.AsArray();
        Assert.True(cases.Count > 300);
        Assert.Equal(LibraryTree.DeepestLevel, cases.SelectMany(item => item!["rows"]!.AsArray()).Max(row => (int?)row!["level"]));
        foreach (var item in cases)
        {
            static Guid? Link(JsonNode item, string name) => (string?)item[name] is { } id ? new Guid(id) : null;
            var tree = new LibraryTree(
                [.. item!["folders"]!.AsArray().Select(folder => new Folder { Id = Link(folder!, "id")!.Value, Name = (string)folder!["name"]!, Parent = Link(folder, "parent"), Order = (long?)folder["order"] })],
                [.. item["profiles"]!.AsArray().Select(profile => new ConnectionProfile
                {
                    Id = Link(profile!, "id")!.Value, Name = (string)profile!["name"]!, Host = (string)profile["host"]!, Folder = Link(profile, "folder"), Order = (long?)profile["order"],
                })]);
            Assert.True(item["rows"]!.ToJsonString() == new JsonArray([.. Rows(tree.Folders, tree.Profiles, null)]).ToJsonString(), (string)item["name"]!);
            Assert.All(tree.AllFolders, node => Assert.Same(node, tree.Find(node.Folder.Id)));
            Assert.Equal(item["profiles"]!.AsArray().Count, tree.Profiles.Count + tree.Folders.Sum(folder => folder.TotalCount));
        }
    }

    /// <summary>Složky vnořené jedna do druhé, 1 je nahoře.</summary>
    private static List<Folder> Chain(int length) => [.. Enumerable.Range(1, length).Select(number => new Folder { Id = Id(number), Name = $"{number}", Parent = number > 1 ? Id(number - 1) : null })];

    /// <summary>Řetěz ze souborů od jinud může být libovolně dlouhý, i do kruhu.</summary>
    [Fact]
    public void AVeryLongChainDoesNotCrash()
    {
        const int last = LibraryTree.DeepestLevel;
        var folders = Chain(2000);
        for (var round = 0; round < 2; round++)
        {
            var tree = new LibraryTree(folders, []);
            Assert.Equal(Id(1), Assert.Single(tree.Folders).Folder.Id);
            Assert.Equal(2000 - last + 1, tree.Find(Id(last - 1))!.Folders.Count);
            Assert.Equal((last, Id(last - 1)), (tree.Find(Id(2000))!.Level, tree.Find(Id(2000))!.Parent!.Value));
            Assert.Equal(2000, tree.AllFolders.Count());
            Assert.False(tree.CanMove(Id(1), Id(2)));
            folders[0] = folders[0] with { Parent = Id(2000) };
        }
    }

    [Fact]
    public void AllowsEightLevels()
    {
        const int last = LibraryTree.DeepestLevel;
        Assert.Equal(8, last);
        foreach (var folder in Chain(last)) _library.Folders.Save(folder);
        AddFolder(21, "Jinde"); AddFolder(22, "Uvnitř", 21);
        var tree = _library.Tree;
        Assert.Equal(last, tree.Find(Id(last))!.Level);
        Assert.True(tree.CanMove(Id(99), Id(last - 1)));
        Assert.False(tree.CanMove(Id(99), Id(last)));
        Assert.False(tree.CanMove(Id(99), Id(99)));
        Assert.False(tree.CanMove(Id(99), Id(98)));
        // Přesouvá se i s podsložkami.
        Assert.True(tree.CanMove(Id(21), Id(last - 2)));
        Assert.False(tree.CanMove(Id(21), Id(last - 1)));
        Assert.True(tree.CanMove(Id(2), Id(21)));
        Assert.False(tree.CanMove(Id(2), Id(22)));
        Assert.False(tree.CanMove(Id(1), Id(21)));
        Assert.False(tree.CanMove(Id(1), Id(3)));
        Assert.True(tree.CanMove(Id(last), null));
        Assert.Throws<FolderPlacementException>(() => _library.Folders.Save(new() { Name = "Hluboko", Parent = Id(last) }));
        Assert.Throws<FolderPlacementException>(() => _library.Move(_library.Folders.Find(Id(1))!, Id(2)));
        Assert.Throws<FolderPlacementException>(() => _library.Move(_library.Folders.Find(Id(1))!, Id(21)));
        Assert.Throws<FolderPlacementException>(() => _library.Place(_library.Folders.Find(Id(1))!, Id(2), before: null));
        Assert.Equal(last + 2, _library.Folders.Folders.Count);
    }

    /// <summary>2000 připojení a 500 složek v osmi úrovních. Měří se proti jednomu sestavení stromu, takže na rychlosti počítače
    /// nezáleží: na co se seznam ptá u každého řádku, to musí být i pro všechny řádky dohromady zlomek.</summary>
    [Fact]
    public void ABigLibraryIsFast()
    {
        var random = new Random(7);
        List<Folder> folders = [.. Enumerable.Range(1, 500).Select(number => new Folder { Id = Id(number), Name = $"Složka {number}", Parent = number > 20 ? Id(random.Next(Math.Max(1, number - 60), number)) : null })];
        List<ConnectionProfile> profiles = [.. Enumerable.Range(1, 2000).Select(number => new ConnectionProfile { Id = Id(1000 + number), Name = $"Server {number}", Host = $"s{number}.example", Folder = Id(random.Next(1, 521)) })];
        var tree = new LibraryTree(folders, profiles);
        Assert.Equal((500, 8, 2000), (tree.AllFolders.Count(), tree.AllFolders.Max(node => node.Level), tree.Profiles.Count + tree.Folders.Sum(node => node.TotalCount)));
        (string Name, double Limit, Func<bool> Work)[] works =
        [
            ("sestavení", 1, () => (tree = new(folders, profiles)).Folders.Count > 0),
            ("složky", 0.04, () => folders.TrueForAll(folder => tree.Find(folder.Id) is { Level: > 0, TotalCount: >= 0 })),
            ("připojení", 0.3, () => profiles.Count(profile => tree.FolderOf(profile) is not null) > 1000),
            ("seznam", 0.5, () => tree.AllFolders.Count() == 500),
            ("kam přesunout", 10, () => tree.AllFolders.Count(node => tree.CanMove(Id(1), node.Folder.Id)) is > 0 and < 500),
            ("hledání", 60, () => tree.Search("server slozka").Count > 1000),
            ("přesun", 3, () => tree.Moving(folders[499], null).Count == 1),
        ];
        var best = new TimeSpan[works.Length];
        Array.Fill(best, TimeSpan.MaxValue);
        // Všechno se střídá a platí nejlepší pokus, ostatní mohl zdržet jiný program nebo překlad kódu za běhu.
        for (var round = 0; round < 40; round++)
            for (var index = 0; index < works.Length; index++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var isRight = works[index].Work();
                clock.Stop();
                Assert.True(isRight, works[index].Name);
                if (clock.Elapsed < best[index]) best[index] = clock.Elapsed;
            }
        var ratios = works.Select((work, index) => (work.Name, work.Limit, Ratio: best[index] / best[0])).ToList();
        var seen = $"Velký strom: sestavení {best[0].TotalMilliseconds:F2} ms, násobky {string.Join(", ", ratios.Skip(1).Select(work => $"{work.Name} {work.Ratio:F4} (mez {work.Limit})"))}";
        _output.WriteLine(seen);
        Assert.True(ratios.TrueForAll(work => work.Ratio <= work.Limit), seen);
    }

    /// <summary>Ze dvou zařízení naráz může vzniknout cokoli. Přejmenovat to jde dál a ven z toho vede každý povolený přesun.</summary>
    [Fact]
    public void ACycleCanBeRepaired()
    {
        AddFolder(1, "A", 2); AddFolder(2, "B", 1); AddFolder(3, "C"); AddFolder(4, "D", 3);
        _library.Folders.Save(_library.Folders.Find(Id(2))! with { Name = "Nové B" });
        Assert.Equal(Id(1), _library.Folders.Find(Id(2))!.Parent);
        var tree = _library.Tree;
        Assert.False(tree.CanMove(Id(1), Id(2)));
        Assert.True(tree.CanMove(Id(2), Id(4)));
        // A je v souboru pod B, ale vidět je nahoře, takže tam zůstane.
        _library.Move(_library.Folders.Find(Id(2))!, Id(4));
        Assert.Equal(["A", "C"], FolderNames());
        Assert.Equal(["Nové B"], FolderNames(4));
        Assert.Equal((null, Id(4)), (_library.Folders.Find(Id(1))!.Parent, _library.Folders.Find(Id(2))!.Parent));
    }

    /// <summary>Každý povolený přesun v každém rozbitém stromu ze společných případů: složka je tam, kam ji uživatel dal, a ostatní
    /// se ani nehnou.</summary>
    [Fact]
    public void AMoveNeverMovesTheOthers()
    {
        var moves = 0;
        foreach (var item in JsonNode.Parse(File.ReadAllText(Fixture.Path("testing", "export", "tree-cases.json")))!["cases"]!.AsArray())
        {
            List<Folder> folders = [.. item!["folders"]!.AsArray().Select(folder => new Folder
            {
                Id = new((string)folder!["id"]!), Name = (string)folder["name"]!, Parent = (string?)folder["parent"] is { } id ? new Guid(id) : null, Order = (long?)folder["order"],
            })];
            var before = new LibraryTree(folders, []);
            foreach (var folder in folders)
            {
                foreach (var parent in folders.Select(known => (Guid?)known.Id).Append(null).Where(parent => before.CanMove(folder.Id, parent)))
                {
                    var changed = before.Moving(folder, parent).ToDictionary(known => known.Id);
                    var after = new LibraryTree([.. folders.Select(known => changed.GetValueOrDefault(known.Id, known))], []);
                    Assert.All(folders, known => Assert.Equal(known.Id == folder.Id ? parent : before.Find(known.Id)!.Parent, after.Find(known.Id)!.Parent));
                    moves++;
                }
                Assert.False(before.CanMove(folder.Id, folder.Id));
            }
        }
        Assert.True(moves > 2000, $"{moves}");
    }

    [Fact]
    public void TheEditorMovesAndForgetsTheOldOrder()
    {
        AddFolder(1, "A"); AddFolder(2, "B", order: 5); AddFolder(3, "C", 2);
        _library.Save(_library.Folders.Find(Id(2))! with { Name = "B2" });
        Assert.Equal(5, _library.Folders.Find(Id(2))!.Order);
        _library.Save(_library.Folders.Find(Id(2))! with { Name = "B3", Parent = Id(1) });
        Assert.Equal(new() { Id = Id(2), Name = "B3", Parent = Id(1) }, _library.Folders.Find(Id(2)));
        Assert.Throws<FolderPlacementException>(() => _library.Save(_library.Folders.Find(Id(1))! with { Parent = Id(3) }));
        var profile = AddProfile(11, "Mac", 1, 7);
        _library.Save(profile with { Name = "Mac 2" });
        Assert.Equal(7, _library.Profiles.Find(Id(11))!.Order);
        _library.Save(profile with { Folder = Id(2) });
        Assert.Equal((Id(2), (long?)null), (_library.Profiles.Find(Id(11))!.Folder, _library.Profiles.Find(Id(11))!.Order));
    }

    // Pořadí

    [Theory]
    [InlineData("", 0, "-")]
    [InlineData("1024", 0, "512 1024")]
    [InlineData("1024", 1, "1024 2048")]
    [InlineData("1024 2048", 1, "1024 1536 2048")]
    [InlineData("1 3", 1, "1 2 3")]
    [InlineData("1", 0, "0 1")]
    [InlineData("0", 0, "1024 2048")]
    [InlineData("1 2", 1, "1024 2048 3072")]
    [InlineData("5 5", 1, "1024 2048 3072")]
    [InlineData("- -", 1, "1024 2048 3072")]
    [InlineData("7 -", 1, "1024 2048 3072")]
    [InlineData("7 9 -", 1, "7 8 9 -")]
    [InlineData("9007199254740991", 1, "1024 2048")]
    [InlineData("9007199254740989 9007199254740991", 1, "9007199254740989 9007199254740990 9007199254740991")]
    public void NumbersOnlyWhatItHasTo(string others, int index, string expected)
    {
        long?[] orders = [.. others.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(text => text == "-" ? (long?)null : long.Parse(text))];
        Assert.Equal(expected, string.Join(' ', Ordering.Insert(orders, index).Select(order => order?.ToString() ?? "-")));
    }

    [Fact]
    public void AMoveBetweenNeighboursWritesOneFile()
    {
        AddProfile(1, "Alfa", order: 1024); AddProfile(2, "Beta", order: 2048); var last = AddProfile(3, "Gama", order: 3072);
        var before = Files();
        _library.Place(last, null, before: Id(2));
        Assert.Equal(["Alfa", "Gama", "Beta"], Names());
        Assert.Equal(1, Files().Count(file => !before.Contains(file)));
        // Na svém místě se nezapíše nic.
        before = Files();
        _library.Place(last, null, before: Id(2));
        _library.Place(last, null, before: Id(3));
        _library.Place(_library.Profiles.Find(Id(2))!, null, before: null);
        Assert.Equal(before, Files());

        List<string> Files() => [.. Directory.GetFiles(Path.Combine(_directory, "Profiles")).Order().Select(File.ReadAllText)];
    }

    /// <summary>Náhodné přesuny proti obyčejným seznamům jmen. Kontroluje i to, že po znovunačtení z disku je pořadí stejné.</summary>
    [Theory, InlineData(1), InlineData(2), InlineData(3)]
    public void RandomMovesKeepTheOrderTheUserSaw(int seed)
    {
        var random = new Random(seed);
        AddFolder(100, "Jedna"); AddFolder(101, "Dvě");
        Guid?[] places = [null, Id(100), Id(101)];
        var model = places.Select(_ => new List<Guid>()).ToArray();
        for (var number = 1; number <= 12; number++)
        {
            AddProfile(number, $"Mac {number}", number % 3 == 0 ? null : 99 + number % 3);
            model[number % 3].Add(Id(number));
        }
        for (var step = 0; step < 150; step++)
        {
            var id = Id(random.Next(1, 13));
            var profile = _library.Profiles.Find(id)!;
            var to = random.Next(3);
            var from = Array.FindIndex(model, list => list.Contains(id));
            switch (random.Next(4))
            {
                case 0 when from != to:
                    model[from].Remove(id);
                    // Bez čísla je za očíslovanými podle názvu.
                    var numbered = model[to].TakeWhile(other => _library.Profiles.Find(other)!.Order is not null).ToList();
                    model[to] = [.. numbered, .. model[to].Skip(numbered.Count).Append(id).OrderBy(other => int.Parse(other.ToString()[^4..]))];
                    _library.Move(profile, places[to]);
                    break;
                case 1:
                    var by = random.Next(2) * 2 - 1;
                    var index = model[from].IndexOf(id);
                    Assert.Equal(index + by >= 0 && index + by < model[from].Count, _library.CanShift(profile, by));
                    if (_library.CanShift(profile, by)) (model[from][index], model[from][index + by]) = (model[from][index + by], id);
                    _library.Shift(profile, by);
                    break;
                default:
                    model[from].Remove(id);
                    var at = random.Next(model[to].Count + 1);
                    _library.Place(profile, places[to], at < model[to].Count ? model[to][at] : null);
                    model[to].Insert(at, id);
                    break;
            }
            if (step % 10 == 0) _library.Profiles.Reload();
            for (var place = 0; place < 3; place++) Assert.Equal(model[place], _library.Tree.ProfilesIn(places[place]).Select(known => known.Id));
        }
    }

    /// <summary>Připojení hned pod podsložkou leží v seznamu pod jejím posledním, ale patří do nadřazené.</summary>
    [Fact]
    public void ADropBetweenTwoFoldersCounts()
    {
        AddFolder(1, "Skříň"); AddFolder(2, "Police", 1);
        var first = AddProfile(11, "A", 2); var nas = AddProfile(12, "NAS", 2); var mac = AddProfile(13, "Mac", 1); var last = AddProfile(14, "Zzz", 1);
        var tree = _library.Tree;
        Assert.True(tree.CanPlace(mac, nas, isBelow: true, out var before));
        Assert.Null(before);
        _library.Place(mac, Id(2), before);
        Assert.Equal(["A", "NAS", "Mac"], Names(2));
        _library.Place(_library.Profiles.Find(Id(13))!, Id(1), before: Id(14));
        tree = _library.Tree;
        Assert.True(tree.CanPlace(nas, mac, isBelow: false, out before));
        Assert.Equal(Id(13), before);
        Assert.True(tree.CanPlace(first, mac, isBelow: true, out before));
        Assert.Equal(Id(14), before);
        // Vedle sebe sama a na svém místě se nic nezmění.
        Assert.False(tree.CanPlace(nas, nas, isBelow: true, out _));
        Assert.False(tree.CanPlace(nas, first, isBelow: true, out _));
        Assert.False(tree.CanPlace(mac, last, isBelow: false, out _));
        Assert.True(tree.CanPlace(nas, first, isBelow: false, out before));
        Assert.Equal(Id(11), before);
    }

    /// <summary>Vložení na určené místo v každém rozbitém stromu ze společných případů: ostatní složky zůstanou pod svou nadřazenou.</summary>
    [Fact]
    public void PlacingAFolderNeverMovesTheOthers()
    {
        var number = 0;
        // Pojmenované případy jsou na začátku a hluboké jsou mezi nimi. Každé umístění zapisuje na disk, proto ne všechny.
        foreach (var item in JsonNode.Parse(File.ReadAllText(Fixture.Path("testing", "export", "tree-cases.json")))!["cases"]!.AsArray().Take(50))
        {
            List<Folder> folders = [.. item!["folders"]!.AsArray().Select(folder => new Folder
            {
                Id = new((string)folder!["id"]!), Name = (string)folder["name"]!, Parent = (string?)folder["parent"] is { } id ? new Guid(id) : null, Order = (long?)folder["order"],
            })];
            var before = new LibraryTree(folders, []);
            foreach (var folder in folders)
            {
                foreach (var target in folders.Where(target => target.Id != folder.Id && before.CanMove(folder.Id, before.Find(target.Id)!.Parent)))
                {
                    var directory = Path.Combine(_directory, $"{number++}");
                    Directory.CreateDirectory(Path.Combine(directory, "Folders"));
                    foreach (var known in folders) File.WriteAllBytes(Path.Combine(directory, "Folders", $"{known.Id.ToString().ToUpperInvariant()}.json"), FolderFile.Encode(known, null));
                    var library = new Library(directory, new InMemorySecretStore(), new InMemorySshKeyStore());
                    var parent = before.Find(target.Id)!.Parent;
                    library.Place(library.Folders.Find(folder.Id)!, parent, target.Id);
                    var after = library.Tree;
                    Assert.All(folders, known => Assert.Equal(known.Id == folder.Id ? parent : before.Find(known.Id)!.Parent, after.Find(known.Id)!.Parent));
                    var siblings = after.FoldersIn(parent).Select(node => node.Folder.Id).ToList();
                    Assert.Equal(siblings.IndexOf(target.Id) - 1, siblings.IndexOf(folder.Id));
                }
            }
        }
        Assert.True(number > 500, $"{number}");
    }

    [Fact]
    public void FoldersMoveAndShiftToo()
    {
        AddFolder(1, "A"); AddFolder(2, "B"); AddFolder(3, "C"); AddFolder(4, "D", 1);
        var c = _library.Folders.Find(Id(3))!;
        Assert.False(_library.CanShift(c, 1));
        _library.Shift(c, -1);
        Assert.Equal(["A", "C", "B"], FolderNames());
        _library.Place(c, Id(1), before: Id(4));
        Assert.Equal(["C", "D"], FolderNames(1));
        Assert.Equal(["A", "B"], FolderNames());
        _library.Move(c, null);
        Assert.Null(_library.Folders.Find(Id(3))!.Order);
        Assert.Equal(["A", "B", "C"], FolderNames());
        _library.Shift(c, -1);
        _library.SortFolders(null);
        Assert.Equal(["A", "B", "C"], FolderNames());
        Assert.All(_library.Folders.Folders.Where(folder => folder.Parent is null), folder => Assert.Null(folder.Order));
    }

    [Fact]
    public void SortingForgetsOnlyThisFolder()
    {
        AddFolder(1, "A");
        AddProfile(11, "Beta", 1, 1); AddProfile(12, "Alfa", 1, 2); AddProfile(13, "Gama", order: 1); AddProfile(14, "Delta");
        _library.SortProfiles(Id(1));
        Assert.Equal(["Alfa", "Beta"], Names(1));
        Assert.Equal(["Gama", "Delta"], Names());
    }

    [Fact]
    public void AMissingFolderStaysWhileTheProfileMovesAtTheTop()
    {
        var orphan = AddProfile(1, "Alfa", 99);
        AddProfile(2, "Beta");
        _library.Move(orphan, null);
        _library.Shift(orphan, 1);
        Assert.Equal(["Beta", "Alfa"], Names());
        Assert.Equal(Id(99), _library.Profiles.Find(Id(1))!.Folder);
        Assert.Equal(Id(99), _library.CopyOf(orphan).Folder);
    }

    // Mazání složky

    [Fact]
    public void DeletingAFolderMovesItsContentsUp()
    {
        AddFolder(1, "A"); var middle = AddFolder(2, "B", 1); AddFolder(3, "C", 2);
        AddProfile(11, "V prostřední", 2, 5); AddProfile(12, "Nahoře", 1);
        _library.Delete(middle);
        Assert.Equal(["C"], FolderNames(1));
        // V nadřazené složce staré číslo nic neznamená.
        Assert.Equal(["Nahoře", "V prostřední"], Names(1));
        // Nejvyšší úroveň: nic se nepřepisuje, jen ukazuje na složku, která není.
        _library.Delete(_library.Folders.Find(Id(1))!);
        Assert.Equal(["C"], FolderNames());
        Assert.Equal(["Nahoře", "V prostřední"], Names());
        Assert.Equal((Id(1), Id(1)), (_library.Profiles.Find(Id(11))!.Folder, _library.Folders.Find(Id(3))!.Parent));
    }

    [Theory, InlineData(1), InlineData(2), InlineData(3)]
    public void DeletingFromACycleLosesNothing(int deleted)
    {
        AddFolder(1, "A", 3); AddFolder(2, "B", 1); AddFolder(3, "C", 2);
        foreach (var number in new[] { 1, 2, 3 }) AddProfile(10 + number, $"Mac {number}", number);
        _library.Delete(_library.Folders.Find(Id(deleted))!);
        var tree = _library.Tree;
        Assert.Equal(2, tree.AllFolders.Count());
        Assert.Equal(3, tree.Profiles.Count + tree.Folders.Sum(folder => folder.TotalCount));
        Assert.DoesNotContain(_library.Folders.Folders, folder => folder.Parent == folder.Id);
    }

    // Hledání

    private string[] Found(string text) => [.. _library.Tree.Search(text).Select(profile => profile.DisplayName)];

    [Fact]
    public void SearchingFindsEveryWordAnywhere()
    {
        AddFolder(1, "Práce"); AddFolder(2, "Účetní", 1); AddFolder(3, "Domov");
        AddProfile(11, "Žluťoučký server", 2);
        _library.Profiles.Save(AddProfile(12, "Mac 10", 3) with { Host = "mac.local", Port = 5901 });
        _library.Profiles.Save(AddProfile(13, "Mac 2") with { Host = "192.0.2.7" });
        _library.Profiles.Save(AddProfile(14, "") with { Kind = ProfileKind.Web, Url = "https://nas.local/Stav" });

        Assert.Equal(["Žluťoučký server"], Found("ZLUTOUCKY"));
        Assert.Equal(["Žluťoučký server"], Found("z\u030Cluťoučký"));
        // Název, adresa i nadřazené složky, každé slovo klidně jinde.
        Assert.Equal(["Žluťoučký server"], Found("  prace   ser "));
        Assert.Equal(["Žluťoučký server"], Found("ucetni pc"));
        Assert.Equal(["Mac 2", "Mac 10"], Found("mac"));
        Assert.Equal(["Mac 10"], Found("mac :5901"));
        Assert.Equal(["Mac 2"], Found("192.0.2"));
        Assert.Equal(["nas.local"], Found("nas stav"));
        Assert.Empty(Found("mac prace"));
        // Konec názvu a začátek adresy nejsou jedno slovo.
        Assert.Empty(Found("10mac"));
        Assert.Empty(Found("   "));
    }

    // Údaje pro složku

    [Fact]
    public void ANewConnectionTakesWhatTheFolderAgreesOn()
    {
        AddFolder(1, "A"); AddFolder(2, "B", 1);
        var firm = AddLogin(50, "Firma", "jana", "tajné");
        var other = AddLogin(51, "Jiné", "petr");
        Assert.Equal((Id(1), (Guid?)null), (_library.New(ProfileKind.Windows, Id(1)).Folder, _library.New(ProfileKind.Windows, Id(1)).Login));
        AddProfile(11, "PC 1", 1, login: firm.Id); AddProfile(12, "PC 2", 1, login: firm.Id);
        Assert.Equal(firm.Id, _library.New(ProfileKind.Windows, Id(1)).Login);
        // Jiný druh, podsložka ani seznam bez složky se neptají.
        Assert.Null(_library.New(ProfileKind.Ssh, Id(1)).Login);
        Assert.Null(_library.New(ProfileKind.Windows, Id(2)).Login);
        Assert.Null(_library.New(ProfileKind.Windows, null).Login);
        Assert.Null(_library.New(ProfileKind.Web, Id(1)).Login);
        AddProfile(13, "PC 3", 1, login: other.Id);
        Assert.Null(_library.New(ProfileKind.Windows, Id(1)).Login);
        _library.Profiles.Delete(Id(13));
        AddProfile(14, "PC 4", 1);
        Assert.Null(_library.New(ProfileKind.Windows, Id(1)).Login);
        _library.Profiles.Delete(Id(14));
        // Údaje, které tu nejsou, se nenabídnou.
        _library.Logins.Delete(firm.Id);
        Assert.Null(_library.New(ProfileKind.Windows, Id(1)).Login);
    }

    [Fact]
    public void AFolderLoginGoesOnlyToTheChosenConnections()
    {
        AddFolder(1, "A"); AddFolder(2, "B", 1);
        var firm = AddLogin(50, "Firma", "jana", "tajné");
        AddProfile(11, "PC 1", 1, username: "petr"); AddProfile(12, "PC 2", 2); AddProfile(13, "Nevybrané", 1); AddProfile(14, "Jinde");
        _library.Profiles.Save(AddProfile(15, "Odkaz", 1) with { Kind = ProfileKind.Web, Url = "https://pc/" });
        foreach (var number in new[] { 11, 12, 13 }) _secrets.Save(Id(number), new(_library.Profiles.Find(Id(number))!.Username, "vlastní", "pc:3389"));
        Assert.Equal([Id(12), Id(13), Id(15), Id(11)], _library.Tree.Find(Id(1))!.AllProfiles.Select(profile => profile.Id));

        Assert.Empty(_library.Assign(firm, [Id(11), Id(12), Id(15), Id(99)]));
        Assert.Equal([firm.Id, firm.Id, null, null, null], new[] { 11, 12, 13, 14, 15 }.Select(number => _library.Profiles.Find(Id(number))!.Login));
        Assert.Equal("jana", _library.Profiles.Find(Id(11))!.Username);
        // Heslo jiného účtu zmizelo, nevybrané připojení si nechalo svoje.
        Assert.Null(_secrets.Load(Id(11)));
        Assert.NotNull(_secrets.Load(Id(13)));

        // Přesun údaje nemění, ani do složky, kde mají všichni jiné.
        _library.Move(_library.Profiles.Find(Id(13))!, Id(2));
        _library.Move(_library.Profiles.Find(Id(12))!, null);
        Assert.Equal(((Guid?)null, firm.Id), (_library.Profiles.Find(Id(13))!.Login, _library.Profiles.Find(Id(12))!.Login));
    }

    [Fact]
    public void TakingTheFolderLoginAwayLeavesTheAccountAndNoPassword()
    {
        AddFolder(1, "A");
        var firm = AddLogin(50, "Firma", "jana", "tajné");
        AddProfile(11, "PC 1", 1, login: firm.Id); AddProfile(12, "Vlastní", 1); AddProfile(13, "Údaje chybí", 1, login: Id(99));
        foreach (var number in new[] { 11, 12, 13 }) _secrets.Save(Id(number), new("jana", "z doby předtím", "pc:3389"));
        _library.Logins.Save(firm with { Username = "petr" }, null);
        Assert.Empty(_library.Assign(null, [Id(11), Id(12), Id(13)]));
        Assert.Equal(("petr", (Guid?)null), (_library.Profiles.Find(Id(11))!.Username, _library.Profiles.Find(Id(11))!.Login));
        Assert.Null(_secrets.Load(Id(11)));
        // Tady vlastní heslo platilo už předtím.
        Assert.NotNull(_secrets.Load(Id(12)));
        Assert.Null(_library.Profiles.Find(Id(13))!.Login);
        Assert.NotNull(_secrets.Load(Id(13)));
        Assert.True(_library.Logins.HasPassword(_library.Logins.Find(firm.Id)!));
    }

    // Duplikování

    [Fact]
    public void ACopyGetsAFreeName()
    {
        var original = AddProfile(1, "Mac", order: 7) with { IsFavorite = true };
        _library.Profiles.Save(original);
        var copy = _library.CopyOf(original);
        Assert.Equal(("Mac – kopie", false, (long?)null), (copy.Name, copy.IsFavorite, copy.Order));
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Single(_library.Profiles.Profiles);
        _library.SaveCopy(copy, original.Id);
        Assert.Equal("Mac – kopie 2", _library.CopyOf(original).Name);
        Assert.Equal("Mac – kopie 2", _library.CopyOf(copy).Name);
        _library.SaveCopy(_library.CopyOf(copy), copy.Id);
        Assert.Equal("Mac – kopie 3", _library.CopyOf(original).Name);
        Assert.Equal("Mac – kopie 3", _library.CopyOf(_library.Profiles.Profiles.Single(profile => profile.Name == "Mac – kopie 2")).Name);
        // Bez názvu podle adresy a dlouhý název se zkrátí, aby šel exportovat.
        Assert.Equal("pc – kopie", _library.CopyOf(original with { Name = "" }).Name);
        Assert.Equal("Mac – kopie pro Evu – kopie", _library.CopyOf(original with { Name = "Mac – kopie pro Evu" }).Name);
        Assert.Equal(new string('a', 492) + " – kopie", _library.CopyOf(original with { Name = new('a', 500) }).Name);
    }

    [Fact]
    public void ACopyStandsRightAfterTheOriginal()
    {
        AddFolder(1, "A");
        AddProfile(11, "Alfa", 1); var original = AddProfile(12, "Beta", 1); AddProfile(13, "Gama", 1);
        _library.SaveCopy(_library.CopyOf(original) with { Name = "Žeta" }, original.Id);
        Assert.Equal(["Alfa", "Beta", "Žeta", "Gama"], Names(1));
        _library.SaveCopy(_library.CopyOf(original) with { Name = "Jinde", Folder = null }, original.Id);
        Assert.Equal(["Jinde"], Names());
        Assert.Equal(["Alfa", "Beta", "Žeta", "Gama"], Names(1));
    }

    [Theory]
    [InlineData("pc", "jana", true)]
    [InlineData("PC", "jana", true)]
    [InlineData("jiny", "jana", false)]
    [InlineData("pc", "petr", false)]
    public void ACopyGetsThePasswordOnlyForTheSameServerAndAccount(string host, string username, bool isCopied)
    {
        var original = AddProfile(1, "PC");
        _secrets.Save(Id(1), new("jana", "tajné", "pc:3389"));
        var copy = _library.CopyOf(original) with { Host = host, Username = username };
        _library.SaveCopy(copy, original.Id);
        Assert.Equal(isCopied ? "tajné" : null, _secrets.Load(copy.Id)?.Password);
        Assert.Equal("tajné", _secrets.Load(Id(1))!.Password);
    }

    [Fact]
    public void ACopyWithASharedLoginNeedsNoPasswordOfItsOwn()
    {
        var login = AddLogin(50, "Firma", "jana", "společné");
        var original = AddProfile(1, "PC", login: login.Id);
        _secrets.Save(Id(1), new("jana", "staré", "pc:3389"));
        var copy = _library.CopyOf(original);
        _library.SaveCopy(copy, original.Id);
        Assert.Null(_secrets.Load(copy.Id));
        Assert.Equal(login.Id, _library.Profiles.Find(copy.Id)!.Login);
    }

    // Přístupové údaje

    [Fact]
    public void ASharedLoginDecidesTheAccount()
    {
        var login = AddLogin(50, "Firma", "FIRMA\\jana", "tajné");
        var profile = AddProfile(1, "PC", username: "", login: login.Id);
        // Jméno se opíše, aby ho připojení mělo, i kdyby údaje zmizely.
        Assert.Equal("FIRMA\\jana", profile.Username);
        _library.Logins.Save(login with { Username = "petr", SshLogin = new SshLoginMethod.DeviceKey() }, null);
        Assert.Equal("FIRMA\\jana", _library.Profiles.Find(Id(1))!.Username);
        Assert.Equal(("petr", new SshLoginMethod.DeviceKey()), (_library.Logins.Resolve(profile).Username, _library.Logins.Resolve(profile).SshLogin));
        Assert.Equal(profile with { Login = Id(99) }, _library.Logins.Resolve(profile with { Login = Id(99) }));
        Assert.Contains("\"schema\": 2", File.ReadAllText(Path.Combine(_directory, "Profiles", $"{Id(1)}.json")));
    }

    [Fact]
    public void ThePasswordBelongsToTheAccount()
    {
        var login = AddLogin(50, "Firma", "jana", "tajné");
        string? Password() => _library.Logins.Password(_library.Logins.Find(login.Id)!);
        Assert.Equal("tajné", Password());
        // V okně s polem pro heslo zůstane i s jiným jménem.
        _library.Logins.Save(login with { Username = "petr" }, null);
        Assert.Equal(new("petr", "tajné", ""), _secrets.Load(login.Id, SecretKind.Login));
        _library.Logins.Save(login with { Name = "Jiný název", Username = "petr" });
        Assert.Equal("tajné", Password());
        // Odjinud ne.
        _library.Logins.Save(login with { Username = "eva" });
        Assert.Null(Password());
        Assert.Null(_secrets.Load(login.Id, SecretKind.Login));
        _library.Logins.Save(login, "nové");
        Assert.True(_library.Logins.HasPassword(login));
        _library.Logins.Save(login, "");
        Assert.False(_library.Logins.HasPassword(login));
        // Heslo jiného účtu nebo s cizím serverem se nepoužije, ani když ve Správci přihlašovacích údajů je.
        _secrets.Save(login.Id, new("petr", "cizí", ""), SecretKind.Login);
        Assert.Null(Password());
        _secrets.Save(login.Id, new("jana", "cizí", "pc:3389"), SecretKind.Login);
        Assert.Null(Password());
    }

    /// <summary>Číslo si vybírá cizí soubor, takže stejné u připojení a u údajů nesmí znamenat společné heslo.</summary>
    [Fact]
    public void AConnectionAndALoginWithTheSameIdShareNothing()
    {
        AddProfile(1, "PC");
        _secrets.Save(Id(1), new("jana", "k počítači", "pc:3389"));
        var login = AddLogin(1, "Firma", "jana");
        Assert.False(_library.Logins.HasPassword(login));
        _library.Logins.Save(login, "společné");
        Assert.Equal("k počítači", _secrets.Load(Id(1))!.Password);
        _library.Delete(login);
        Assert.Equal("k počítači", _secrets.Load(Id(1))!.Password);
    }

    [Fact]
    public void ANewLoginNeverInheritsAForgottenPassword()
    {
        _secrets.Save(Id(50), new("jana", "po smazaných", ""), SecretKind.Login);
        AddLogin(50, "Firma", "jana");
        Assert.Null(_secrets.Load(Id(50), SecretKind.Login));
        _secrets.Save(Id(51), new("jana", "po smazaných", ""), SecretKind.Login);
        _library.Logins.Save(new() { Id = Id(51), Name = "Firma", Username = "jana" });
        Assert.Null(_secrets.Load(Id(51), SecretKind.Login));
    }

    [Fact]
    public void AFailedWriteKeepsTheOldPassword()
    {
        if (OperatingSystem.IsWindows()) return;
        var login = AddLogin(50, "Firma", "jana", "staré");
        var directory = Path.Combine(_directory, "Logins");
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { Assert.ThrowsAny<UnauthorizedAccessException>(() => _library.Logins.Save(login with { Username = "petr" }, "nové")); }
        finally { File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.Equal(new("jana", "staré", ""), _secrets.Load(login.Id, SecretKind.Login));
    }

    [Fact]
    public void DeletingALoginLeavesTheAccountAndNoPassword()
    {
        var login = AddLogin(50, "Firma", "jana", "tajné");
        AddProfile(1, "PC", login: login.Id);
        AddProfile(2, "Jiné");
        _library.Tunnels.Save(new() { Id = Id(60), Name = "Brána", Host = "brana", Login = login.Id });
        _secrets.Save(Id(1), new("jana", "z doby předtím", "pc:3389"));
        _secrets.Save(Id(2), new("jana", "jiné", "pc:3389"));
        _library.Logins.Save(login with { Username = "petr" }, null);
        var users = _library.UsersOf(login);
        Assert.Equal((1, 1), (users.Profiles.Count, users.Tunnels.Count));
        _library.Delete(login);
        Assert.Equal(("petr", (Guid?)null), (_library.Profiles.Find(Id(1))!.Username, _library.Profiles.Find(Id(1))!.Login));
        Assert.Equal(("petr", (Guid?)null), (_library.Tunnels.Find(Id(60))!.Username, _library.Tunnels.Find(Id(60))!.Login));
        Assert.Null(_secrets.Load(Id(1)));
        Assert.Null(_secrets.Load(login.Id, SecretKind.Login));
        Assert.NotNull(_secrets.Load(Id(2)));
        Assert.Empty(new Library(_directory, _secrets, _keys).Logins.Logins);
        Assert.Contains("\"schema\": 1", File.ReadAllText(Path.Combine(_directory, "Profiles", $"{Id(1)}.json")));
    }

    [Fact]
    public void DeletingAKeyReachesEveryoneWhoUsesIt()
    {
        var key = new SshKeyInfo(Id(70), "Klíč", "ssh-ed25519", [1], false);
        _keys.Save(new(key, [1], null));
        var method = new SshLoginMethod.ImportedKey(key.Id);
        _library.Profiles.Save(AddProfile(1, "Server", kind: ProfileKind.Ssh) with { SshLogin = method });
        _library.Logins.Save(AddLogin(50, "Firma", "jana", "tajné") with { SshLogin = method });
        _library.Tunnels.Save(new() { Id = Id(60), Name = "Brána", Host = "brana", Username = "a", SshLogin = method });
        Assert.Equal((1, 1, 1), _library.UsersOf(key) is var users ? (users.Profiles.Count, users.Tunnels.Count, users.Logins.Count) : default);
        _library.Delete(key);
        Assert.True(_library.UsersOf(key).IsEmpty);
        Assert.Empty(_keys.List());
        Assert.True(_library.Logins.HasPassword(_library.Logins.Find(Id(50))!));
    }

    // Převzetí z připojení

    [Fact]
    public void TakesOverEqualLoginsAsOne()
    {
        AddProfile(1, "PC 1"); AddProfile(2, "PC 2"); AddProfile(3, "PC 3"); AddProfile(4, "Bez hesla"); AddProfile(5, "Bez účtu", username: "");
        var server = AddProfile(6, "Server", kind: ProfileKind.Ssh) with { SshLogin = new SshLoginMethod.DeviceKey() };
        _library.Profiles.Save(server);
        foreach (var (number, password) in new[] { (1, "stejné"), (2, "stejné"), (3, "jiné"), (5, "stejné") }) _secrets.Save(Id(number), new("jana", password, "pc:3389"));
        // Heslo k jinému serveru se nepřevezme.
        _secrets.Save(Id(4), new("jana", "cizí", "jiny:3389"));

        var proposals = _library.ProposeLogins();
        Assert.Equal([[Id(5), Id(1), Id(2)], [Id(3)], [Id(6)]], proposals.Select(proposal => proposal.Profiles.Select(profile => profile.Id).ToArray()));
        Assert.Equal(["jana – Bez účtu", "jana – PC 3", "jana – Server"], proposals.Select(proposal => proposal.Name));
        Assert.Equal([true, true, false], proposals.Select(proposal => proposal.HasPassword));
        Assert.DoesNotContain("stejné", string.Join(' ', proposals));
        Assert.Empty(_library.Logins.Logins);

        var result = _library.Take([proposals[0] with { Name = "Firma" }, proposals[2]]);
        Assert.Equal((2, 4), (result.Logins, result.Profiles));
        Assert.Empty(result.Failures);
        var firm = _library.Logins.Logins.Single(login => login.Name == "Firma");
        Assert.Equal("stejné", _library.Logins.Password(firm));
        foreach (var number in new[] { 1, 2, 5 })
        {
            Assert.Equal((firm.Id, "jana"), (_library.Profiles.Find(Id(number))!.Login, _library.Profiles.Find(Id(number))!.Username));
            Assert.Null(_secrets.Load(Id(number)));
        }
        Assert.Equal(new SshLoginMethod.DeviceKey(), _library.Logins.Resolve(_library.Profiles.Find(Id(6))!).SshLogin);
        Assert.Equal("jiné", _secrets.Load(Id(3))!.Password);
        Assert.Equal([Id(3)], Assert.Single(_library.ProposeLogins()).Profiles.Select(profile => profile.Id));

        // Další připojení se stejným účtem se přidá ke stávajícím údajům.
        AddProfile(7, "PC 7");
        _secrets.Save(Id(7), new("jana", "stejné", "pc:3389"));
        var next = _library.ProposeLogins().Single(proposal => proposal.Existing is not null);
        Assert.Equal((firm, "Firma"), (next.Existing, next.Name));
        Assert.Equal((0, 1), _library.Take([next]) is var again ? (again.Logins, again.Profiles) : default);
        Assert.Equal(firm.Id, _library.Profiles.Find(Id(7))!.Login);
    }

    /// <summary>Mezi přehledem a potvrzením se heslo změnilo. Takové připojení zůstane, jak je.</summary>
    [Fact]
    public void TakesOnlyWhatIsStillTrue()
    {
        AddProfile(1, "PC 1"); AddProfile(2, "PC 2");
        foreach (var number in new[] { 1, 2 }) _secrets.Save(Id(number), new("jana", "stejné", "pc:3389"));
        var proposals = _library.ProposeLogins();
        _secrets.Save(Id(2), new("jana", "změněné", "pc:3389"));
        Assert.Equal((1, 1), _library.Take(proposals) is var result ? (result.Logins, result.Profiles) : default);
        Assert.Null(_library.Profiles.Find(Id(2))!.Login);
        Assert.Equal("změněné", _secrets.Load(Id(2))!.Password);
    }

    // Soubory

    [Fact]
    public void LoginsAndTunnelsKeepWhatTheyDoNotKnow()
    {
        Put("Logins", 50, """{"schema":1,"id":"00000000-0000-4000-8000-000000000050","name":"Firma","username":"jana","budouci":[1]}""");
        Put("Tunnels", 60, """{"schema":1,"id":"00000000-0000-4000-8000-000000000060","name":"Brána","host":"brana","port":2222,"username":"","login":"00000000-0000-4000-8000-000000000050","budouci":[1]}""");
        Put("Logins", 51, """{"schema":2,"id":"00000000-0000-4000-8000-000000000051"}""");
        Put("Logins", 52, """{"schema":1,"id":"00000000-0000-4000-8000-000000000052","name":"Bez účtu","username":""}""");
        Put("Tunnels", 61, """{"schema":1,"id":"00000000-0000-4000-8000-000000000061","name":"Bez účtu","host":"brana","port":22,"username":""}""");
        var library = new Library(_directory, _secrets, _keys);
        Assert.Equal(3, library.UnreadableFiles.Count);
        Assert.Equal(1, library.NewerItems);
        Assert.Equal([$"{Id(52)}.json", $"{Id(61)}.json"], library.DamagedFiles);
        library.Logins.Save(library.Logins.Find(Id(50))! with { Name = "Jinak", SshLogin = new SshLoginMethod.ImportedKey(Id(7)) });
        library.Tunnels.Save(library.Tunnels.Find(Id(60))! with { Name = "Jinak" });
        foreach (var (folder, number) in new[] { ("Logins", 50), ("Tunnels", 60) }) Assert.Contains("budouci", File.ReadAllText(Path.Combine(_directory, folder, $"{Id(number)}.json")));
        Assert.Equal(library.Tunnels.Find(Id(60)), new Library(_directory, _secrets, _keys).Tunnels.Find(Id(60)));
        Assert.Equal(library.Logins.Find(Id(50)), new Library(_directory, _secrets, _keys).Logins.Find(Id(50)));

        void Put(string folder, int number, string content)
        {
            Directory.CreateDirectory(Path.Combine(_directory, folder));
            File.WriteAllText(Path.Combine(_directory, folder, $"{Id(number)}.json"), content);
        }
    }

    [Theory]
    [InlineData("\"favorite\":true,\"order\":5", true, 5L)]
    [InlineData("\"favorite\":false,\"order\":0", false, 0L)]
    [InlineData("\"favorite\":\"true\",\"order\":9007199254740991", false, 9007199254740991L)]
    [InlineData("\"favorite\":1,\"order\":9007199254740992", false, null)]
    [InlineData("\"order\":-1", false, null)]
    [InlineData("\"order\":1.5", false, null)]
    [InlineData("\"order\":\"5\"", false, null)]
    [InlineData("\"order\":1e999", false, null)]
    [InlineData("\"order\":null,\"favorite\":null", false, null)]
    public void AStrangeOrderOrFavoriteDoesNotLoseTheConnection(string fields, bool isFavorite, long? order)
    {
        var json = $$"""{"schema":1,"id":"00000000-0000-4000-8000-000000000001","kind":"windows","name":"PC","host":"pc","port":3389,"username":"","pictureMode":"standard","sharesClipboard":true,{{fields}}}""";
        var profile = ProfileFile.Decode(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.Equal((isFavorite, order), (profile.IsFavorite, profile.Order));
        var written = JsonNode.Parse(ProfileFile.Encode(profile, System.Text.Encoding.UTF8.GetBytes(json)))!.AsObject();
        Assert.Equal((isFavorite, order is not null, 1), (written.ContainsKey("favorite"), written.ContainsKey("order"), (int)written["schema"]!));
    }

    [Fact]
    public void FavoritesComeFromEveryFolderByName()
    {
        AddFolder(1, "A");
        AddProfile(11, "Mac 10", 1, 1); AddProfile(12, "Mac 2", order: 9); AddProfile(13, "Alfa");
        foreach (var number in new[] { 11, 12 }) _library.Profiles.Save(_library.Profiles.Find(Id(number))! with { IsFavorite = true });
        Assert.Equal(["Mac 2", "Mac 10"], _library.Tree.Favorites.Select(profile => profile.Name));
    }
}
