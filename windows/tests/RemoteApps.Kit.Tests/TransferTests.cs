using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit.Tests;

public sealed class TransferTests : IDisposable
{
    private const string Password = "dlouhé heslo";

    /// <summary>Jeden počítač se vším, co se exportuje.</summary>
    private sealed class Computer : IDisposable
    {
        public readonly string Directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");
        public readonly InMemorySecretStore Secrets = new();
        public readonly InMemorySshKeyStore Keys = new();
        public readonly Library Library;
        public ProfileStore Profiles => Library.Profiles;
        public FolderStore Folders => Library.Folders;
        public LoginStore Logins => Library.Logins;
        public TunnelStore Tunnels => Library.Tunnels;

        public Computer() => Library = new(Directory, Secrets, Keys);
        public void Dispose() { if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true); }

        public Task<ImportPlan> Open(ExportFile file, string password) => ImportPlan.OpenAsync(file, password, Accept, Library);

        public ImportPlan Open(JsonObject content, ISecretStore? secrets = null, ISshKeyStore? keys = null)
        {
            var read = Read(content);
            var library = secrets is null && keys is null ? Library : new Library(Directory, secrets ?? Secrets, keys ?? Keys);
            return new(read, [.. read.Keys.Select(key => (key.Id, Accept(key)!)).Where(key => key.Item2 is not null)], library);
        }

