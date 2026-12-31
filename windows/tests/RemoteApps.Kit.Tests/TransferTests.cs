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
        public readonly ProfileStore Profiles;
        public readonly FolderStore Folders;

        public Computer() => (Profiles, Folders) = (new(Path.Combine(Directory, "Profiles"), Secrets), new(Path.Combine(Directory, "Folders")));
        public void Dispose() { if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true); }

        public Task<ImportPlan> Open(ExportFile file, string password) => ImportPlan.OpenAsync(file, password, Accept, Profiles, Folders, Secrets, Keys);

        public ImportPlan Open(JsonObject content)
        {
            var read = Read(content);
            return new(read, [.. read.Keys.Select(key => (key.Id, Accept(key)!)).Where(key => key.Item2 is not null)], Profiles, Folders, Secrets, Keys);
        }

        public (byte[] Content, List<string> Missing) Write(bool includesSecrets = true) => ExportContent.Write(Profiles, Folders, Secrets, Keys, includesSecrets);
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

    private async Task Fill()
    {
        (await _there.Open(ExportFile.ReadFile(Fixture.Sample), Fixture.Password)).Apply(false);
        // Pole, které tahle verze nezná, se nesmí po cestě ztratit.
        var path = Path.Combine(_there.Directory, "Profiles", $"{Id(1)}.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"schema\": 1", "\"budouci\": [1], \"schema\": 1"));
    }

    [Fact]
    public async Task RoundTrip()
    {
        await Fill();
        var (data, missing) = await ExportContent.ExportAsync(_there.Profiles, _there.Folders, _there.Secrets, _there.Keys, includesSecrets: true, Password);
        Assert.Empty(missing);
        var text = Encoding.UTF8.GetString(data);
        Assert.DoesNotContain("server.example", text);
        var file = ExportFile.Parse(data);
        Assert.Contains("\"budouci\"", Encoding.UTF8.GetString(file.Decrypt(Password)));
        Assert.Empty((await _here.Open(file, Password)).Apply(overwrite: false).Failures);

        Assert.Equal(_there.Profiles.Profiles, _here.Profiles.Profiles);
        Assert.Equal(_there.Folders.Folders, _here.Folders.Folders);
        foreach (var profile in _there.Profiles.Profiles) Assert.Equal(_there.Secrets.Load(profile.Id), _here.Secrets.Load(profile.Id));
        Assert.Equal(_there.Keys.List().Select(key => key.Name), _here.Keys.List().Select(key => key.Name));

        // Sůl a nonce jsou pokaždé nové.
        var again = JsonNode.Parse((await ExportContent.ExportAsync(_there.Profiles, _there.Folders, _there.Secrets, _there.Keys, true, Password)).File)!;
        var first = JsonNode.Parse(data)!;
        Assert.NotEqual((string)first["kdf"]!["salt"]!, (string)again["kdf"]!["salt"]!);
        Assert.NotEqual((string)first["cipher"]!["nonce"]!, (string)again["cipher"]!["nonce"]!);
    }

    /// <summary>Záloha bez klíče, o kterém se uživatel nedozví, by vypadala jako úplná.</summary>
    [Fact]
    public async Task AKeyThatCannotBeReadIsReported()
    {
        await Fill();
        var (_, missing) = await ExportContent.ExportAsync(_there.Profiles, _there.Folders, _there.Secrets, new FullKeyStore(_there.Keys), includesSecrets: true, Password);
        Assert.Equal(["poskozeny.json"], missing);
    }

    [Fact]
    public async Task TheIndependentToolReadsIt()
    {
        await Fill();
        _there.Folders.Save(new() { Id = Id(103), Name = "Prázdná 🐎" });
        _there.Keys.SaveDeviceKey([.. Enumerable.Repeat((byte)0x5A, 32)]);
        var (data, _) = await ExportContent.ExportAsync(_there.Profiles, _there.Folders, _there.Secrets, _there.Keys, includesSecrets: true, Password);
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
            Assert.Equal((6, 3, 4, 2), (output["profiles"]!.AsArray().Count, output["folders"]!.AsArray().Count, output["credentials"]!.AsArray().Count, output["keys"]!.AsArray().Count));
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
        Assert.Contains("\"credentials\":[],\"keys\":[]", text);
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
            var error = await Assert.ThrowsAsync<ExportException>(() => ExportContent.ExportAsync(_there.Profiles, _there.Folders, _there.Secrets, _there.Keys, includesSecrets, Password));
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
        { "stejné číslo u novější verze", content => content["profiles"]!.AsArray().Add(With(Profile(1), "schema", 2)) },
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
        { "novější připojení bez čísla", content => content["profiles"]!.AsArray().Add(new JsonObject { ["schema"] = 2 }) },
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
            With(With(Profile(2), "schema", 2), "kind", 7), Profile(3, "vnc"),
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
        var content = Content([Profile(1), .. ids.Select(id => new JsonObject { ["schema"] = 2, ["id"] = id?.DeepClone() })]);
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
        var read = Read(content);
        var result = new ImportPlan(read, [.. read.Keys.Select(key => (key.Id, Accept(key)!))], _here.Profiles, _here.Folders, _here.Secrets, new FullKeyStore(_here.Keys)).Apply(false);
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

    // Chyby při ukládání

    private sealed class FailingSecrets : ISecretStore
    {
        public SavedCredentials? Load(Guid profile) => null;
        public void Save(Guid profile, SavedCredentials credentials) => throw new SecretStoreException("plno");
        public void Delete(Guid profile) { }
    }

    [Fact]
    public void AFailureIsReportedAndTheRestIsSaved()
    {
        var content = Content(Profile(1, username: "jana"), With(Profile(2, "ssh", username: "a"), "importedKey", $"{Id(11)}"));
        content["credentials"] = new JsonArray(Login(1, "pc:3389"));
        content["keys"] = new JsonArray(Key(11, 1));
        var read = Read(content);
        var changes = 0;
        _here.Profiles.Changed += () => changes++;
        var result = new ImportPlan(read, [.. read.Keys.Select(key => (key.Id, Accept(key)!))], _here.Profiles, _here.Folders, new FailingSecrets(), _here.Keys).Apply(false);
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
        }, _here.Profiles, _here.Folders, _here.Secrets, _here.Keys, stop.Token));
    }

    [Fact]
    public void SecretsStayOutOfText()
    {
        Assert.DoesNotContain("tajné", new ExportedPassword(Id(1), true, "jana", "tajné", "pc").ToString());
        Assert.DoesNotContain("tajné", new ExportedKey(Id(1), "Klíč", "ssh-ed25519", [], [], "tajné").ToString());
    }
}
