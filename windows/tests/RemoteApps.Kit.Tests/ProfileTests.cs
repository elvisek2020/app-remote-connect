using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit.Tests;

public sealed class ProfileTests : IDisposable
{
    // Skutečný výstup ProfileStore.save ze Swiftu.
    private const string SwiftFull = """
        {
          "host" : "fe80::1",
          "id" : "7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A02",
          "importedKey" : "7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9AAB",
          "kind" : "macScreenSharing",
          "name" : "Příliš\/žluťoučký \"kůň\" 🐎\t\u0001",
          "pictureMode" : "highPerformance",
          "port" : 5901,
          "schema" : 1,
          "sharesClipboard" : false,
          "tunnel" : {
            "host" : "brana.example",
            "port" : 2222,
            "username" : "ssh"
          },
          "username" : "petr",
          "usesDeviceKey" : false,
          "usesFullResolution" : true
        }
        """;
    private const string SwiftSimple = """
        {
          "host" : "mac.local",
          "id" : "7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A01",
          "kind" : "macScreenSharing",
          "name" : "Domácí Mac",
          "pictureMode" : "standard",
          "port" : 5900,
          "schema" : 1,
          "sharesClipboard" : true,
          "username" : "jana"
        }
        """;
    private const string SimpleName = "7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A01.json";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");
    private readonly InMemorySecretStore _secrets = new();

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private ProfileStore Store() => new(_directory, _secrets);
    private void Put(string name, string content) { Directory.CreateDirectory(_directory); File.WriteAllText(Path.Combine(_directory, name), content); }
    private string Read(string name) => File.ReadAllText(Path.Combine(_directory, name));
    private static ConnectionProfile Decode(string json) => ProfileFile.Decode(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void ReadsWhatSwiftWrote()
    {
        Assert.Equal(new()
        {
            Id = new("7b0c6c0e-6e0b-4b55-9e0d-6b0c2e0c9a02"), Name = "Příliš/žluťoučký \"kůň\" 🐎\t\u0001", Host = "fe80::1", Port = 5901,
            Username = "petr", PictureMode = PictureMode.HighPerformance, Tunnel = new("brana.example", 2222, "ssh"), SharesClipboard = false,
            UsesFullResolution = true, UsesDeviceKey = false, ImportedKey = new("7b0c6c0e-6e0b-4b55-9e0d-6b0c2e0c9aab"),
        }, Decode(SwiftFull));
        Assert.Equal(new() { Id = new("7b0c6c0e-6e0b-4b55-9e0d-6b0c2e0c9a01"), Name = "Domácí Mac", Host = "mac.local", Username = "jana" }, Decode(SwiftSimple));
    }

    [Theory]
    [InlineData(SwiftFull)]
    [InlineData(SwiftSimple)]
    public void WritesTheSameFieldsInTheSameOrder(string swift)
    {
        var written = Encoding.UTF8.GetString(ProfileFile.Encode(Decode(swift), null));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(swift), JsonNode.Parse(written)));
        Assert.Equal(Names(swift), Names(written));