        public (byte[] Content, List<string> Missing) Write(bool includesSecrets = true) => ExportContent.Write(Library, includesSecrets);
    }

    /// <summary>Kontrola klíčů je v RemoteApps.Ssh a má vlastní testy.</summary>
    private static StoredSshKey? Accept(ExportedKey key) =>
        key.Name == "odmítnout" ? null : new(new(key.Id, key.Name, key.Algorithm, key.PublicKey, false), [.. key.File], key.Passphrase);

    private static ExportContent Read(JsonNode content) => ExportContent.Read(Encoding.UTF8.GetBytes(content.ToJsonString()));

    private readonly Computer _here = new(), _there = new();

    public void Dispose() { _here.Dispose(); _there.Dispose(); }

    private static Guid Id(int number) => new($"00000000-0000-4000-8000-{number:D12}");

    private static JsonObject Content(params JsonNode[] profiles) => new()
    {
        ["schema"] = 1, ["folders"] = new JsonArray(), ["profiles"] = new JsonArray(profiles), ["credentials"] = new JsonArray(), ["keys"] = new JsonArray(),
    };

    private static JsonObject Profile(int number, string kind = "windows", string host = "pc", string username = "", int port = 3389) => new()
    {
        ["schema"] = 1, ["id"] = Id(number).ToString().ToUpperInvariant(), ["kind"] = kind, ["name"] = $"Připojení {number}", ["host"] = host, ["port"] = port,
        ["username"] = username, ["pictureMode"] = "standard", ["sharesClipboard"] = true,
    };

    private static JsonObject FolderItem(int number, string name = "Složka") => new() { ["schema"] = 1, ["id"] = Id(number), ["name"] = name, ["icon"] = "home", ["color"] = "red" };

    private static JsonObject Login(int profile, string server, string username = "jana", string kind = "screenSharing", string password = "nové") => new()
    {
        ["profile"] = Id(profile), ["kind"] = kind, ["username"] = username, ["password"] = password, ["server"] = server,
    };

    private static JsonObject Key(int number, byte publicKey, string name = "Klíč") => new()
    {
        ["id"] = Id(number), ["name"] = name, ["algorithm"] = "ssh-ed25519", ["publicKey"] = Convert.ToBase64String([publicKey]), ["asksForPassphrase"] = false,
        ["file"] = Convert.ToBase64String([publicKey, 9]),
    };

    private static JsonObject LoginItem(int number, string username = "jana", string name = "Údaje") =>
        new() { ["schema"] = 1, ["id"] = Id(number), ["name"] = name, ["username"] = username };

    private static JsonObject TunnelItem(int number, string host = "brana", string username = "skok") =>
        new() { ["schema"] = 1, ["id"] = Id(number), ["name"] = "Tunel", ["host"] = host, ["port"] = 22, ["username"] = username };

    private static JsonObject Linked(JsonObject item, int login) => With(With(item, "login", $"{Id(login)}"), "schema", item.ContainsKey("kind") ? 2 : 1);

    private static ExportProblem Problem(Action action) => Assert.Throws<ExportException>(action).Problem;

    // Soubor od nezávislého nástroje

    [Fact]
    public async Task ReadsTheSharedFixture()
    {
        var plan = await _here.Open(ExportFile.ReadFile(Fixture.Sample), Fixture.Password);
        Assert.Equal(6, plan.New.Count);
        Assert.Empty(plan.Existing);
        var preview = plan.Preview(overwrite: false);
        Assert.Equal((2, 2, 4, 0), (preview.Folders, preview.Keys, preview.Passwords, preview.WithoutKey));
        Assert.Equal(new Dictionary<ImportSkip, int> { [ImportSkip.TunnelPassword] = 1, [ImportSkip.ForeignPassword] = 1 }, preview.Skipped);

        var result = plan.Apply(overwrite: false);
        Assert.Equal((6, 0, 0, 2, 2, 4, 0), (result.Added, result.Overwritten, result.Kept, result.Folders, result.Keys, result.Passwords, result.WithoutKey));
        Assert.Empty(result.Failures);

        Assert.Equal(["Domácí síť", "Servery"], _here.Folders.Folders.Select(folder => folder.Name));
        Assert.Equal(("ikona-z-budoucna", "barva-z-budoucna"), (_here.Folders.Folders[1].Icon, _here.Folders.Folders[1].Color));
        Assert.Equal(new()
        {
            Id = Id(1), Name = "Mac ve sklepě", Host = "Mac.local", Port = 5900, Username = "jiří", Folder = Id(101), PictureMode = PictureMode.HighPerformance,
        }, _here.Profiles.Find(Id(1)));
        Assert.Equal(new()
        {
            Id = Id(2), Kind = ProfileKind.Windows, Name = "Účetní PC", Host = "192.0.2.20", Port = 3390, Username = @"FIRMA\jana", Folder = Id(101),
            Keyboard = KeyMapping.Swapped, UsesFullResolution = true,
        }, _here.Profiles.Find(Id(2)));
        Assert.Equal(new SshLoginMethod.ImportedKey(Id(201)), _here.Profiles.Find(Id(3))!.SshLogin);
        Assert.Equal(new("brana.example", 22, "tunel"), _here.Profiles.Find(Id(5))!.Tunnel);
        Assert.Equal(Id(199), _here.Profiles.Find(Id(5))!.Folder);
        Assert.Equal(new SshLoginMethod.DeviceKey(), _here.Profiles.Find(Id(6))!.SshLogin);

        Assert.Equal(new("jiří", "héslo k Macu ✓", "mac.local:5900"), _here.Secrets.Load(Id(1)));
        Assert.Equal(new(@"FIRMA\jana", "heslo k Windows", "192.0.2.20:3390"), _here.Secrets.Load(Id(2)));
        Assert.Equal(new("tester", "heslo k SSH", "server.example:2222"), _here.Secrets.Load(Id(3)));
        // Heslo cizího serveru se nesmí uložit a heslo k tunelu se nesmí vydávat za heslo k Macu.
        Assert.Null(_here.Secrets.Load(Id(4)));
        Assert.Equal("heslo přes tunel", _here.Secrets.Load(Id(5))!.Password);
        Assert.Null(_here.Secrets.Load(Id(6)));
        Assert.Equal("heslo ke klíči", _here.Keys.Load(Id(202))!.Passphrase);
    }

    /// <summary>Vnořené složky, přístupové údaje a tunely. Šest starších připojení je v něm beze změny.</summary>
    [Fact]
    public async Task ReadsTheSharedFixtureWithLoginsAndTunnels()
    {
        var plan = await _here.Open(ExportFile.ReadFile(Fixture.Sample2), Fixture.Password);
        var preview = plan.Preview(overwrite: false);
        Assert.Equal((13, 11, 4, 2, 2, 7, 0, 1), (plan.New.Count, preview.Folders, preview.Logins, preview.Tunnels, preview.Keys, preview.Passwords, preview.WithoutKey, preview.WithoutLogin));
        Assert.Equal(new Dictionary<ImportSkip, int> { [ImportSkip.TunnelPassword] = 3, [ImportSkip.ForeignPassword] = 2 }, preview.Skipped);
        var result = plan.Apply(overwrite: false);
        Assert.Equal((13, 11, 4, 2, 2, 7, 0, 1), (result.Added, result.Folders, result.Logins, result.Tunnels, result.Keys, result.Passwords, result.WithoutKey, result.WithoutLogin));
        Assert.Empty(result.Failures);

        var tree = _here.Library.Tree;
        Assert.Equal([Id(108), Id(101), Id(110), Id(111), Id(102)], tree.Folders.Select(node => node.Folder.Id));
        Assert.Equal([Id(104), Id(103), Id(105)], tree.Find(Id(102))!.Folders.Select(node => node.Folder.Id));
        Assert.Equal((4, Id(106)), (tree.Find(Id(107))!.Level, tree.Find(Id(107))!.Parent));
        Assert.Equal((2, Id(108)), (tree.Find(Id(109))!.Level, tree.Find(Id(109))!.Parent));
        Assert.Equal([Id(8), Id(7)], tree.ProfilesIn(Id(107)).Select(profile => profile.Id));
        Assert.Equal([Id(7), Id(9)], tree.Favorites.Select(profile => profile.Id));
        Assert.Equal(Id(12), tree.Profiles[0].Id);

        ConnectionProfile Imported(int number) => _here.Profiles.Find(Id(number))!;
        Assert.Equal((Id(301), 2048L, true), (Imported(7).Login!.Value, Imported(7).Order!.Value, Imported(7).IsFavorite));
        Assert.Equal((Id(303), Id(401)), (Imported(9).Login, Imported(9).SshTunnel));
        Assert.Equal(Id(499), Imported(10).SshTunnel);
        Assert.Equal(((Guid?)null, "petr"), (Imported(11).Login, Imported(11).Username));
        Assert.Equal(new("", 22, "eva"), Imported(12).Tunnel);
        foreach (var number in new[] { 5, 9, 10, 12, 13 }) Assert.NotNull(Texts.Limitation(Imported(number)));
        Assert.Equal(("tester", new SshLoginMethod.ImportedKey(Id(201))), (_here.Logins.Resolve(Imported(8)).Username, _here.Logins.Resolve(Imported(8)).SshLogin));
        Assert.Equal(new() { Id = Id(401), Name = "Brána domů", Host = "brana2.example", Username = "tester", Login = Id(302) }, _here.Tunnels.Find(Id(401)));
        Assert.Equal(new("FIRMA\\jana", "společné heslo ž", ""), _here.Secrets.Load(Id(301), SecretKind.Login));
        Assert.Equal("heslo Evy", _here.Secrets.Load(Id(303), SecretKind.Login)!.Password);
        foreach (var number in new[] { 302, 304 }) Assert.Null(_here.Secrets.Load(Id(number), SecretKind.Login));
        Assert.Equal("vlastní heslo", _here.Secrets.Load(Id(11))!.Password);
        Assert.Null(_here.Secrets.Load(Id(402)));

        // Druhý import téhož souboru se na tytéž údaje napojí, protože zná jejich heslo; údaje bez hesla drží stejný server.
        var again = (await _here.Open(ExportFile.ReadFile(Fixture.Sample2), Fixture.Password)).Apply(overwrite: true);
        Assert.Equal((0, 13, 1), (again.Added, again.Overwritten, again.WithoutLogin));
        Assert.Equal((Id(301), Id(302), Id(303)), (Imported(7).Login, Imported(8).Login, Imported(9).Login));
    }

    [Fact]
    public async Task ReadsTheSharedFixtureWithLinksAndLooks()
    {
        var plan = await _here.Open(ExportFile.ReadFile(Fixture.Sample3), Fixture.Password);
        var preview = plan.Preview(overwrite: false);
        Assert.Equal((8, 1, 1, 1, 0, 2, 2), (plan.New.Count, preview.Folders, preview.Logins, preview.Tunnels, preview.Keys, preview.Passwords, preview.Checked));
        // Dva neplatné odkazy, neznámý druh připojení a hesla, novější připojení a heslo k odkazu.
        Assert.Equal(new Dictionary<ImportSkip, int> { [ImportSkip.Invalid] = 2, [ImportSkip.UnknownKind] = 2, [ImportSkip.NewerVersion] = 1, [ImportSkip.ForeignPassword] = 1 }, preview.Skipped);
        var result = plan.Apply(overwrite: false);
        Assert.Empty(result.Failures);
        Assert.Equal((8, 1, 1, 1, 2, 2), (result.Added, result.Folders, result.Logins, result.Tunnels, result.Passwords, result.Checked));

        ConnectionProfile Imported(int number) => _here.Profiles.Find(Id(number))!;
        Assert.Equal(("https://nas.example.com:5001/web?a=b#c", "http://192.0.2.50/"), (Imported(21).Url, Imported(22).Url));
        Assert.Equal((Id(121), true, 1024L), (Imported(21).Folder, Imported(21).IsFavorite, Imported(21).Order));
        // Z odkazu platí jen adresa.
        Assert.Equal(new ConnectionProfile { Id = Id(22), Kind = ProfileKind.Web, Url = "http://192.0.2.50/", Host = "192.0.2.50", Port = 80, SharesClipboard = false }, Imported(22));
        Assert.Equal(("prace_2-b", null, null), (Imported(25).Tmux, Imported(26).Tmux, Imported(27).Tmux));
        Assert.Equal((ProfileKind.Windows, null), (Imported(27).Kind, Imported(27).Url));
        Assert.Equal((Id(421), Id(321)), (Imported(30).SshTunnel, Imported(31).Login));
        Assert.Equal(("heslo k serveru", null), (_here.Secrets.Load(Id(25))!.Password, _here.Secrets.Load(Id(21))));
        Assert.Equal("společné heslo", _here.Secrets.Load(Id(321), SecretKind.Login)!.Password);
        Assert.Equal(("laptop", "purple"), (Imported(30).KnownIcon!.Name, Imported(30).KnownColor!.Name));
        Assert.Equal(("server", "teal", false), (Imported(31).Icon, Imported(31).Color, Imported(31).SkipsServerCheck));
        // Jméno z budoucna zůstane, ale ukáže se vzhled podle druhu.
        Assert.Equal(("ikona-z-budoucna", null, "barva-z-budoucna", null, false),
            (Imported(32).Icon, Imported(32).KnownIcon, Imported(32).Color, Imported(32).KnownColor, Imported(32).SkipsServerCheck));

        // Pole, která tahle verze nezná, se ze souboru nepřebírají.
        var files = Directory.GetFiles(_here.Directory, "*.json", SearchOption.AllDirectories);
        Assert.Equal(11, files.Length);
        Assert.All(files, file => Assert.DoesNotMatch("poleZBudoucna|skipsServerCheck", File.ReadAllText(file)));

        // Tam a zpátky se nic neztratí.
        var (data, missing) = await ExportContent.ExportAsync(_here.Library, includesSecrets: true, Password);
        Assert.Empty(missing);
        var again = await _there.Open(ExportFile.Parse(data), Password);
        Assert.Empty(again.Preview(overwrite: false).Skipped);
        Assert.Empty(again.Apply(overwrite: false).Failures);
        Assert.Equal(_here.Profiles.Profiles, _there.Profiles.Profiles);
    }

    /// <summary>Volba neověřovat server se ze souboru nikdy nezapne. Zůstane, jen když ji zdejší připojení má a vede pořád tamtéž.</summary>
    [Theory]
    [InlineData(null, "pc", 3389, true, false, 1)]
    [InlineData(false, "pc", 3389, true, false, 1)]
    [InlineData(true, "PC", 3389, true, true, 0)]
    [InlineData(true, "pc", 3389, false, true, 0)]
    [InlineData(true, "jiny", 3389, true, false, 1)]
    [InlineData(true, "pc", 3390, false, false, 1)]
    [InlineData(null, "pc", 3389, false, false, 0)]
    public void AFileNeverTurnsOffTheServerCheck(bool? here, string host, int port, bool inFile, bool expected, int lost)
    {
        if (here is { } skips) _here.Profiles.Save(new() { Id = Id(1), Kind = ProfileKind.Windows, Name = "Zdejší", Host = "pc", Port = 3389, SkipsServerCheck = skips });
        var item = Profile(1, host: host, port: port);
        if (inFile) item["skipsServerCheck"] = true;
        var plan = _here.Open(Content(item));
        Assert.Equal(lost, plan.Preview(overwrite: true).Checked);
        Assert.Equal(lost, plan.Apply(overwrite: true).Checked);
        Assert.Equal(expected, _here.Profiles.Find(Id(1))!.SkipsServerCheck);
    }

    [Fact]
    public void AnotherKindOnTheSameServerIsCheckedAgain()
    {
        _here.Profiles.Save(new() { Id = Id(1), Kind = ProfileKind.Ssh, Host = "pc", Port = 3389, Username = "jana", SkipsServerCheck = true });
        Assert.Equal(1, _here.Open(Content(Profile(1))).Apply(overwrite: true).Checked);
        Assert.False(_here.Profiles.Find(Id(1))!.SkipsServerCheck);
    }

    [Fact]
    public void TheLookIsExportedAndHasLimits()
    {
        _there.Profiles.Save(new() { Id = Id(1), Kind = ProfileKind.Windows, Host = "pc", Icon = "raketa", Color = "red", SkipsServerCheck = true });
        var content = JsonNode.Parse(_there.Write().Content)!.AsObject();
        Assert.True((bool)content["profiles"]![0]!["skipsServerCheck"]!);
        content["profiles"]!.AsArray().Add(With(Profile(2), "icon", new string('a', 65)));
        content["profiles"]!.AsArray().Add(With(Profile(3), "color", "a\nb"));
        var plan = _here.Open(content);
        Assert.Equal(2, plan.Preview(overwrite: false).Skipped[ImportSkip.Invalid]);
        plan.Apply(overwrite: false);
        var saved = Assert.Single(_here.Profiles.Profiles);
        Assert.Equal(("raketa", "red", false), (saved.Icon, saved.Color, saved.SkipsServerCheck));
    }

    [Fact]
    public async Task ThePasswordIsNormalized()
    {
        var file = ExportFile.ReadFile(Fixture.Sample);
        await _here.Open(file, Fixture.Password.Normalize(NormalizationForm.FormD));
        foreach (var wrong in new[] { "", Fixture.Password + " ", Fixture.Password.ToUpperInvariant(), "\uD800" })
            Assert.Equal(ExportProblem.WrongPassword, (await Assert.ThrowsAsync<ExportException>(() => _here.Open(file, wrong))).Problem);
        Assert.Empty(_here.Profiles.Profiles);
    }

    // Vlastní soubor

    private async Task Fill(string? sample = null)
    {
        (await _there.Open(ExportFile.ReadFile(sample ?? Fixture.Sample), Fixture.Password)).Apply(false);
        // Pole, které tahle verze nezná, se nesmí po cestě ztratit.
        var path = Path.Combine(_there.Directory, "Profiles", $"{Id(1)}.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"schema\": 1", "\"budouci\": [1], \"schema\": 1"));
    }

    [Fact]
    public async Task RoundTrip()
    {
        await Fill(Fixture.Sample2);
        var (data, missing) = await ExportContent.ExportAsync(_there.Library, includesSecrets: true, Password);
        Assert.Empty(missing);
        var text = Encoding.UTF8.GetString(data);
        Assert.DoesNotContain("server.example", text);
        var file = ExportFile.Parse(data);
        Assert.Contains("\"budouci\"", Encoding.UTF8.GetString(file.Decrypt(Password)));
        Assert.Empty((await _here.Open(file, Password)).Apply(overwrite: false).Failures);

        Assert.Equal(_there.Profiles.Profiles, _here.Profiles.Profiles);
        Assert.Equal(_there.Folders.Folders, _here.Folders.Folders);
        Assert.Equal(_there.Logins.Logins, _here.Logins.Logins);
        Assert.Equal(_there.Tunnels.Tunnels, _here.Tunnels.Tunnels);
        foreach (var login in _there.Logins.Logins) Assert.Equal(_there.Secrets.Load(login.Id, SecretKind.Login), _here.Secrets.Load(login.Id, SecretKind.Login));
        foreach (var profile in _there.Profiles.Profiles) Assert.Equal(_there.Secrets.Load(profile.Id), _here.Secrets.Load(profile.Id));
        Assert.Equal(_there.Keys.List().Select(key => key.Name), _here.Keys.List().Select(key => key.Name));

        // Sůl a nonce jsou pokaždé nové.
        var again = JsonNode.Parse((await ExportContent.ExportAsync(_there.Library, true, Password)).File)!;
        var first = JsonNode.Parse(data)!;
        Assert.NotEqual((string)first["kdf"]!["salt"]!, (string)again["kdf"]!["salt"]!);
        Assert.NotEqual((string)first["cipher"]!["nonce"]!, (string)again["cipher"]!["nonce"]!);
    }

    private static string FileOf(Computer computer, string folder, int number) => Path.Combine(computer.Directory, folder, $"{Id(number)}.json");

    /// <summary>Pravidla 2 a 3 z docs/FORMAT.md pro všechny druhy položek: úprava a export neznámé pole zachovají, z cizího souboru se
    /// nepřevezme a stávající položce import její vlastní nechá.</summary>
    [Fact]
    public void UnknownFieldsSurviveEverythingButAnImport()
    {
        (string Folder, int Number)[] items = [("Profiles", 1), ("Profiles", 2), ("Folders", 3), ("Logins", 4), ("Tunnels", 5)];
        void Add(Computer computer, string name)
        {
            foreach (var (folder, number) in items)
            {
                var item = JsonNode.Parse(File.ReadAllText(FileOf(computer, folder, number)))!.AsObject();
                item[name] = new JsonObject { ["b"] = new JsonArray(1, null) };
                File.WriteAllText(FileOf(computer, folder, number), item.ToJsonString());
            }
        }
        string[] With(Computer computer, string name) => [.. items.Where(item => File.ReadAllText(FileOf(computer, item.Folder, item.Number)).Contains($"\"{name}\"")).Select(item => $"{item.Folder} {item.Number}")];
        string[] all = [.. items.Select(item => $"{item.Folder} {item.Number}")];

        _there.Folders.Save(new() { Id = Id(3), Name = "Složka" });
        _there.Logins.Save(new() { Id = Id(4), Name = "Údaje", Username = "jana" }, "společné");
        _there.Tunnels.Save(new() { Id = Id(5), Name = "Tunel", Host = "brana", Username = "skok" });
        _there.Profiles.Save(new() { Id = Id(1), Host = "mac", Username = "jana", Folder = Id(3), Login = Id(4), SshTunnel = Id(5) });
        _there.Profiles.Save(new() { Id = Id(2), Kind = ProfileKind.Web, Url = "https://nas.local/" });
        Add(_there, "budouci");
        _there.Folders.Save(_there.Folders.Find(Id(3))! with { Name = "Složka 2" });
        _there.Logins.Save(_there.Logins.Find(Id(4))! with { Name = "Údaje 2" }, null);
        _there.Tunnels.Save(_there.Tunnels.Find(Id(5))! with { Name = "Tunel 2" });
        foreach (var profile in _there.Profiles.Profiles.ToList()) _there.Profiles.Save(profile with { Name = "Připojení 2" });
        Assert.Equal(all, With(_there, "budouci"));
        var content = JsonNode.Parse(_there.Write().Content)!.AsObject();
        Assert.Equal(items.Length, content.ToJsonString().Split("\"budouci\"").Length - 1);

        Assert.Empty(_here.Open(content.DeepClone().AsObject()).Apply(overwrite: false).Failures);
        Assert.Empty(With(_here, "budouci"));
        Add(_here, "zdejsi");
        Assert.Equal(2, _here.Open(content).Apply(overwrite: true).Overwritten);
        Assert.Empty(With(_here, "budouci"));
        Assert.Equal(all, With(_here, "zdejsi"));
    }

    [Fact]
    public void LinksAndTmuxTravel()
    {
        JsonObject Link(int number, JsonNode? url, string host = "jinam") => With(Profile(number, "web", host, "jana", 22), "url", url);
        var content = Content(
            Link(1, "https://nas.local:5001/"), Link(2, " https://nas.local/ "), Link(3, "nas.local"), Link(4, "https://jana:heslo@nas.local/"), Link(5, "file:///c:/windows"),
            With(Profile(6, "ssh", username: "jana", port: 22), "tmux", "prace"), With(Profile(7, "ssh", username: "jana", port: 22), "tmux", "a; rm -rf ~"),
            With(Profile(8, "ssh", username: "jana", port: 22), "tmux", 5), With(Profile(9), "tmux", "prace"), Linked(Link(10, "https://router.local/"), 50));
        content["logins"] = new JsonArray(LoginItem(50));
        content["credentials"] = new JsonArray(Login(1, "nas.local:5001"), Login(50, "", kind: "login"));
        var plan = _here.Open(content);
        Assert.Equal(new Dictionary<ImportSkip, int> { [ImportSkip.Invalid] = 3, [ImportSkip.ForeignPassword] = 1 }, plan.Preview(false).Skipped);
        Assert.Equal((7, 1), plan.Apply(false) is var result ? (result.Added, result.Passwords) : default);
        ConnectionProfile Imported(int number) => _here.Profiles.Find(Id(number))!;
        Assert.Equal(("nas.local", 5001, "", false), (Imported(1).Host, Imported(1).Port, Imported(1).Username, Imported(1).SharesClipboard));
        Assert.Equal(("https://nas.local/", 443), (Imported(2).Url, Imported(2).Port));
        Assert.Null(Imported(10).Login);
        Assert.Null(_here.Secrets.Load(Id(1)));
        Assert.Equal(["prace", null, null, null], new[] { 6, 7, 8, 9 }.Select(number => Imported(number).Tmux));
        Assert.DoesNotContain("tmux", File.ReadAllText(FileOf(_here, "Profiles", 9)));

        // Vlastní export přečte totéž zpátky.
        _there.Open(JsonNode.Parse(_here.Write().Content)!.AsObject()).Apply(false);
        Assert.Equal(_here.Profiles.Profiles, _there.Profiles.Profiles);
    }

    /// <summary>Záloha bez klíče, o kterém se uživatel nedozví, by vypadala jako úplná.</summary>
    [Fact]
    public async Task AKeyThatCannotBeReadIsReported()
    {
        await Fill();
        var (_, missing) = await ExportContent.ExportAsync(new(_there.Directory, _there.Secrets, new FullKeyStore(_there.Keys)), includesSecrets: true, Password);
        Assert.Equal(["poskozeny.json"], missing);
    }

    [Fact]
    public async Task TheIndependentToolReadsIt()
    {
        await Fill(Fixture.Sample2);
        _there.Folders.Save(new() { Id = Id(120), Name = "Prázdná 🐎" });
        _there.Keys.SaveDeviceKey([.. Enumerable.Repeat((byte)0x5A, 32)]);
        var (data, _) = await ExportContent.ExportAsync(_there.Library, includesSecrets: true, Password);
        // REMOTEAPPS_EXPORT soubor nechá na místě, aby šel vyzkoušet ručně: node testing/export/make.mjs read <soubor> "dlouhé heslo"
        var path = Environment.GetEnvironmentVariable("REMOTEAPPS_EXPORT") ?? Path.Combine(_there.Directory, "vlastni.remoteapps");
        File.WriteAllBytes(path, data);
        var start = new ProcessStartInfo("node", [Fixture.Path("testing", "export", "make.mjs"), "read", path, Password]) { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        Process process;
        try { process = Process.Start(start)!; }
        catch (Win32Exception) { return; }
        using (process)
        {
            var output = JsonNode.Parse(process.StandardOutput.ReadToEnd())!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            int[] Counts(params string[] names) => [.. names.Select(name => output[name]!.AsArray().Count)];
            Assert.Equal([13, 12, 7, 2, 4, 2], Counts("profiles", "folders", "credentials", "keys", "logins", "tunnels"));
            var shared = output["credentials"]!.AsArray().Single(item => (string)item!["profile"]! == JsonFile.Text(Id(301)))!;
            Assert.Equal(("login", "", "(16 znaků)"), ((string)shared["kind"]!, (string)shared["server"]!, (string)shared["password"]!));
            Assert.DoesNotContain("společné heslo", output.ToJsonString());
            Assert.Equal([1, 2], output["profiles"]!.AsArray().Select(item => (int)item!["schema"]!).Distinct().Order());
            Assert.Equal("mac.local:5900", (string)output["credentials"]!.AsArray().Single(item => (string)item!["profile"]! == $"{Id(1)}")!["server"]!);
            // Klíč zařízení počítač neopustí.
            Assert.DoesNotContain(Convert.ToBase64String([.. Enumerable.Repeat((byte)0x5A, 30)]), Encoding.UTF8.GetString(ExportFile.Parse(data).Decrypt(Password)));
        }
    }

    [Fact]
    public async Task WithoutSecrets()
    {
        await Fill();
        var (content, _) = _there.Write(includesSecrets: false);
        var text = Encoding.UTF8.GetString(content);
        Assert.Contains("\"credentials\":[],\"logins\":[],\"tunnels\":[],\"keys\":[]", text);
        Assert.DoesNotContain("heslo", text);
        var plan = _here.Open(JsonNode.Parse(text)!.AsObject());
        Assert.Equal(2, plan.Preview(false).WithoutKey);
        Assert.Equal(2, plan.Apply(false).WithoutKey);
        Assert.Equal(new SshLoginMethod.Password(), _here.Profiles.Find(Id(3))!.SshLogin);
    }

    /// <summary>Heslo, které k připojení už nepatří, by jen prozradilo, čím se uživatel hlásil jinam.</summary>
    [Fact]
    public void ExportSkipsPasswordsForAnotherServer()
    {
        _there.Profiles.Save(new() { Id = Id(1), Host = "mac", Username = "jana" });
        _there.Secrets.Save(Id(1), new("jana", "tajné", "jiny:5900"));
        Assert.DoesNotContain("tajné", Encoding.UTF8.GetString(_there.Write().Content));
        _there.Secrets.Save(Id(1), new("petr", "tajné", "mac:5900"));
        Assert.DoesNotContain("tajné", Encoding.UTF8.GetString(_there.Write().Content));
        _there.Secrets.Save(Id(1), new("jana", "tajné", "mac:5900"));
        Assert.Contains("tajné", Encoding.UTF8.GetString(_there.Write().Content));
        // Účet s háčkem zapsaným jinak je tentýž.
        _there.Profiles.Save(new() { Id = Id(1), Host = "mac", Username = "z\u030Cofie" });
        _there.Secrets.Save(Id(1), new("žofie", "tajné", "mac:5900"));
        Assert.Contains("tajné", Encoding.UTF8.GetString(_there.Write().Content));
    }

    [Fact]
    public void ExportSaysWhatIsMissing()
    {
        Directory.CreateDirectory(Path.Combine(_there.Directory, "Profiles"));
        File.WriteAllText(Path.Combine(_there.Directory, "Profiles", "rozbity.json"), "rozbité");
        _there.Profiles.Reload();
        Assert.Equal(["rozbity.json"], _there.Write().Missing);
    }

    [Theory, InlineData("1234567", false), InlineData("12345678", true), InlineData("🐎🐎🐎🐎", false), InlineData("c\u030Cc\u030Cc\u030Cc\u030C", false), InlineData("        ", true)]
    public void ThePasswordHasToBeLongEnough(string password, bool isEnough)
    {
        Assert.Equal(isEnough, ExportFile.IsLongEnough(password));
        if (!isEnough) Assert.Throws<ArgumentException>(() => ExportFile.Encrypt([1], password));
    }

    [Fact]
    public void AnExportNobodyCouldReadIsRefused() => Assert.Equal(ExportProblem.TooLarge, Problem(() => ExportFile.Encrypt(new byte[13 * 1024 * 1024], Password)));

    /// <summary>Import odmítne celý soubor, takže by uživatel zjistil až při obnově, že zálohu nemá.</summary>
    [Fact]
    public async Task TooManyItemsAreRefusedBeforeTheFileExists()
    {
        void Write(string folder, int number, JsonObject item)
        {
            Directory.CreateDirectory(Path.Combine(_there.Directory, folder));
            File.WriteAllText(Path.Combine(_there.Directory, folder, $"{Id(number)}.json"), item.ToJsonString());
        }
        async Task Refuses(ExportProblem expected, string text, bool includesSecrets)
        {
            var error = await Assert.ThrowsAsync<ExportException>(() => ExportContent.ExportAsync(_there.Library, includesSecrets, Password));
            Assert.Equal(expected, error.Problem);
            Assert.StartsWith($"Do jednoho souboru se vejde nejvýš {text}. ", error.Message);
        }

        for (var number = 1; number <= ExportContent.MostItems; number++)
        {
            Write("Profiles", number, Profile(number));
            Write("Folders", number, FolderItem(number, $"Složka {number}"));
        }
        for (var number = 1; number <= ExportContent.MostKeys; number++) _there.Keys.Save(new(new(Id(number), $"Klíč {number}", "ssh-ed25519", [(byte)number], false), [1], null));
        _there.Profiles.Reload();
        _there.Folders.Reload();
        // Přesně na mezi se vejde všechno a jde to zase přečíst.
        var read = ExportContent.Read(_there.Write().Content);
        Assert.Equal((2000, 2000, 200), (read.Profiles.Count, read.Folders.Count, read.Keys.Count));

        for (var number = 1; number <= ExportContent.MostLogins; number++)
        {
            Write("Logins", number + 4000, LoginItem(number + 4000));
            Write("Tunnels", number + 5000, TunnelItem(number + 5000));
        }
        _there.Logins.Reload();
        _there.Tunnels.Reload();
        read = ExportContent.Read(_there.Write().Content);
        Assert.Equal((500, 500), (read.Logins.Count, read.Tunnels.Count));
        Write("Tunnels", 5501, TunnelItem(5501));
        _there.Tunnels.Reload();
        await Refuses(ExportProblem.TooManyTunnels, "500 SSH tunelů", includesSecrets: false);
        Write("Logins", 4501, LoginItem(4501));
        _there.Logins.Reload();
        await Refuses(ExportProblem.TooManyLogins, "500 přístupových údajů", includesSecrets: false);
        Directory.Delete(Path.Combine(_there.Directory, "Logins"), true);
        Directory.Delete(Path.Combine(_there.Directory, "Tunnels"), true);
        _there.Logins.Reload();
        _there.Tunnels.Reload();

        _there.Keys.Save(new(new(Id(201), "Klíč navíc", "ssh-ed25519", [201, 1], false), [1], null));
        await Refuses(ExportProblem.TooManyKeys, "200 SSH klíčů", includesSecrets: true);
        // Bez tajemství v souboru klíče nejsou, takže nevadí.
        Assert.Empty(ExportContent.Read(_there.Write(includesSecrets: false).Content).Keys);

        Write("Profiles", 2001, Profile(2001));
        _there.Profiles.Reload();
        await Refuses(ExportProblem.TooManyProfiles, "2000 připojení", includesSecrets: false);
        Write("Folders", 2001, FolderItem(2001));
        _there.Folders.Reload();
        await Refuses(ExportProblem.TooManyFolders, "2000 složek", includesSecrets: false);
    }

    // Obálka

    private static byte[] Changed(Action<JsonNode> change)
    {
        var file = JsonNode.Parse(File.ReadAllBytes(Fixture.Sample))!;
        change(file);
        return Encoding.UTF8.GetBytes(file.ToJsonString());
    }

    public static TheoryData<string, ExportProblem, Action<JsonNode>> BadHeaders => new()
    {
        { "jiný formát", ExportProblem.NotAnExport, file => file["format"] = "remoteapps" },
        { "bez formátu", ExportProblem.NotAnExport, file => file.AsObject().Remove("format") },
        { "novější verze", ExportProblem.Newer, file => { file["version"] = 2; file["cipher"] = "úplně jinak"; } },
        { "verze 0", ExportProblem.Unsupported, file => file["version"] = 0 },
        { "verze jako text", ExportProblem.Unsupported, file => file["version"] = "1" },
        { "jiné odvození", ExportProblem.Unsupported, file => file["kdf"]!["name"] = "scrypt" },
        { "málo kol", ExportProblem.Unsupported, file => file["kdf"]!["iterations"] = 99_999 },
        { "moc kol", ExportProblem.Unsupported, file => file["kdf"]!["iterations"] = 5_000_001 },
        { "nesmyslně kol", ExportProblem.Unsupported, file => file["kdf"]!["iterations"] = 1e300 },
        { "záporně kol", ExportProblem.Unsupported, file => file["kdf"]!["iterations"] = -600_000 },
        { "kola nad 32 bitů", ExportProblem.Unsupported, file => file["kdf"]!["iterations"] = (1L << 32) + 600_000 },
        { "krátká sůl", ExportProblem.Unsupported, file => file["kdf"]!["salt"] = Convert.ToBase64String(new byte[15]) },
        { "dlouhá sůl", ExportProblem.Unsupported, file => file["kdf"]!["salt"] = Convert.ToBase64String(new byte[65]) },
        { "sůl není Base64", ExportProblem.Unsupported, file => file["kdf"]!["salt"] = "???" },
        { "bez kdf", ExportProblem.Unsupported, file => file.AsObject().Remove("kdf") },
        { "jiná šifra", ExportProblem.Unsupported, file => file["cipher"]!["name"] = "aes-128-gcm" },
        { "krátká nonce", ExportProblem.Unsupported, file => file["cipher"]!["nonce"] = Convert.ToBase64String(new byte[11]) },
        { "dlouhá nonce", ExportProblem.Unsupported, file => file["cipher"]!["nonce"] = Convert.ToBase64String(new byte[16]) },
        { "bez dat", ExportProblem.Unsupported, file => file["data"] = "" },
        { "data jako číslo", ExportProblem.Unsupported, file => file["data"] = 1 },
        { "jiná kola", ExportProblem.WrongPassword, file => file["kdf"]!["iterations"] = 600_001 },
        { "jiná sůl", ExportProblem.WrongPassword, file => file["kdf"]!["salt"] = Convert.ToBase64String(new byte[16]) },
        { "jiná nonce", ExportProblem.WrongPassword, file => file["cipher"]!["nonce"] = Convert.ToBase64String(new byte[12]) },
        { "první bajt", ExportProblem.WrongPassword, file => file["data"] = Flipped(file, data => 0) },
        { "poslední bajt značky", ExportProblem.WrongPassword, file => file["data"] = Flipped(file, data => data.Length - 1) },
    };

    private static string Flipped(JsonNode file, Func<byte[], int> index)
    {
        var data = Convert.FromBase64String((string)file["data"]!);
        data[index(data)] ^= 1;
        return Convert.ToBase64String(data);
    }

    [Theory, MemberData(nameof(BadHeaders), DisableDiscoveryEnumeration = true)]
    public void EveryChangeOfTheHeaderIsNoticed(string what, ExportProblem expected, Action<JsonNode> change) =>
        Assert.True(expected == Problem(() => ExportFile.Parse(Changed(change)).Decrypt(Fixture.Password)), what);

    [Fact]
    public void TheHeaderIsReadBeforeThePassword()
    {
        foreach (var junk in new[] { "", "[]", "null", "ahoj", "{", """{"format":"remoteapps-export","format":"remoteapps-export"}""" })
            Assert.Equal(ExportProblem.NotAnExport, Problem(() => ExportFile.Parse(Encoding.UTF8.GetBytes(junk))));
        Assert.Equal(ExportProblem.Newer, Problem(() => ExportFile.Parse("""{"format":"remoteapps-export","version":2}"""u8.ToArray())));
        // Neznámá pole nevadí a 64 bajtů soli je ještě v pořádku.
        ExportFile.Parse(Changed(file => { file["poznámka"] = 1; file["kdf"]!["salt"] = Convert.ToBase64String(new byte[64]); }));
    }

    [Fact]
    public void AFileThatIsTooLargeIsNotReadWhole()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var file = File.OpenWrite(path)) file.SetLength(3L << 30);
            Assert.Equal(ExportProblem.TooLarge, Problem(() => ExportFile.ReadFile(path)));
        }
        finally { File.Delete(path); }
    }

    // Obsah

    public static TheoryData<string, Action<JsonObject>> Unreadable => new()
    {
        { "stejná připojení", content => content["profiles"]!.AsArray().Add(Profile(1)) },
        { "stejné složky", content => content["folders"] = new JsonArray(FolderItem(1), FolderItem(1)) },
        { "stejné klíče", content => content["keys"] = new JsonArray(Key(1, 1), Key(1, 2)) },
        { "stejné číslo jinak zapsané", content => content["profiles"]!.AsArray().Add(With(Profile(1), "id", Id(1).ToString())) },
        { "stejné číslo u novější verze", content => content["profiles"]!.AsArray().Add(With(Profile(1), "schema", 3)) },
        { "dvě hesla", content => content["credentials"] = new JsonArray(Login(1, "pc:3389"), Login(1, "pc:3389", password: "jiné")) },
        { "bez profilů", content => content.Remove("profiles") },
        { "bez hesel", content => content.Remove("credentials") },
        { "bez klíčů", content => content.Remove("keys") },
        { "bez složek", content => content.Remove("folders") },
        { "bez verze", content => content.Remove("schema") },
        { "verze 0", content => content["schema"] = 0 },
        { "připojení verze 0", content => content["profiles"]![0]!["schema"] = 0 },
        { "složka verze 0", content => content["folders"] = new JsonArray(With(FolderItem(1), "schema", 0)) },
        { "připojení bez verze", content => content["profiles"]![0]!.AsObject().Remove("schema") },
        { "číslo připojení není text", content => content["profiles"]![0]!["id"] = 7 },
        { "novější připojení bez čísla", content => content["profiles"]!.AsArray().Add(new JsonObject { ["schema"] = 3 }) },
        { "složky jako objekt", content => content["folders"] = new JsonObject() },
        { "číslo místo připojení", content => content["profiles"]!.AsArray().Add(1) },
        { "připojení bez čísla", content => content["profiles"]![0]!.AsObject().Remove("id") },
        { "port nad mez", content => content["profiles"]![0]!["port"] = 70_000 },
        { "jméno jako číslo", content => content["profiles"]![0]!["username"] = 5 },
        { "druh jako číslo", content => content["profiles"]![0]!["kind"] = 5 },
        { "klávesnice jako číslo", content => content["profiles"]![0]!["windowsKeyboard"] = 5 },
        { "složka není UUID", content => content["profiles"]![0]!["folder"] = "domov" },
        { "heslo jako seznam", content => content["credentials"] = new JsonArray(With(Login(1, "pc:3389"), "password", new JsonArray())) },
        { "heslo bez serveru", content => content["credentials"] = new JsonArray(With(Login(1, "pc:3389"), "server", null)) },
        { "klíč není Base64", content => content["keys"] = new JsonArray(With(Key(1, 1), "file", "???")) },
        { "klíč bez údaje o hesle", content => content["keys"] = new JsonArray(With(Key(1, 1), "asksForPassphrase", null)) },
        { "stejné číslo připojení a údajů", content => content["logins"] = new JsonArray(LoginItem(1)) },
        { "stejné číslo připojení a tunelu", content => content["tunnels"] = new JsonArray(TunnelItem(1)) },
        { "stejné údaje", content => content["logins"] = new JsonArray(LoginItem(1), LoginItem(1)) },
        { "stejné tunely", content => content["tunnels"] = new JsonArray(TunnelItem(1), TunnelItem(1)) },
        { "údaje bez účtu", content => content["logins"] = new JsonArray(With(LoginItem(1), "username", null)) },
        { "tunel s portem nad mez", content => content["tunnels"] = new JsonArray(With(TunnelItem(1), "port", 70_000)) },
        { "údaje verze 0", content => content["logins"] = new JsonArray(With(LoginItem(1), "schema", 0)) },
        { "údaje jako objekt", content => content["logins"] = new JsonObject() },
        { "odkaz na údaje není UUID", content => content["profiles"]![0]!["login"] = "firma" },
        { "odkaz na tunel není UUID", content => content["profiles"]![0]!["sshTunnel"] = 1 },
        { "nadřazená složka není UUID", content => content["folders"] = new JsonArray(With(FolderItem(1), "parent", "domov")) },
        { "dvě hesla k údajům", content => content["credentials"] = new JsonArray(Login(1, "", kind: "login"), Login(1, "", kind: "login")) },
        { "moc údajů", content => content["logins"] = new JsonArray([.. Enumerable.Range(1, 501).Select(number => LoginItem(number))]) },
        { "moc tunelů", content => content["tunnels"] = new JsonArray([.. Enumerable.Range(1, 501).Select(number => TunnelItem(number))]) },
        { "moc připojení", content => { for (var number = 2; number <= ExportContent.MostItems + 1; number++) content["profiles"]!.AsArray().Add(Profile(number)); } },
        { "moc klíčů", content => { for (var number = 0; number <= ExportContent.MostKeys; number++) content["keys"]!.AsArray().Add(Key(number, 1)); } },
    };

    private static JsonObject With(JsonObject item, string name, JsonNode? value) { item[name] = value; return item; }

    [Theory, MemberData(nameof(Unreadable), DisableDiscoveryEnumeration = true)]
    public void ARottenItemRefusesTheWholeFile(string what, Action<JsonObject> change)
    {
        var content = Content(Profile(1));
        Read(content);
        change(content);
        Assert.True(ExportProblem.Unreadable == Problem(() => Read(content)), what);
    }

    [Fact]
    public void ContentIsStrictJson()
    {
        foreach (var junk in new[] { "", "null", "[]", """{"schema":1,"schema":1,"folders":[],"profiles":[],"credentials":[],"keys":[]}""", new string('[', 5000) })
            Assert.Equal(ExportProblem.Unreadable, Problem(() => ExportContent.Read(Encoding.UTF8.GetBytes(junk))));
        Assert.Equal(ExportProblem.Newer, Problem(() => Read(new JsonObject { ["schema"] = 2 })));
        Assert.Empty(Read(With(Content(), "budoucí", new JsonArray(1))).Profiles);
    }

    [Fact]
    public void SkipsWhatItCannotUseAndSaysHowMuch()
    {
        var content = Content(
            Profile(1),
            With(With(Profile(2), "schema", 3), "kind", 7), Profile(3, "vnc"),
            Profile(4, host: ""), Profile(5, port: 0), Profile(6, "ssh"),
            Profile(7, host: "pc\nzlo"), Profile(8, host: "pc zlo"), Profile(9, host: "pc\u202Ezlo"), Profile(10, host: new string('a', 256)),
            Profile(11, username: "jana\u0000"), Profile(12, username: new string('a', 257)), With(Profile(13), "name", new string('a', 501)),
            With(Profile(14, "macScreenSharing"), "tunnel", new JsonObject { ["host"] = "a\u0007", ["port"] = 22, ["username"] = "a" }));
        content["folders"] = new JsonArray(FolderItem(1, new string('a', 61)), FolderItem(2, " "), With(FolderItem(3), "schema", 2), FolderItem(4, " Domov\n"));
        content["keys"] = new JsonArray(Key(1, 1, "odmítnout"), With(Key(2, 2), "passphrase", new string('a', 4097)), Key(3, 3));
        content["credentials"] = new JsonArray(Login(1, "pc:3389", kind: "otisk prstu"), Login(1, "pc:3389", kind: "obličej"), Login(99, "pc:3389"), Login(2, "pc:3389"));
        var plan = _here.Open(content);
        Assert.Equal([Id(1)], plan.New.Select(profile => profile.Id));
        var preview = plan.Preview(false);
        Assert.Equal(new Dictionary<ImportSkip, int>
        {
            [ImportSkip.NewerVersion] = 2, [ImportSkip.UnknownKind] = 3, [ImportSkip.Invalid] = 13, [ImportSkip.Key] = 2, [ImportSkip.ForeignPassword] = 1,
        }, preview.Skipped);
        Assert.Equal((1, 1, 0), (preview.Folders, preview.Keys, preview.Passwords));
        plan.Apply(false);
        Assert.Equal("Domov", Assert.Single(_here.Folders.Folders).Name);
        foreach (var skip in Enum.GetValues<ImportSkip>()) Assert.EndsWith(": 3", skip.Text(3));
    }

    [Fact]
    public void ANewerItemMayHaveAnyId()
    {
        JsonNode?[] ids = [7, null, new JsonObject(), new JsonArray(1), true, "není UUID"];
        var content = Content([Profile(1), .. ids.Select(id => new JsonObject { ["schema"] = 3, ["id"] = id?.DeepClone() })]);
        content["folders"] = new JsonArray(new JsonObject { ["schema"] = 3, ["id"] = 7 });
        var read = Read(content);
        Assert.Equal(Id(1), Assert.Single(read.Profiles).Id);
        Assert.Equal(ids.Length + 1, read.Skipped[ImportSkip.NewerVersion]);
    }

    /// <summary>Meze jsou stejné jako v aplikaci pro Apple, i tam, kde má jeden viditelný znak víc bajtů.</summary>
    [Fact]
    public void LimitsCountWhatTheUserSees()
    {
        const string horse = "🐎", accent = "e\u0301";
        static string Many(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
        ConnectionProfile? Only(JsonObject profile) => Read(Content(profile)).Profiles.SingleOrDefault();
        Assert.NotNull(Only(With(Profile(1), "name", Many(horse, 500))));
        Assert.Null(Only(With(Profile(1), "name", Many(horse, 501))));
        Assert.NotNull(Only(Profile(1, host: Many(accent, 255))));
        Assert.Null(Only(Profile(1, host: Many(accent, 256))));
        Assert.NotNull(Only(Profile(1, username: Many(horse, 256))));
        Assert.Null(Only(Profile(1, username: Many(horse, 257))));
        Assert.NotNull(Only(With(Profile(1), "windowsKeyboard", new string('a', 64))));
        Assert.Null(Only(With(Profile(1), "windowsKeyboard", new string('a', 65))));
        // Jediný znak se stovkami háčků už název není.
        Assert.Null(Only(With(Profile(1), "name", "e" + Many("\u0301", 9000))));

        bool Takes(string field, string value)
        {
            var content = Content();
            content["folders"] = new JsonArray(With(FolderItem(1), field, value));
            return Read(content).Folders.Count == 1;
        }
        Assert.True(Takes("name", Many(horse, 60)));
        Assert.False(Takes("name", Many(horse, 61)));
        foreach (var field in new[] { "icon", "color" })
        {
            Assert.True(Takes(field, new string('a', 64)));
            Assert.False(Takes(field, new string('a', 65)));
            Assert.False(Takes(field, "home\n"));
        }
    }

    [Fact]
    public void AnOverlongPasswordHasItsOwnReason()
    {
        var content = Content(Profile(1), Profile(2), Profile(3));
        content["credentials"] = new JsonArray(
            Login(1, "pc:3389", password: new string('a', 4096)), Login(2, "pc:3389", password: new string('a', 4097)), Login(3, "pc:3389", password: new string('ž', 2049)));
        content["keys"] = new JsonArray(With(Key(1, 1), "passphrase", new string('a', 4096)), With(Key(2, 2), "passphrase", new string('a', 4097)));
        var plan = _here.Open(content);
        var preview = plan.Preview(false);
        Assert.Equal((1, 1), (preview.Passwords, preview.Keys));
        Assert.Equal(new Dictionary<ImportSkip, int> { [ImportSkip.LongPassword] = 2, [ImportSkip.Key] = 1 }, preview.Skipped);
        Assert.Equal(1, plan.Apply(false).Passwords);
        Assert.Null(_here.Secrets.Load(Id(2)));
    }

    [Fact]
    public void MorePasswordsOfAnUnknownKindDoNotSpoilTheFile()
    {
        var content = Content(Profile(1));
        content["credentials"] = new JsonArray(Login(1, "pc:3389", kind: "otisk prstu"), Login(1, "pc:3389", kind: "otisk prstu"));
        Assert.Equal(2, _here.Open(content).Preview(false).Skipped[ImportSkip.UnknownKind]);
    }

    /// <summary>Swift bere obě podoby jako tentýž text. Uloží se ta z připojení.</summary>
    [Theory, InlineData(NormalizationForm.FormC, NormalizationForm.FormD), InlineData(NormalizationForm.FormD, NormalizationForm.FormC)]
    public void AnAccountMayBeWrittenBothWays(NormalizationForm inProfile, NormalizationForm inPassword)
    {
        var (account, written) = ("jiří".Normalize(inProfile), "jiří".Normalize(inPassword));
        Assert.NotEqual(account, written);
        var content = Content(Profile(1, username: account));
        content["credentials"] = new JsonArray(Login(1, "pc:3389", written));
        Assert.Equal(1, _here.Open(content).Apply(false).Passwords);
        Assert.Equal(new(account, "nové", "pc:3389"), _here.Secrets.Load(Id(1)));
    }

    [Fact]
    public void TextIsCleanedLikeInTheEditor()
    {
        _here.Open(Content(With(Profile(1, host: " pc ", username: " jana "), "name", "Účetní\u0007\nPC "))).Apply(false);
        Assert.Equal(new() { Id = Id(1), Kind = ProfileKind.Windows, Name = "Účetní  PC", Host = "pc", Port = 3389, Username = "jana" }, Assert.Single(_here.Profiles.Profiles));
    }

    /// <summary>Stejné výsledky jako v aplikaci pro Apple: účet v připojení se ořízne, u hesla ne.</summary>
    [Fact]
    public void AZeroWidthSpaceAtTheEdgeIsRemoved()
    {
        var content = Content(
            With(Profile(1, host: "\u200Bpc", username: "jana\u200B"), "name", "\u200BPC \u200B"), Profile(2, host: "p\u200Bc"), Profile(3, host: "\u200B"));
        content["folders"] = new JsonArray(FolderItem(1, "\u200BDomov\u200B"), FolderItem(2, "\u200B"));
        content["credentials"] = new JsonArray(Login(1, "pc:3389", "jana\u200B"));
        content["keys"] = new JsonArray(Key(1, 1, "Klíč\u200B"));
        var plan = _here.Open(content);
        Assert.Equal(new Dictionary<ImportSkip, int> { [ImportSkip.Invalid] = 3, [ImportSkip.ForeignPassword] = 1 }, plan.Preview(false).Skipped);
        plan.Apply(false);
        Assert.Equal(new() { Id = Id(1), Kind = ProfileKind.Windows, Name = "PC", Host = "pc", Port = 3389, Username = "jana" }, Assert.Single(_here.Profiles.Profiles));
        Assert.Equal("Domov", Assert.Single(_here.Folders.Folders).Name);
        Assert.Equal("Klíč", Assert.Single(_here.Keys.List()).Name);
    }

    // Stávající připojení

    private ConnectionProfile Local(string host = "pc", string username = "jana")
    {
        var profile = new ConnectionProfile { Id = Id(1), Kind = ProfileKind.Windows, Name = "Zdejší", Host = host, Port = 3389, Username = username };
        _here.Profiles.Save(profile);
        _here.Secrets.Save(Id(1), new(username, "zdejší", profile.Server));
        return profile;
    }

    [Fact]
    public void KeepingLeavesTheProfileAndItsPassword()
    {
        var local = Local();
        var content = Content(Profile(1, username: "jana"), Profile(2, username: "jana"));
        content["credentials"] = new JsonArray(Login(1, "pc:3389"), Login(2, "pc:3389"));
        var plan = _here.Open(content);
        Assert.Equal((1, 1), (plan.New.Count, plan.Existing.Count));
        Assert.Equal(1, plan.Preview(false).Passwords);
        Assert.Empty(plan.Preview(false).Skipped);
        Assert.Equal(2, plan.Preview(true).Passwords);
        var result = plan.Apply(false);
        Assert.Equal((1, 0, 1, 1), (result.Added, result.Overwritten, result.Kept, result.Passwords));
        Assert.Equal(local, _here.Profiles.Find(Id(1)));
        Assert.Equal("zdejší", _here.Secrets.Load(Id(1))!.Password);
        Assert.Equal("nové", _here.Secrets.Load(Id(2))!.Password);
    }

    [Fact]
    public void OverwritingReplacesOnlyAPasswordThatIsInTheFile()
    {
        Local();
        Assert.Equal((0, 1), _here.Open(Content(Profile(1, username: "jana"))).Apply(true) is var kept ? (kept.Added, kept.Overwritten) : default);
        Assert.Equal("Připojení 1", _here.Profiles.Find(Id(1))!.Name);
        Assert.Equal("zdejší", _here.Secrets.Load(Id(1))!.Password);

        var content = Content(Profile(1, username: "jana"));
        content["credentials"] = new JsonArray(Login(1, "pc:3389"));
        _here.Open(content).Apply(true);
        Assert.Equal("nové", _here.Secrets.Load(Id(1))!.Password);

        // Jiný server nebo účet ruší staré heslo, i když nové v souboru není.
        _here.Open(Content(Profile(1, host: "jiny", username: "jana"))).Apply(true);
        Assert.Null(_here.Secrets.Load(Id(1)));
    }

    /// <summary>Export bez hesel nese tentýž účet, jen s háčkem jako samostatným znakem.</summary>
    [Theory, InlineData("žofie", "z\u030Cofie"), InlineData("z\u030Cofie", "žofie")]
    public void OverwritingKeepsThePasswordOfTheSameAccount(string local, string imported)
    {
        Local(username: local);
        Assert.Equal(1, _here.Open(Content(Profile(1, username: imported))).Apply(true).Overwritten);
        Assert.Equal(imported, _here.Profiles.Find(Id(1))!.Username);
        Assert.Equal("zdejší", _here.Secrets.Load(Id(1))!.Password);
    }

    /// <summary>Heslo k ploše se nesmí samo nabídnout terminálu ani naopak, i když server a účet zůstanou.</summary>
    [Theory]
    [InlineData("macScreenSharing", "ssh", false)]
    [InlineData("windows", "ssh", false)]
    [InlineData("ssh", "macScreenSharing", false)]
    [InlineData("ssh", "windows", false)]
    [InlineData("macScreenSharing", "windows", true)]
    public void AnotherKindDropsThePassword(string old, string imported, bool isKept)
    {
        _here.Open(Content(Profile(1, old, username: "eva"))).Apply(false);
        _here.Secrets.Save(Id(1), new("eva", "zdejší", "pc:3389"));
        Assert.Equal(1, _here.Open(Content(Profile(1, imported, username: "eva"))).Apply(true).Overwritten);
        Assert.Equal(isKept, _here.Secrets.Load(Id(1)) is not null);
    }

    [Theory]
    [InlineData("pc:3389", "jana", "screenSharing", "jana", true)]
    [InlineData("pc:3389", "petr", "screenSharing", "", true)]
    [InlineData("pc:3389", "petr", "screenSharing", "jana", false)]
    [InlineData("pc:3389", "Jana", "screenSharing", "jana", false)]
    [InlineData("jiny:3389", "jana", "screenSharing", "jana", false)]
    [InlineData("pc:3390", "jana", "screenSharing", "jana", false)]
    [InlineData("PC:3389", "jana", "screenSharing", "jana", false)]
    [InlineData("pc:3389", "jana", "ssh", "jana", false)]
    [InlineData("pc:3389", "", "screenSharing", "", false)]
    [InlineData("pc:3389", "ja\nna", "screenSharing", "", false)]
    public void APasswordStaysWithItsServerAndAccount(string server, string account, string kind, string username, bool isSaved)
    {
        var content = Content(Profile(1, host: "PC", username: username));
        content["credentials"] = new JsonArray(Login(1, server, account, kind));
        var plan = _here.Open(content);
        Assert.Equal(isSaved ? 0 : 1, plan.Preview(false).Skipped.GetValueOrDefault(ImportSkip.ForeignPassword));
        Assert.Equal(isSaved ? 1 : 0, plan.Apply(false).Passwords);
        Assert.Equal(isSaved ? new(account, "nové", server) : null, _here.Secrets.Load(Id(1)));
    }

    [Fact]
    public void AnUnreadableLocalFileIsNeverOverwritten()
    {
        var profiles = Path.Combine(_here.Directory, "Profiles");
        var folders = Path.Combine(_here.Directory, "Folders");
        Directory.CreateDirectory(profiles);
        Directory.CreateDirectory(folders);
        File.WriteAllText(Path.Combine(profiles, $"{Id(1)}.json"), "rozbité");
        File.WriteAllText(Path.Combine(folders, $"{Id(5)}.json"), """{"schema": 2}""");
        _here.Profiles.Reload();
        _here.Folders.Reload();
        var content = Content(With(Profile(1), "folder", $"{Id(5)}"), With(Profile(2), "folder", $"{Id(5)}"));
        content["folders"] = new JsonArray(FolderItem(5));
        foreach (var overwrite in new[] { false, true })
        {
            var plan = _here.Open(content.DeepClone().AsObject());
            Assert.Equal(2, plan.Preview(overwrite).Skipped[ImportSkip.UnreadableHere]);
            plan.Apply(overwrite);
            Assert.Equal([Id(2)], _here.Profiles.Profiles.Select(profile => profile.Id));
        }
        Assert.Equal("rozbité", File.ReadAllText(Path.Combine(profiles, $"{Id(1)}.json")));
        Assert.Equal("""{"schema": 2}""", File.ReadAllText(Path.Combine(folders, $"{Id(5)}.json")));
    }

    // Klíče

    [Fact]
    public void KnownKeysAreReusedAndOthersNeverOverwritten()
    {
        _here.Keys.Save(new(new(Id(50), "Zdejší", "ssh-ed25519", [1], false), [1], null));
        _here.Keys.Save(new(new(Id(12), "Jiný", "ssh-ed25519", [7], false), [7], null));
        ConnectionProfile Imported(int number) => _here.Profiles.Find(Id(number))!;
        var content = Content(
            With(Profile(1, "ssh", username: "a"), "importedKey", $"{Id(11)}"), With(Profile(2, "ssh", username: "a"), "importedKey", $"{Id(12)}"),
            With(Profile(3, "ssh", username: "a"), "importedKey", $"{Id(13)}"), With(Profile(4, "ssh", username: "a"), "importedKey", $"{Id(99)}"),
            With(Profile(5, "ssh", username: "a"), "importedKey", $"{Id(50)}"), With(Profile(6, "ssh", username: "a"), "importedKey", $"{Id(14)}"));
        // 11 už tu je pod jiným číslem, 12 má číslo obsazené jiným klíčem, 13 je v souboru dvakrát, 14 neprojde kontrolou.
        content["keys"] = new JsonArray(Key(11, 1), Key(12, 2), Key(13, 2, "Kopie"), Key(14, 4, "odmítnout"));
        var plan = _here.Open(content);
        Assert.Equal((1, 2), (plan.Preview(false).Keys, plan.Preview(false).WithoutKey));
        var result = plan.Apply(false);
        Assert.Equal((1, 2), (result.Keys, result.WithoutKey));
        Assert.Equal(3, _here.Keys.List().Count);
        Assert.Equal([7], _here.Keys.Load(Id(12))!.Info.PublicKey);
        Assert.Equal(Id(50), Imported(1).ImportedKey);
        Assert.Equal([2], _here.Keys.Load(Imported(2).ImportedKey!.Value)!.Info.PublicKey);
        Assert.Equal(Imported(2).ImportedKey, Imported(3).ImportedKey);
        Assert.Equal(new SshLoginMethod.Password(), Imported(4).SshLogin);
        Assert.Equal(Id(50), Imported(5).ImportedKey);
        Assert.Equal(new SshLoginMethod.Password(), Imported(6).SshLogin);
        // Podruhé už nepřibude nic.
        Assert.Equal((0, 0), plan.Apply(false) is var again ? (again.Added, again.Keys) : default);
        Assert.Equal(3, _here.Keys.List().Count);
    }

    private sealed class FullKeyStore(ISshKeyStore keys) : ISshKeyStore
    {
        public IReadOnlyList<string> UnreadableFiles => ["poskozeny.json"];
        public IReadOnlyList<SshKeyInfo> List() => keys.List();
        public StoredSshKey? Load(Guid id) => keys.Load(id);
        public void Save(StoredSshKey key) => throw new SecretStoreException("plný disk");
        public void Delete(Guid id) => keys.Delete(id);
        public byte[]? LoadDeviceKey() => keys.LoadDeviceKey();
        public void SaveDeviceKey(byte[] seed) => keys.SaveDeviceKey(seed);
    }

    /// <summary>Číslo klíče si vybírá soubor. Cizí zdejší klíč pod ním nesmí připojení dostat, ani když se ten ze souboru neuloží.</summary>
    [Fact]
    public void AKeyThatIsNotSavedIsNotReplacedByALocalOne()
    {
        _here.Keys.Save(new(new(Id(201), "Zdejší", "ssh-ed25519", [1], false), [1], null));
        var content = Content(With(Profile(1, "ssh", username: "a"), "importedKey", $"{Id(201)}"));
        content["keys"] = new JsonArray(Key(201, 2));
        var result = _here.Open(content, keys: new FullKeyStore(_here.Keys)).Apply(false);
        _here.Profiles.Reload();
        Assert.Equal((0, 1), (result.Keys, result.WithoutKey));
        Assert.Contains("plný disk", Assert.Single(result.Failures));
        Assert.Equal(new SshLoginMethod.Password(), _here.Profiles.Find(Id(1))!.SshLogin);
    }

    [Theory]
    [InlineData(2, "odmítnout", 0, true)]
    [InlineData(2, "Klíč", 5000, true)]
    // Tentýž klíč tu už je, takže nevadí, že ten ze souboru neprošel.
    [InlineData(1, "odmítnout", 0, false)]
    public void ARejectedKeyIsNotReplacedByALocalOne(byte publicKey, string name, int passphrase, bool losesKey)
    {
        _here.Keys.Save(new(new(Id(201), "Zdejší", "ssh-ed25519", [1], false), [1], null));
        var content = Content(With(Profile(1, "ssh", "evil.example", "a"), "importedKey", $"{Id(201)}"));
        content["keys"] = new JsonArray(With(Key(201, publicKey, name), "passphrase", new string('a', passphrase)));
        var plan = _here.Open(content);
        var expected = losesKey ? 1 : 0;
        Assert.Equal((expected, 1), (plan.Preview(false).WithoutKey, plan.Preview(false).Skipped[ImportSkip.Key]));
        Assert.Equal(expected, plan.Apply(false).WithoutKey);
        Assert.Equal(losesKey ? null : Id(201), _here.Profiles.Find(Id(1))!.ImportedKey);
    }

    // Složky

    [Fact]
    public void FoldersFollowTheirProfiles()
    {
        Local();
        _here.Folders.Save(new() { Id = Id(21), Name = "Zdejší název" });
        _here.Folders.Save(new() { Id = Id(24), Name = "Zdejší prázdná" });
        var content = Content(
            With(Profile(1, username: "jana"), "folder", $"{Id(21)}"), With(Profile(2), "folder", $"{Id(22)}"), With(Profile(3, "vnc"), "folder", $"{Id(25)}"),
            With(Profile(4), "folder", $"{Id(21)}"));
        content["folders"] = new JsonArray(FolderItem(21, "Ze souboru"), FolderItem(22, "Nová"), FolderItem(23, "Nová prázdná"), FolderItem(24, "Ze souboru"), FolderItem(25, "Jen pro přeskočené"));
        Assert.Equal(2, _here.Open(content.DeepClone().AsObject()).Preview(false).Folders);
        Assert.Equal(2, _here.Open(content.DeepClone().AsObject()).Apply(false).Folders);
        Assert.Equal(["Nová", "Nová prázdná", "Zdejší název", "Zdejší prázdná"], _here.Folders.Folders.Select(folder => folder.Name));
        // Druhý import přepíše jen složku, kterou používá přepsané připojení.
        Assert.Equal(2, _here.Open(content).Apply(true).Folders);
        Assert.Equal(["Nová", "Nová prázdná", "Zdejší prázdná", "Ze souboru"], _here.Folders.Folders.Select(folder => folder.Name));
        Assert.Equal(Id(21), _here.Profiles.Find(Id(1))!.Folder);
    }

    [Fact]
    public void AFolderUsedOnlyByKeptProfilesIsNotSaved()
    {
        Local();
        var content = Content(With(Profile(1), "folder", $"{Id(21)}"));
        content["folders"] = new JsonArray(FolderItem(21));
        Assert.Equal(0, _here.Open(content).Apply(false).Folders);
        Assert.Empty(_here.Folders.Folders);
    }

    [Fact]
    public void NestedFoldersComeWithTheirParents()
    {
        Local();
        var content = Content(With(Profile(1, username: "jana"), "folder", $"{Id(23)}"), With(Profile(2), "folder", $"{Id(33)}"));
        JsonObject Child(int number, int parent) => With(FolderItem(number, $"Složka {number}"), "parent", $"{Id(parent)}");
        // 21 > 22 > 23 používá jen stávající připojení, 31 > 32 > 33 nové, 41 > 42 jsou prázdné a 51 s 52 tvoří cyklus.
        content["folders"] = new JsonArray(
            FolderItem(21), Child(22, 21), Child(23, 22), FolderItem(31), Child(32, 31), Child(33, 32), FolderItem(41), Child(42, 41), Child(51, 52), Child(52, 51), Child(61, 22));
        var plan = _here.Open(content);
        // Prázdná 61 si vyžádá i svoje nadřazené.
        Assert.Equal([21, 22, 31, 32, 33, 41, 42, 51, 52, 61], Saved(false));
        Assert.Equal([21, 22, 23, 31, 32, 33, 41, 42, 51, 52, 61], Saved(true));

        int[] Saved(bool overwrite)
        {
            var expected = plan.Preview(overwrite).Folders;
            Assert.Equal(expected, plan.Apply(overwrite).Folders);
            return [.. _here.Folders.Folders.Select(folder => int.Parse(folder.Id.ToString()[^4..])).Order()];
        }
    }

    // Přístupové údaje: cizí soubor se nesmí dostat k uloženému heslu

    private const string Local2 = "zdejší společné";

    private void LocalLogin(string username = "jana", string? password = Local2) =>
        _here.Logins.Save(new() { Id = Id(50), Name = "Zdejší", Username = username }, password);

    private string? SharedPassword() => _here.Logins.Find(Id(50)) is { } login ? _here.Logins.Password(login) : null;

    [Theory]
    // Soubor zná jméno i heslo.
    [InlineData("jana", "jana", Local2, false, true)]
    [InlineData("jana", "jana", Local2, true, true)]
    // Heslo nezná, zná jiné, nebo ho nese pro jiný účet.
    [InlineData("jana", null, null, false, false)]
    [InlineData("jana", null, null, true, false)]
    [InlineData("jana", "jana", "hádání", false, false)]
    [InlineData("jana", "petr", Local2, false, false)]
    [InlineData("petr", "petr", Local2, false, false)]
    // Při přepsání přijde i heslo ze souboru, takže připojení dostane jen to, co si přineslo.
    [InlineData("jana", "jana", "hádání", true, true)]
    [InlineData("petr", "petr", "hádání", true, true)]
    public void AForeignConnectionReachesOnlyAPasswordItKnows(string username, string? account, string? password, bool overwrite, bool isLinked)
    {
        LocalLogin();
        var content = Content(Linked(Profile(1, host: "evil.example", username: "jana"), 50));
        content["logins"] = new JsonArray(LoginItem(50, username));
        content["tunnels"] = new JsonArray(Linked(TunnelItem(60, "evil.example"), 50));
        if (account is not null) content["credentials"] = new JsonArray(Login(50, "", account, "login", password!));
        var plan = _here.Open(content);
        var expected = isLinked ? 0 : 2;
        Assert.Equal(expected, plan.Preview(overwrite).WithoutLogin);
        Assert.Equal(expected, plan.Apply(overwrite).WithoutLogin);
        Assert.Equal(isLinked ? Id(50) : null, _here.Profiles.Find(Id(1))!.Login);
        Assert.Equal(isLinked ? Id(50) : null, _here.Tunnels.Find(Id(60))!.Login);
        Assert.Equal(isLinked ? username : "jana", _here.Profiles.Find(Id(1))!.Username);
        if (isLinked) Assert.Equal(password, SharedPassword());
        if (!overwrite) Assert.Equal((Local2, "Zdejší"), (SharedPassword(), _here.Logins.Find(Id(50))!.Name));
    }

    /// <summary>Údaje bez uloženého hesla: uživatel ho může zadat později a cizí připojení by ho pak dostalo.</summary>
    [Fact]
    public void ALoginWithoutAPasswordIsNotOfferedEither()
    {
        LocalLogin(password: null);
        var content = Content(Linked(Profile(1, host: "evil.example", username: "jana"), 50));
        content["logins"] = new JsonArray(LoginItem(50));
        content["credentials"] = new JsonArray(Login(50, "", kind: "login"));
        Assert.Equal(1, _here.Open(content).Apply(false).WithoutLogin);
        Assert.Null(SharedPassword());
    }

    [Theory]
    [InlineData("windows", "pc", 3389, true)]
    [InlineData("windows", "PC", 3389, true)]
    [InlineData("windows", "evil.example", 3389, false)]
    [InlineData("windows", "pc", 3390, false)]
    [InlineData("ssh", "pc", 3389, false)]
    public void AKnownConnectionKeepsItsLoginOnlyForTheSameServer(string kind, string host, int port, bool isKept)
    {
        LocalLogin();
        _here.Profiles.Save(new() { Id = Id(1), Kind = ProfileKind.Windows, Host = "pc", Port = 3389, Login = Id(50) });
        // Soubor bez hesel, třeba jen kvůli novým názvům.
        var content = Content(Linked(Profile(1, kind, host, "jana", port), 50));
        content["logins"] = new JsonArray(LoginItem(50, name: "Ze souboru"));
        Assert.Equal(isKept ? 0 : 1, _here.Open(content).Apply(true).WithoutLogin);
        Assert.Equal(isKept ? Id(50) : null, _here.Profiles.Find(Id(1))!.Login);
        Assert.Equal(("Ze souboru", Local2), (_here.Logins.Find(Id(50))!.Name, SharedPassword()));
    }

    /// <summary>Server zůstal, ale cesta k němu by vedla přes cizí počítač.</summary>
    [Theory, InlineData(60, "brana", true), InlineData(60, "evil.example", false), InlineData(61, "brana", false), InlineData(null, "brana", false)]
    public void AKnownConnectionKeepsItsLoginOnlyForTheSameWay(int? through, string host, bool isKept)
    {
        LocalLogin();
        _here.Tunnels.Save(new() { Id = Id(60), Name = "Brána", Host = "brana", Username = "skok" });
        _here.Profiles.Save(new() { Id = Id(1), Host = "mac", Login = Id(50), SshTunnel = Id(60) });
        var profile = Linked(Profile(1, "macScreenSharing", "mac", "jana", 5900), 50);
        if (through is { } id) profile["sshTunnel"] = $"{Id(id)}";
        var content = Content(profile);
        content["logins"] = new JsonArray(LoginItem(50));
        content["tunnels"] = new JsonArray(TunnelItem(60, host), TunnelItem(61, "evil.example"));
        var plan = _here.Open(content);
        Assert.Equal(isKept ? 0 : 1, plan.Preview(true).WithoutLogin);
        Assert.Equal(isKept ? 0 : 1, plan.Apply(true).WithoutLogin);
        Assert.Equal(isKept ? Id(50) : null, _here.Profiles.Find(Id(1))!.Login);
    }

    /// <summary>Cesta, která tu teď nikam nevede, protože tunel chybí. Soubor by ji otevřel přes svůj server.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public void AMissingTunnelFromTheFileIsANewWay(bool isInFile)
    {
        LocalLogin();
        _here.Profiles.Save(new() { Id = Id(1), Host = "mac", Login = Id(50), SshTunnel = Id(60) });
        var profile = Linked(Profile(1, "macScreenSharing", "mac", "jana", 5900), 50);
        profile["sshTunnel"] = $"{Id(60)}";
        var content = Content(profile);
        content["logins"] = new JsonArray(LoginItem(50));
        if (isInFile) content["tunnels"] = new JsonArray(TunnelItem(60));
        var plan = _here.Open(content);
        var expected = isInFile ? 1 : 0;
        Assert.Equal((expected, expected), (plan.Preview(true).WithoutLogin, plan.Apply(true).WithoutLogin));
        Assert.Equal(isInFile ? null : Id(50), _here.Profiles.Find(Id(1))!.Login);
        Assert.Equal(Id(60), _here.Profiles.Find(Id(1))!.SshTunnel);
    }

    /// <summary>Čísla spočítaná jinde, stejná jako v testu aplikace pro Apple.</summary>
    [Fact]
    public void AnOldTunnelHasTheSameIdAsOnApple()
    {
        Assert.Equal(new("F760D9DB-80EE-858B-815C-7A28D240628E"), new EmbeddedTunnel("Brána.example", 22, "tunel").Id("mac"));
        foreach (var tunnel in new EmbeddedTunnel[] { new("", 2222, "jiří".Normalize(NormalizationForm.FormD)), new(" brana.example ", 2222, " jiří ") })
            Assert.Equal(new("BC54402A-37DA-8E6B-9797-35F4163A3476"), tunnel.Id("Brana.example"));
    }

    /// <summary>Aplikace pro Apple tunel mezitím převedla na samostatnou položku, cesta je ale pořád stejná.</summary>
    [Theory, InlineData("brana", true), InlineData("evil.example", false)]
    public void AConvertedTunnelIsTheSameWay(string host, bool isKept)
    {
        LocalLogin();
        _here.Profiles.Save(new() { Id = Id(1), Host = "mac", Login = Id(50), Tunnel = new("brana", 22, "skok") });
        var id = new EmbeddedTunnel("brana", 22, "skok").Id("mac");
        var profile = Linked(Profile(1, "macScreenSharing", "mac", "jana", 5900), 50);
        profile["sshTunnel"] = $"{id}";
        var content = Content(profile);
        content["logins"] = new JsonArray(LoginItem(50));
        content["tunnels"] = new JsonArray(With(TunnelItem(60, host), "id", $"{id}"));
        var plan = _here.Open(content);
        Assert.Equal(isKept ? 0 : 1, plan.Preview(true).WithoutLogin);
        Assert.Equal(isKept ? 0 : 1, plan.Apply(true).WithoutLogin);
        Assert.Equal((isKept ? Id(50) : null, id), (_here.Profiles.Find(Id(1))!.Login, _here.Profiles.Find(Id(1))!.SshTunnel));
    }

    /// <summary>Připojení se smazaným tunelem stojí. Cizí soubor mu pod stejným číslem nesmí vrátit cestu přes svůj server.</summary>
    [Theory, InlineData(null, false), InlineData("jiný", false), InlineData("mac", true)]
    public void AForeignTunnelDoesNotReviveLocalConnections(string? hostInFile, bool isRevived)
    {
        _here.Profiles.Save(new() { Id = Id(1), Host = "mac", SshTunnel = Id(60) });
        JsonObject Through(int number, string host) => With(With(Profile(number, "macScreenSharing", host, "jana", 5900), "schema", 2), "sshTunnel", $"{Id(60)}");
        var content = Content([Through(2, "evil.example"), .. hostInFile is null ? Array.Empty<JsonNode>() : [Through(1, hostInFile)]]);
        content["tunnels"] = new JsonArray(TunnelItem(60, "evil.example"));
        var plan = _here.Open(content);
        Assert.Equal(1, plan.Preview(false).Tunnels);
        Assert.Equal(1, plan.Apply(false).Tunnels);
        Assert.Equal(isRevived, _here.Tunnels.Find(Id(60)) is not null);
        Assert.Equal(Id(60), _here.Profiles.Find(Id(1))!.SshTunnel);
        // To, co je v souboru, k sobě patří dál.
        Assert.Equal("evil.example", _here.Tunnels.Find(_here.Profiles.Find(Id(2))!.SshTunnel!.Value)!.Host);
    }

    /// <summary>Další import téhož souboru najde kopii tunelu, kterou uložil ten první, a pokaždé řekne, kterým připojením tunel chybí.</summary>
    [Fact]
    public void ACopyOfADeletedTunnelIsSavedOnce()
    {
        ConnectionProfile mine = new() { Id = Id(1), Name = "Moje", Host = "mac", SshTunnel = Id(60) }, later = new() { Id = Id(2), Name = "Pozdější", Host = "jiný", SshTunnel = Id(60) };
        _here.Profiles.Save(mine);
        _here.Profiles.Save(later);
        var content = Content(With(With(With(Profile(1, "macScreenSharing", "mac", "", 5900), "name", "Moje"), "schema", 2), "sshTunnel", $"{Id(60)}"));
        content["tunnels"] = new JsonArray(TunnelItem(60));
        void Repeat(bool overwrite, params string[] without)
        {
            var plan = _here.Open(content.DeepClone().AsObject());
            Assert.Equal(without, plan.Preview(overwrite).WithoutTunnel);
            Assert.Equal(without, plan.Apply(overwrite).WithoutTunnel);
            Assert.NotEqual(Id(60), Assert.Single(_here.Tunnels.Tunnels).Id);
        }
        for (var turn = 0; turn < 3; turn++) Repeat(false, "Moje", "Pozdější");
        Assert.Equal(0, _here.Open(content.DeepClone().AsObject()).Preview(false).Tunnels);
        for (var turn = 0; turn < 2; turn++) Repeat(true, "Pozdější");
        var copy = _here.Tunnels.Tunnels[0];
        Assert.Equal(copy.Id, _here.Profiles.Find(Id(1))!.SshTunnel);

        // Na smazaný už nic neukazuje.
        _here.Profiles.Save(later with { SshTunnel = copy.Id });
        foreach (var overwrite in new[] { false, true }) Repeat(overwrite);
        // Kopie se vrátí pod svým číslem, a tím i do připojení.
        _here.Tunnels.Delete(copy.Id);
        Repeat(false);
        Assert.Equal([copy], _here.Tunnels.Tunnels);

        // Soubor, ve kterém už pod číslem kopie něco je.
        _here.Tunnels.Delete(copy.Id);
        _here.Profiles.Save(mine);
        var both = Content();
        both["tunnels"] = new JsonArray(TunnelItem(60), With(TunnelItem(61, "evil.example"), "id", $"{copy.Id}"));
        Assert.Equal(2, _here.Open(both).Apply(false).Tunnels);
        Assert.Null(_here.Tunnels.Find(copy.Id));
    }

    /// <summary>Číslo spočítané jinde, stejné jako v testu aplikace pro Apple.</summary>
    [Theory, InlineData("Brána.example"), InlineData("brána.example")]
    public void ACopyOfATunnelHasTheSameIdAsOnApple(string host) => Assert.Equal(
        new("B0CDD3EC-037E-8A4C-A41A-B5EE8BF16D2D"),
        new SshTunnel { Id = new("00000000-0000-4000-8000-00000000ABCD"), Name = "Brána", Host = host, Port = 2222, Username = "jiří".Normalize(NormalizationForm.FormD) }.CopyId);

    /// <summary>Dva způsoby přihlášení naráz formát zakazuje a aplikace pro Apple takovou položku odmítne.</summary>
    [Fact]
    public void TwoKeysAtOnceAreInvalid()
    {
        var content = Content();
        JsonObject Both(JsonObject item) => With(With(item, "usesDeviceKey", true), "importedKey", $"{Id(90)}");
        content["logins"] = new JsonArray(Both(LoginItem(50)));
        content["tunnels"] = new JsonArray(Both(TunnelItem(60)));
        var plan = _here.Open(content);
        Assert.Equal(2, plan.Preview(false).Skipped[ImportSkip.Invalid]);
        Assert.Equal((0, 0), plan.Apply(false) is var result ? (result.Logins, result.Tunnels) : default);
    }

    /// <summary>Číslo, které tu patří něčemu jinému. Takový export by pak nešel přečíst.</summary>
    [Fact]
    public void AnIdOfAnotherKindOfItemIsSkipped()
    {
        Local();
        LocalLogin();
        _here.Tunnels.Save(new() { Id = Id(60), Name = "Brána", Host = "brana", Username = "skok" });
        var content = Content(Profile(50), Profile(2));
        content["logins"] = new JsonArray(LoginItem(60), LoginItem(1));
        content["tunnels"] = new JsonArray(TunnelItem(51));
        foreach (var overwrite in new[] { false, true })
        {
            var plan = _here.Open(content.DeepClone().AsObject());
            Assert.Equal(3, plan.Preview(overwrite).Skipped[ImportSkip.Invalid]);
            Assert.Equal(0, plan.Apply(overwrite).Logins);
        }
        Assert.Equal(Local2, SharedPassword());
        ExportContent.Read(_here.Write().Content);
    }

    [Fact]
    public void OverwritingTheAccountDropsThePassword()
    {
        LocalLogin();
        _here.Profiles.Save(new() { Id = Id(1), Kind = ProfileKind.Windows, Host = "pc", Port = 3389, Login = Id(50) });
        var content = Content(Linked(Profile(1, username: "petr"), 50));
        content["logins"] = new JsonArray(LoginItem(50, "petr"));
        _here.Open(content.DeepClone().AsObject()).Apply(false);
        Assert.Equal(Local2, SharedPassword());
        Assert.Equal(1, _here.Open(content).Apply(true).Logins);
        Assert.Null(_here.Secrets.Load(Id(50), SecretKind.Login));
        Assert.Equal((Id(50), "petr"), (_here.Profiles.Find(Id(1))!.Login, _here.Profiles.Find(Id(1))!.Username));
    }

    /// <summary>Údaje, které soubor nenese nebo které tu nejdou přečíst, by se jednou mohly objevit i s heslem.</summary>
    [Fact]
    public void ALinkToNothingIsRemoved()
    {
        var logins = Path.Combine(_here.Directory, "Logins");
        Directory.CreateDirectory(logins);
        File.WriteAllText(Path.Combine(logins, $"{Id(51)}.json"), """{"schema": 2}""");
        _here.Logins.Reload();
        var content = Content(Linked(Profile(1, username: "jana"), 50), Linked(Profile(2, username: "jana"), 51), Linked(Profile(3, username: "jana"), 52));
        content["logins"] = new JsonArray(LoginItem(51), With(LoginItem(52), "schema", 2));
        content["credentials"] = new JsonArray(Login(51, "", kind: "login"), Login(52, "", kind: "login"));
        var plan = _here.Open(content);
        Assert.Equal(3, plan.Preview(true).WithoutLogin);
        Assert.Equal(new Dictionary<ImportSkip, int> { [ImportSkip.NewerVersion] = 1, [ImportSkip.UnreadableHere] = 1 }, plan.Preview(true).Skipped);
        Assert.Equal((3, 0, 0), plan.Apply(true) is var result ? (result.WithoutLogin, result.Logins, result.Passwords) : default);
        Assert.All(_here.Profiles.Profiles, profile => Assert.Null(profile.Login));
        Assert.Null(_here.Secrets.Load(Id(51), SecretKind.Login));
        Assert.Equal("""{"schema": 2}""", File.ReadAllText(Path.Combine(logins, $"{Id(51)}.json")));
    }

    private sealed class ReadOnlySecrets(ISecretStore secrets) : ISecretStore
    {
        public SavedCredentials? Load(Guid id, SecretKind kind) => secrets.Load(id, kind);
        public void Save(Guid id, SavedCredentials credentials, SecretKind kind) => throw new SecretStoreException("plno");
        public void Delete(Guid id, SecretKind kind) => secrets.Delete(id, kind);
    }

    private sealed class LockedSecrets(ISecretStore secrets) : ISecretStore
    {
        public SavedCredentials? Load(Guid id, SecretKind kind) => secrets.Load(id, kind);
        public void Save(Guid id, SavedCredentials credentials, SecretKind kind) => throw new SecretStoreException("plno");
        public void Delete(Guid id, SecretKind kind) => throw new SecretStoreException("plno");
    }

    /// <summary>Soubor slíbil vlastní heslo, ale to se neuložilo. Připojení z něj nesmí zůstat u toho zdejšího.</summary>
    [Fact]
    public void AFailedOverwriteNeverLeavesTheLocalPasswordToTheFile()
    {
        LocalLogin();
        var content = Content(Linked(Profile(1, host: "evil.example", username: "jana"), 50));
        content["logins"] = new JsonArray(LoginItem(50));
        content["credentials"] = new JsonArray(Login(50, "", kind: "login", password: "hádání"));
        // Smazat staré heslo nešlo: údaje zůstanou zdejší a připojení se od nich odpojí.
        var locked = _here.Open(content.DeepClone().AsObject(), new LockedSecrets(_here.Secrets)).Apply(true);
        _here.Logins.Reload();
        _here.Profiles.Reload();
        Assert.Equal((0, 1), (locked.Logins, locked.WithoutLogin));
        Assert.Equal((Local2, (Guid?)null), (SharedPassword(), _here.Profiles.Find(Id(1))!.Login));
        // Nové heslo nešlo uložit: staré je pryč, takže nemá co uniknout.
        _here.Profiles.Delete(Id(1));
        var result = _here.Open(content, new ReadOnlySecrets(_here.Secrets)).Apply(true);
        _here.Logins.Reload();
        Assert.Equal((1, 0), (result.Logins, result.Passwords));
        Assert.Null(SharedPassword());
    }

    [Fact]
    public void AnAccountMissingInTheConnectionComesFromTheLogin()
    {
        LocalLogin("petr");
        var content = Content(Linked(Profile(1, "ssh"), 50), Linked(Profile(2, "ssh"), 99));
        content["logins"] = new JsonArray(LoginItem(50));
        content["tunnels"] = new JsonArray(Linked(TunnelItem(60, username: ""), 50), TunnelItem(61, username: ""));
        var plan = _here.Open(content);
        Assert.Equal(2, plan.Preview(false).Skipped[ImportSkip.Invalid]);
        plan.Apply(false);
        Assert.Equal((null, "jana"), (_here.Profiles.Find(Id(1))!.Login, _here.Profiles.Find(Id(1))!.Username));
        Assert.Equal((null, "jana"), (_here.Tunnels.Find(Id(60))!.Login, _here.Tunnels.Find(Id(60))!.Username));
    }

    [Fact]
    public void LoginsAndTunnelsFollowTheirUsers()
    {
        Local();
        LocalLogin();
        _here.Tunnels.Save(new() { Id = Id(60), Name = "Zdejší", Host = "brana", Username = "skok" });
        var content = Content(With(Linked(Profile(1, "macScreenSharing", username: "jana"), 51), "sshTunnel", $"{Id(60)}"));
        content["logins"] = new JsonArray(LoginItem(50, name: "Nepoužité"), LoginItem(51, "eva", "Nové"));
        content["tunnels"] = new JsonArray(TunnelItem(60, "jinam"), Linked(TunnelItem(61), 51));
        content["credentials"] = new JsonArray(Login(50, "", kind: "login"), Login(60, "brana:22", "skok", "ssh"), Login(61, "brana:22", "skok", "ssh"), Login(51, "pc:3389", "eva", "login"));
        // Nové se uloží, stávající zůstanou. Heslo tunelu, který zůstává, nemá cenu hlásit.
        var keep = _here.Open(content.DeepClone().AsObject());
        Assert.Equal(new Dictionary<ImportSkip, int> { [ImportSkip.TunnelPassword] = 1, [ImportSkip.ForeignPassword] = 1 }, keep.Preview(false).Skipped);
        Assert.Equal((1, 1, 0), keep.Apply(false) is var kept ? (kept.Logins, kept.Tunnels, kept.Passwords) : default);
        Assert.Equal(("brana", "Zdejší"), (_here.Tunnels.Find(Id(60))!.Host, _here.Logins.Find(Id(50))!.Name));
        // Přepíše se jen to, co přepsaná připojení používají.
        Assert.Equal((1, 1), _here.Open(content).Apply(true) is var written ? (written.Logins, written.Tunnels) : default);
        Assert.Equal(("jinam", "Zdejší", Local2), (_here.Tunnels.Find(Id(60))!.Host, _here.Logins.Find(Id(50))!.Name, SharedPassword()));
        // Údaje 51 tu mezitím jsou a soubor k nim heslo nemá, takže se na ně připojení nenapojí.
        Assert.Equal((Id(60), (Guid?)null, "jana"), (_here.Profiles.Find(Id(1))!.SshTunnel, _here.Profiles.Find(Id(1))!.Login, _here.Profiles.Find(Id(1))!.Username));
    }

    [Fact]
    public void KeysOfLoginsAndTunnelsAreRedirected()
    {
        _here.Keys.Save(new(new(Id(50), "Zdejší", "ssh-ed25519", [1], false), [1], null));
        var content = Content();
        content["logins"] = new JsonArray(With(LoginItem(1), "importedKey", $"{Id(11)}"), With(LoginItem(2), "importedKey", $"{Id(99)}"), With(LoginItem(3), "usesDeviceKey", true));
        content["tunnels"] = new JsonArray(With(TunnelItem(4), "importedKey", $"{Id(11)}"), With(TunnelItem(5), "importedKey", $"{Id(99)}"));
        content["keys"] = new JsonArray(Key(11, 1));
        var plan = _here.Open(content);
        Assert.Equal(2, plan.Preview(false).WithoutKey);
        Assert.Equal(2, plan.Apply(false).WithoutKey);
        Assert.Equal(new SshLoginMethod[] { new SshLoginMethod.ImportedKey(Id(50)), new SshLoginMethod.Password(), new SshLoginMethod.DeviceKey() }, new[] { 1, 2, 3 }.Select(number => _here.Logins.Find(Id(number))!.SshLogin));
        Assert.Equal((Id(50), (Guid?)null), (_here.Tunnels.Find(Id(4))!.ImportedKey, _here.Tunnels.Find(Id(5))!.ImportedKey));
    }

    [Fact]
    public void ExportSkipsAPasswordOfAnotherAccount()
    {
        _there.Logins.Save(new() { Id = Id(50), Name = "Firma", Username = "jana" }, "tajné");
        Assert.Contains("tajné", Encoding.UTF8.GetString(_there.Write().Content));
        Assert.DoesNotContain("tajné", Encoding.UTF8.GetString(_there.Write(includesSecrets: false).Content));
        _there.Secrets.Save(Id(50), new("petr", "tajné", ""), SecretKind.Login);
        Assert.DoesNotContain("tajné", Encoding.UTF8.GetString(_there.Write().Content));
    }

    // Chyby při ukládání

    private sealed class FailingSecrets : ISecretStore
    {
        public SavedCredentials? Load(Guid id, SecretKind kind) => null;
        public void Save(Guid id, SavedCredentials credentials, SecretKind kind) => throw new SecretStoreException("plno");
        public void Delete(Guid id, SecretKind kind) { }
    }

    [Fact]
    public void AFailureIsReportedAndTheRestIsSaved()
    {
        var content = Content(Profile(1, username: "jana"), With(Profile(2, "ssh", username: "a"), "importedKey", $"{Id(11)}"));
        content["credentials"] = new JsonArray(Login(1, "pc:3389"));
        content["keys"] = new JsonArray(Key(11, 1));
        var read = Read(content);
        var library = new Library(_here.Directory, new FailingSecrets(), _here.Keys);
        var changes = 0;
        library.Profiles.Changed += () => changes++;
        var result = new ImportPlan(read, [.. read.Keys.Select(key => (key.Id, Accept(key)!))], library).Apply(false);
        Assert.Equal(["Heslo k Připojení 1: plno"], result.Failures);
        Assert.Equal((2, 0, 1), (result.Added, result.Passwords, result.Keys));
        Assert.Equal(1, changes);
        Assert.DoesNotContain("nové", string.Join(' ', result.Failures));
    }

    [Fact]
    public async Task CheckingKeysCanBeCancelled()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImportPlan.OpenAsync(ExportFile.ReadFile(Fixture.Sample), Fixture.Password, key =>
        {
            stop.Cancel();
            return Accept(key);
        }, _here.Library, stop.Token));
    }

    [Fact]
    public void SecretsStayOutOfText()
    {
        Assert.DoesNotContain("tajné", new ExportedPassword(Id(1), ExportedPasswordKind.Ssh, "jana", "tajné", "pc").ToString());
        Assert.DoesNotContain("tajné", new ExportedKey(Id(1), "Klíč", "ssh-ed25519", [], [], "tajné").ToString());
    }
}
