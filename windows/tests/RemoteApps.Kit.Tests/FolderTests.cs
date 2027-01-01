using System.Text;
using System.Text.Json;

namespace RemoteApps.Kit.Tests;

public sealed class FolderTests : IDisposable
{
    private const string Home = """
        {
          "color" : "green",
          "icon" : "home",
          "id" : "7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A01",
          "name" : "Domácí síť",
          "schema" : 1
        }
        """;
    private const string HomeName = "7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A01.json";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private FolderStore Store() => new(_directory);
    private void Put(string name, string content) { Directory.CreateDirectory(_directory); File.WriteAllText(Path.Combine(_directory, name), content); }
    private string Read(string name) => File.ReadAllText(Path.Combine(_directory, name));
    private static Folder Decode(string json) => FolderFile.Decode(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void ReadsAndWritesTheSharedFormat()
    {
        var folder = Decode(Home);
        Assert.Equal(new() { Id = new("7b0c6c0e-6e0b-4b55-9e0d-6b0c2e0c9a01"), Name = "Domácí síť", Icon = "home", Color = "green" }, folder);
        Assert.Equal(Home.Replace(" :", ":"), Encoding.UTF8.GetString(FolderFile.Encode(folder, null)));
    }

    [Fact]
    public void SavesLoadsAndDeletes()
    {
        var store = Store();
        var changes = 0;
        store.Changed += () => changes++;
        var folder = new Folder { Name = "Práce" };
        store.Delete(folder.Id);
        store.Save(folder);
        Assert.Equal([folder], Store().Folders);
        Assert.Equal($"{folder.Id.ToString().ToUpperInvariant()}.json", Path.GetFileName(Assert.Single(Directory.GetFiles(_directory))));
        store.Save(folder with { Name = "Domov" });
        Assert.Equal("Domov", Assert.Single(store.Folders).Name);
        store.Delete(folder.Id);
        Assert.Empty(Store().Folders);
        Assert.Empty(store.Folders);
        Assert.Equal(4, changes);
    }

    [Fact]
    public void LeavesDamagedNewerAndMisnamedFilesAlone()
    {
        const string newer = """{"schema": 99, "id": "x"}""";
        Put(HomeName, Home);
        Put("novy.json", newer);
        Put("rozbity.json", "rozbité");
        Put("kopie.json", Home);
        var store = Store();
        Assert.Equal("Domácí síť", Assert.Single(store.Folders).Name);
        Assert.Equal(["kopie.json", "novy.json", "rozbity.json"], store.UnreadableFiles);
        Assert.Equal(newer, Read("novy.json"));
        Assert.Equal("rozbité", Read("rozbity.json"));
    }

    [Fact]
    public void NeverOverwritesANewerFile()
    {
        Put(HomeName, Home);
        var store = Store();
        var newer = Home.Replace("\"schema\" : 1", "\"schema\" : 2");
        Put(HomeName, newer);
        Assert.Contains("Složku", Assert.Throws<NewerProfileException>(() => store.Save(store.Folders[0] with { Name = "x" })).Message);
        Assert.Equal(newer, Read(HomeName));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public void UnknownFieldsAndLooksSurvive()
    {
        Put(HomeName, Home.Replace("\"green\"", "\"duhova\"").Replace("\"home\"", "\"raketa\"").Replace("\"name\"", "\"budouci\": {\"b\": [1.50, null]}, \"name\""));
        var store = Store();
        var folder = Assert.Single(store.Folders);
        Assert.Equal(("folder", "blue"), (folder.KnownIcon.Name, folder.KnownColor.Name));
        store.Save(folder with { Name = "Nové" });
        using var saved = JsonDocument.Parse(Read(HomeName));
        Assert.Equal("duhova", saved.RootElement.GetProperty("color").GetString());
        Assert.Equal("raketa", saved.RootElement.GetProperty("icon").GetString());
        Assert.Equal("Nové", saved.RootElement.GetProperty("name").GetString());
        Assert.Equal("1.50", saved.RootElement.GetProperty("budouci").GetProperty("b")[0].GetRawText());
    }

    [Theory]
    [InlineData("\"Domácí síť\"", "\"\"")]
    [InlineData("\"Domácí síť\"", "\" Domov\"")]
    [InlineData("\"Domácí síť\"", "null")]
    [InlineData("\"Domácí síť\"", "1")]
    [InlineData("\"color\" : \"green\",", "")]
    [InlineData("\"color\" : \"green\"", "\"color\" : \"green\", \"color\" : \"red\"")]
    [InlineData("\"schema\" : 1", "\"schema\" : \"1\"")]
    [InlineData("7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A01", "nic")]
    public void RejectsNonsense(string old, string changed) => Assert.Throws<InvalidDataException>(() => Decode(Home.Replace(old, changed)));

    [Theory]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("a ", false)]
    [InlineData("\u200B", false)]
    [InlineData("a\u200B", false)]
    [InlineData("a\u200Bb", true)]
    public void ChecksTheName(string name, bool isValid) => Assert.Equal(isValid, Folder.IsNameValid(name));

    [Fact]
    public void CountsCharactersTheUserSees()
    {
        // Rodina a písmeno s háčkem z více kódů jsou pro uživatele jeden znak.
        Assert.True(Folder.IsNameValid(string.Concat(Enumerable.Repeat("👨‍👩‍👧", 30)) + string.Concat(Enumerable.Repeat("c\u030C", 30))));
        Assert.False(Folder.IsNameValid(new('a', 61)));
    }

    [Fact]
    public void AFailedWriteLeavesTheOldFile()
    {
        if (OperatingSystem.IsWindows()) return;
        Put(HomeName, Home);
        var store = Store();
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.ThrowsAny<UnauthorizedAccessException>(() => store.Save(store.Folders[0] with { Name = "x" }));
            Assert.Equal(Home, Read(HomeName));
            Assert.Equal("Domácí síť", store.Folders[0].Name);
        }
        finally { File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void SortsLikeFinder()
    {
        var store = Store();
        var changes = 0;
        store.Changed += () => changes++;
        store.Together(() => { foreach (var name in new[] { "Patro 10", "patro 2", "Patro 1" }) store.Save(new() { Name = name }); });
        Assert.Equal(["Patro 1", "patro 2", "Patro 10"], store.Folders.Select(folder => folder.Name));
        Assert.Equal(1, changes);
    }

    /// <summary>Tabulky v docs/FORMAT.md musí sedět s kódem do písmene.</summary>
    [Fact]
    public void MatchesTheTablesInTheDocument()
    {
        var text = File.ReadAllText(Fixture.Path("docs", "FORMAT.md"));
        Assert.Contains($"Ikony: {string.Join(", ", Folder.Icons.Select(icon => $"`{icon.Name}`"))}.", text);
        Assert.Contains(string.Join(", ", Folder.Colors.Select(color => $"`{color.Name}` {color.Light:X6} / {color.Dark:X6}")) + ".", text);
    }

    [Fact]
    public void AMissingFolderIsKeptInTheProfile()
    {
        var folder = Guid.NewGuid();
        var profile = new ConnectionProfile { Host = "mac", Folder = folder };
        var json = Encoding.UTF8.GetString(ProfileFile.Encode(profile, null));
        Assert.Contains($"\"folder\": \"{folder.ToString().ToUpperInvariant()}\"", json);
        Assert.Equal(profile, ProfileFile.Decode(Encoding.UTF8.GetBytes(json)));
        Assert.DoesNotContain("folder", Encoding.UTF8.GetString(ProfileFile.Encode(profile with { Folder = null }, Encoding.UTF8.GetBytes(json))));
    }
}

/// <summary>Soubory společné pro obě aplikace.</summary>
internal static class Fixture
{
    public const string Password = "Příliš žluťoučký kůň";

    public static string Path(params string[] parts)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = System.IO.Path.Combine([folder.FullName, .. parts]);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    public static string Sample => Path("testing", "export", "sample.remoteapps");
    /// <summary>Totéž s vnořenými složkami, přístupovými údaji a tunely.</summary>
    public static string Sample2 => Path("testing", "export", "sample-2.remoteapps");
    /// <summary>Odkazy, tmux, vlastní ikony, neověřovaný server a pole z budoucna, platné i neplatné.</summary>
    public static string Sample3 => Path("testing", "export", "sample-3.remoteapps");
}
