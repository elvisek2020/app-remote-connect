using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit.Tests;

public sealed class SettingsFileTests : IDisposable
{
    /// <summary>Tvar jako skutečné volby: zámek mezi vším ostatním.</summary>
    private sealed record Options
    {
        public double TextSize { get; init; } = 14;
        public bool LocksApplication { get; init; }
        public IReadOnlyDictionary<Guid, SharedFolder>? SharedFolders { get; init; }
    }

    private static readonly Options Saved = new() { TextSize = 18, LocksApplication = true };

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");
    private readonly string _path;
    private readonly SettingsFile _file;

    public SettingsFileTests()
    {
        _path = Path.Combine(_directory, "settings.json");
        _file = new(_path) { Delays = [TimeSpan.FromMilliseconds(1)] };
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private string[] Copies => [.. Directory.GetFiles(_directory, "settings.damaged-*.json").Select(File.ReadAllText)];

    private void Put(string content)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(_path, content);
    }

    [Fact]
    public void AMissingFileIsNothingStrange()
    {
        Assert.Equal((new Options(), SettingsProblem.None), (_file.Load<Options>(), _file.Problem));
        Assert.True(_file.Save(Saved));
        Assert.Equal((Saved, SettingsProblem.None), (_file.Load<Options>(), _file.Problem));
        Assert.Empty(Copies);
        Assert.Null(SettingsProblem.None.Text());
    }

    /// <summary>Jediné pole s nečekaným typem nesmí vypnout zámek.</summary>
    [Fact]
    public void AnErrorElsewhereDoesNotTurnOffTheLock()
    {
        const string content = """{"TextSize": "velký", "LocksApplication": true, "SharedFolders": {"nesmysl": 1}, "Budoucí": [1]}""";
        Put(content);
        Assert.Equal((new Options { LocksApplication = true }, SettingsProblem.Partial), (_file.Load<Options>(), _file.Problem));
        Assert.Equal([content], Copies);
        // Příště už je soubor v pořádku a zámek v něm pořád je.
        Assert.Equal((new Options { LocksApplication = true }, SettingsProblem.None), (_file.Load<Options>(), _file.Problem));
        Assert.Single(Copies);
    }

    [Theory, InlineData(""), InlineData("{\"LocksApplication\": tr"), InlineData("null"), InlineData("[]"), InlineData("\0\0\0\0")]
    public void ADamagedFileIsSetAside(string content)
    {
        Put(content);
        Assert.Equal((new Options(), SettingsProblem.Damaged), (_file.Load<Options>(), _file.Problem));
        Assert.Equal([content], Copies);
        Assert.Contains("zámek", _file.Problem.Text());
        Assert.True(_file.Save(Saved));
        Assert.Equal((Saved, SettingsProblem.None), (_file.Load<Options>(), _file.Problem));
    }

    /// <summary>Instalace a odinstalace o poškozeném souboru nic neřeknou, takže ho musí nechat aplikaci, která to udělá.</summary>
    [Theory, InlineData("{\"LocksApplication\": tr", SettingsProblem.Damaged), InlineData("{\"LocksApplication\": \"ano\", \"TextSize\": 18}", SettingsProblem.Partial)]
    public void PeekingLeavesADamagedFileAlone(string content, SettingsProblem problem)
    {
        Put(content);
        for (var attempt = 0; attempt < 2; attempt++) Assert.Equal((false, problem), (_file.Peek<Options>().LocksApplication, _file.Problem));
        Assert.False(_file.Save(Saved));
        Assert.Equal((content, 0), (File.ReadAllText(_path), Copies.Length));
        _file.Load<Options>();
        Assert.Equal(problem, _file.Problem);
        Assert.Single(Copies);
        Assert.True(_file.Save(Saved));
        Assert.Equal((Saved, SettingsProblem.None), (_file.Peek<Options>(), _file.Problem));
        Assert.True(_file.Save(new Options()));
    }

    /// <summary>Soubor, který jen nejde otevřít, je nejspíš v pořádku. Výchozí volby ho nesmějí přepsat.</summary>
    [Fact]
    public void AFileThatCannotBeOpenedIsNotOverwritten()
    {
        // Složka na místě souboru se otevřít nedá na žádném systému.
        Directory.CreateDirectory(_path);
        Assert.Equal((new Options(), SettingsProblem.Unavailable), (_file.Load<Options>(), _file.Problem));
        Assert.False(_file.Save(Saved));
        Directory.Delete(_path);
        Put(JsonSerializer.Serialize(Saved));
        Assert.False(_file.Save(new Options()));
        Assert.True((bool)JsonNode.Parse(File.ReadAllText(_path))!["LocksApplication"]!);
        Assert.Equal((Saved, SettingsProblem.None), (_file.Load<Options>(), _file.Problem));
    }

    /// <summary>Jiný program soubor jen na chvíli drží.</summary>
    [Fact]
    public async Task AShortWaitIsEnough()
    {
        Put(JsonSerializer.Serialize(Saved));
        var file = new SettingsFile(_path) { Delays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 250)] };
        Task<Options> loading;
        await using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            loading = Task.Run(file.Load<Options>);
            await Task.Delay(100);
            Assert.False(loading.IsCompleted);
        }
        Assert.Equal((Saved, SettingsProblem.None), (await loading, file.Problem));
    }
}