        static IEnumerable<string> Names(string json) => JsonNode.Parse(json)!.AsObject().Select(field => field.Key);
    }

    [Theory]
    [InlineData("windows", ProfileKind.Windows)]
    [InlineData("ssh", ProfileKind.Ssh)]
    public void KnowsEveryKind(string name, ProfileKind kind)
    {
        var profile = Decode(SwiftSimple.Replace("macScreenSharing", name));
        Assert.Equal(kind, profile.Kind);
        Assert.Contains($"\"{name}\"", Encoding.UTF8.GetString(ProfileFile.Encode(profile, null)));
    }

    [Fact]
    public void SavesLoadsAndDeletes()
    {
        var store = Store();
        var changes = 0;
        store.Changed += () => changes++;
        var profile = new ConnectionProfile { Name = "Domácí Mac", Host = "mac.local", Username = "jana", Tunnel = new(Username: "jana") };
        store.Save(profile);
        Assert.Equal([profile], Store().Profiles);
        Assert.Equal($"{profile.Id.ToString().ToUpperInvariant()}.json", Path.GetFileName(Assert.Single(Directory.GetFiles(_directory))));
        store.Delete(profile.Id);
        Assert.Empty(Store().Profiles);
        Assert.Empty(store.Profiles);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void LeavesDamagedNewerAndMisnamedFilesAlone()
    {
        const string newer = """{"schema": 99, "id": "x"}""";
        Put(SimpleName, SwiftSimple);
        Put("novy.json", newer);
        Put("rozbity.json", "rozbité");
        Put("kopie.json", SwiftSimple);
        Put("poznamka.txt", "nic");
        var store = Store();
        Assert.Equal("Domácí Mac", Assert.Single(store.Profiles).Name);
        Assert.Equal(["kopie.json", "novy.json", "rozbity.json"], store.UnreadableFiles);
        Assert.Equal(newer, Read("novy.json"));
        Assert.Equal("rozbité", Read("rozbity.json"));
    }

    /// <summary>Položka z novější verze není poškozená. Poškozená se za novější vydávat nesmí a kopie pod jiným jménem položka není.</summary>
    [Fact]
    public void TellsNewerFilesFromDamagedOnes()
    {
        string Name(int number) => $"00000000-0000-4000-8000-{number:D12}.json";
        string Item(int number, string from, string to) => SwiftSimple.Replace(SimpleName[..^5], Name(number)[..^5]).Replace(from, to);
        Put(Name(1), Item(1, "\"schema\" : 1", "\"schema\" : 99"));
        Put(Name(2), Item(2, "\"macScreenSharing\"", "\"budouci\""));
        // Neznámý druh bez adresy, nesmyslný druh a cizí číslo.
        Put(Name(3), Item(3, "\"macScreenSharing\"", "\"budouci\"").Replace("\"host\"", "\"hostitel\""));
        Put(Name(4), Item(4, "\"macScreenSharing\"", "\"\""));
        Put(Name(5), Item(6, "\"macScreenSharing\"", "\"budouci\""));
        Put("novy.json", """{"schema": 99}""");
        var store = Store();
        Assert.Empty(store.Profiles);
        Assert.Equal(6, store.UnreadableFiles.Count);
        Assert.Equal([Name(1), Name(2)], store.NewerFiles.Order());
        Assert.Null(Texts.NewerItems(0));
        Assert.Equal("2 položky jsou z novější verze. Aktualizuj aplikaci.", Texts.NewerItems(2));
    }

    [Theory]
    [InlineData("order", true), InlineData("favorite", true), InlineData("look", true), InlineData("folder", true)]
    [InlineData("name", false), InlineData("port", false), InlineData("check", false)]
    public void PlacementAndLookDoNotChangeTheConnection(string change, bool isSame)
    {
        var profile = ConnectionProfile.Create(ProfileKind.Ssh) with { Host = "pi", Username = "pi" };
        Assert.Equal(isSame, profile.ConnectsLike(change switch
        {
            "order" => profile with { Order = 5 },
            "favorite" => profile with { IsFavorite = true },
            "look" => profile with { Icon = "server", Color = "red" },
            "folder" => profile with { Folder = Guid.NewGuid() },
            "name" => profile with { Name = "Jinak" },
            "port" => profile with { Port = 23 },
            _ => profile with { SkipsServerCheck = true },
        }));
    }

    [Fact]
    public void NeverOverwritesANewerFile()
    {
        Put(SimpleName, SwiftSimple);
        var store = Store();
        _secrets.Save(store.Profiles[0].Id, new("jana", "heslo", "mac.local:5900"));
        var newer = SwiftSimple.Replace("\"schema\" : 1", "\"schema\" : 3");
        Put(SimpleName, newer);
        Assert.Throws<NewerProfileException>(() => store.Save(store.Profiles[0] with { Host = "jiny" }));
        Assert.Equal(newer, Read(SimpleName));
        Assert.NotNull(_secrets.Load(store.Profiles[0].Id));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public void UnknownFieldsSurvive()
    {
        Put(SimpleName, SwiftSimple.Replace("\"username\"", "\"budouci\": {\"b\": [1.50, null, \"č\"]}, \"velke\": 123456789012345678901234567890, \"tunnel\": {\"host\": \"\", \"port\": 22, \"username\": \"a\", \"skok\": true}, \"username\""));
        var store = Store();
        store.Save(store.Profiles[0] with { Name = "Nové", Tunnel = store.Profiles[0].Tunnel! with { Port = 2222 } });
        using var saved = JsonDocument.Parse(Read(SimpleName));
        Assert.Equal("[1.50, null, \"č\"]".Replace(" ", ""), saved.RootElement.GetProperty("budouci").GetProperty("b").GetRawText().Replace(" ", "").Replace("\n", ""));
        Assert.Equal("123456789012345678901234567890", saved.RootElement.GetProperty("velke").GetRawText());
        Assert.True(saved.RootElement.GetProperty("tunnel").GetProperty("skok").GetBoolean());
        Assert.Equal(2222, saved.RootElement.GetProperty("tunnel").GetProperty("port").GetInt32());
        Assert.Equal("Nové", saved.RootElement.GetProperty("name").GetString());

        store.Save(store.Profiles[0] with { Tunnel = null });
        Assert.DoesNotContain("tunnel", Read(SimpleName));
        Assert.Contains("budouci", Read(SimpleName));
    }

    [Theory]
    [InlineData("\"port\" : 5900", "\"port\" : 70000")]
    [InlineData("\"port\" : 5900", "\"port\" : \"5900\"")]
    [InlineData("\"port\" : 5900,", "")]
    [InlineData("\"standard\"", "\"8k\"")]
    [InlineData("\"mac.local\"", "null")]
    [InlineData("\"mac.local\"", "1")]
    [InlineData("\"username\" : \"jana\"", "\"tunnel\" : 1, \"username\" : \"jana\"")]
    [InlineData("\"username\" : \"jana\"", "\"username\" : \"jana\", \"username\" : \"petr\"")]
    [InlineData("7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A01", "nic")]
    [InlineData("\"schema\" : 1", "\"schema\" : \"1\"")]
    public void RejectsNonsense(string old, string changed) => Assert.Throws<InvalidDataException>(() => Decode(SwiftSimple.Replace(old, changed)));

    [Fact]
    public void AnUnknownKindIsFromANewerVersion() => Assert.Throws<NewerProfileException>(() => Decode(SwiftSimple.Replace("macScreenSharing", "neznamy")));

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    public void RejectsWhatIsNotAProfile(string json) => Assert.Throws<InvalidDataException>(() => Decode(json));

    [Fact]
    public void NullOptionalFieldsAreMissing()
    {
        var profile = Decode(SwiftSimple.Replace("\"username\"", "\"tunnel\" : null, \"usesDeviceKey\" : null, \"username\""));
        Assert.Null(profile.Tunnel);
        Assert.Null(profile.UsesDeviceKey);
    }

    [Fact]
    public void AFailedWriteLeavesTheOldFile()
    {
        if (OperatingSystem.IsWindows()) return;
        Put(SimpleName, SwiftSimple);
        var store = Store();
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.ThrowsAny<UnauthorizedAccessException>(() => store.Save(store.Profiles[0] with { Name = "x" }));
            Assert.Equal(SwiftSimple, Read(SimpleName));
            Assert.Equal("Domácí Mac", store.Profiles[0].Name);
        }
        finally { File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void SortsLikeFinder()
    {
        var store = Store();
        foreach (var name in new[] { "Mac 10", "mac 2", "Mac 1" }) store.Save(new() { Name = name, Host = "h" });
        Assert.Equal(["Mac 1", "mac 2", "Mac 10"], store.Profiles.Select(profile => profile.DisplayName));
    }

    [Fact]
    public void ChangingTheTargetForgetsThePassword()
    {
        var store = Store();
        var profile = new ConnectionProfile { Name = "Mac", Host = "a", Username = "jana" };
        var saved = new SavedCredentials("jana", "tajné", profile.Server);
        store.Save(profile);
        _secrets.Save(profile.Id, saved);
        store.Save(profile with { Name = "Jiný název", Host = "A" });
        Assert.Equal(saved, _secrets.Load(profile.Id));
        store.Save(profile with { Host = "b" });
        Assert.Null(_secrets.Load(profile.Id));
        store.Save(profile with { Username = "žofie" });
        _secrets.Save(profile.Id, saved);
        store.Save(profile with { Username = "z\u030Cofie" });
        Assert.Equal(saved, _secrets.Load(profile.Id));
        _secrets.Save(profile.Id, saved);
        store.Save(profile with { Host = "b", Username = "petr" });
        Assert.Null(_secrets.Load(profile.Id));
        _secrets.Save(profile.Id, saved);
        store.Delete(profile.Id);
        Assert.Null(_secrets.Load(profile.Id));
    }

    [Fact]
    public void KnowsWhenItIsComplete()
    {
        var mac = new ConnectionProfile { Host = "mac" };
        Assert.True(mac.IsComplete);
        Assert.False(new ConnectionProfile().IsComplete);
        Assert.False((mac with { Port = 0 }).IsComplete);
        Assert.False((mac with { Tunnel = new() }).IsComplete);
        Assert.True((mac with { Tunnel = new(Username: "a") }).IsComplete);
        Assert.False((mac with { Kind = ProfileKind.Ssh }).IsComplete);
        Assert.Equal("[fe80::1]:5900", (mac with { Host = "FE80::1" }).Server);
        Assert.Equal(new() { Id = mac.Id, Name = "a b", Host = "mac", Username = "jana", Tunnel = new("x", 1, "y") },
            (mac with { Name = " a b\n", Host = "\tmac ", Username = "jana\u00A0", Tunnel = new(" x", 1, "y ") }).Trimmed());
        // Mezera nulové šířky z webu, i zamíchaná mezi obyčejné. Uvnitř textu zůstane.
        Assert.Equal(new() { Id = mac.Id, Name = "a\u200Bb", Host = "mac", Username = "jana", Tunnel = new("x", 1, "y") },
            (mac with { Name = "\u200Ba\u200Bb \u200B\n", Host = "\u200B mac", Username = "jana\u200B", Tunnel = new("x\u200B", 1, "\u200By") }).Trimmed());
        Assert.False((mac with { Host = " \u200B " }).Trimmed().IsComplete);
    }

    [Fact]
    public void DefaultsPerKind()
    {
        var ssh = ConnectionProfile.Create(ProfileKind.Ssh) with { Host = "pi" };
        Assert.Equal(22, ssh.Port);
        Assert.False(ssh.IsComplete);
        Assert.True((ssh with { Username = "pi" }).IsComplete);
        Assert.Equal(new("pi", 22), ssh.IdentityServer);
        Assert.True((ssh with { Port = 2222 }).InvalidatesPassword(ssh));
        Assert.True((ssh with { Username = "root" }).InvalidatesPassword(ssh));
        Assert.True((ssh with { Kind = ProfileKind.Windows }).InvalidatesPassword(ssh));
        Assert.True(ssh.InvalidatesPassword(ssh with { Kind = ProfileKind.MacScreenSharing }));
        Assert.False((ssh with { Name = "Jiný název" }).InvalidatesPassword(ssh));
        // Háček jako samostatný znak je pořád tentýž účet, velikost písmen a chybějící háček ne.
        var accent = ssh with { Username = "žofie" };
        Assert.False((ssh with { Username = "z\u030Cofie" }).InvalidatesPassword(accent));
        Assert.False(accent.InvalidatesPassword(ssh with { Username = "z\u030Cofie" }));
        foreach (var other in new[] { "Žofie", "zofie", "", "\uD800" }) Assert.True((ssh with { Username = other }).InvalidatesPassword(accent));

        var windows = ConnectionProfile.Create(ProfileKind.Windows) with { Host = "pc" };
        Assert.Equal(3389, windows.Port);
        Assert.True(windows.IsComplete);
        Assert.Equal(new("pc", 3389), windows.IdentityServer);

        var mac = ConnectionProfile.Create(ProfileKind.MacScreenSharing) with { Host = "mac" };
        Assert.Equal(5900, mac.Port);
        Assert.Null(mac.IdentityServer);
        Assert.Equal(new("mac", 22), (mac with { Tunnel = new(Username: "a") }).IdentityServer);
        Assert.Equal(new("brana", 2222), (mac with { Tunnel = new("brana", 2222, "a") }).IdentityServer);
    }

    [Fact]
    public void RemembersTheLoginMethod()
    {
        var profile = ConnectionProfile.Create(ProfileKind.Ssh) with { Host = "pi", Username = "pi" };
        Assert.Equal(new SshLoginMethod.Password(), profile.SshLogin);
        var id = Guid.NewGuid();
        profile = profile with { SshLogin = new SshLoginMethod.ImportedKey(id) };
        var json = Encoding.UTF8.GetString(ProfileFile.Encode(profile, null));
        Assert.Contains($"\"importedKey\": \"{id.ToString().ToUpperInvariant()}\"", json);
        Assert.Equal(new SshLoginMethod.ImportedKey(id), Decode(json).SshLogin);
        profile = profile with { SshLogin = new SshLoginMethod.DeviceKey() };
        json = Encoding.UTF8.GetString(ProfileFile.Encode(profile, Encoding.UTF8.GetBytes(json)));
        Assert.Contains("\"usesDeviceKey\": true", json);
        Assert.DoesNotContain("importedKey", json);
        Assert.Equal(profile, Decode(json));
        profile = profile with { SshLogin = new SshLoginMethod.Password() };
        Assert.Equal((null, null), (profile.UsesDeviceKey, profile.ImportedKey));
    }

    [Fact]
    public void SecretsStayOutOfText()
    {
        Assert.DoesNotContain("tajné", new SavedCredentials("jana", "tajné", "mac").ToString());
        Assert.DoesNotContain("assword", string.Join(" ", typeof(ConnectionProfile).GetProperties().Select(property => property.Name)));
    }
}
