using System.Text.Json;

namespace RemoteApps.Kit.Tests;

public class SharedFolderTests
{
    private static readonly ConnectionProfile Computer = new() { Kind = ProfileKind.Windows, Host = "PC.example.com", Port = 3389 };
    private static readonly Dictionary<Guid, SharedFolder> Folders = new() { [Computer.Id] = new(@"C:\Přenos", "pc.example.com:3389") };

    [Fact]
    public void BelongsToOneConnection()
    {
        Assert.Equal(@"C:\Přenos", SharedFolder.Of(Computer, Folders)?.Path);
        Assert.NotNull(SharedFolder.Of(Computer with { Name = "Jiný název", Username = "jana" }, Folders));
        Assert.Null(SharedFolder.Of(Computer with { Id = Guid.NewGuid() }, Folders));
        Assert.Null(SharedFolder.Of(Computer, null));
    }

    /// <summary>Import smí stávajícímu připojení změnit adresu i druh. K souborům se tím cizí počítač nedostane.</summary>
    [Fact]
    public void DoesNotFollowTheConnectionToAnotherComputer()
    {
        Assert.Null(SharedFolder.Of(Computer with { Host = "192.0.2.1" }, Folders));
        Assert.Null(SharedFolder.Of(Computer with { Port = 3390 }, Folders));
        foreach (var kind in new[] { ProfileKind.MacScreenSharing, ProfileKind.Ssh, ProfileKind.Web }) Assert.Null(SharedFolder.Of(Computer with { Kind = kind }, Folders));
    }

    [Fact]
    public void OnlyAFolderOnADriveLetterCanBeShared()
    {
        foreach (var path in new[] { @"C:\", @"D:\Přenos", @"z:\a\b" }) Assert.True(SharedFolder.IsSupported(path), path);
        foreach (var path in new[] { "", "C:", "C:Přenos", @"\\server\slozka", @"\\?\C:\a", "/tmp", @"1:\a", "C:\\a\0b" }) Assert.False(SharedFolder.IsSupported(path), path);
    }

    /// <summary>Tak ji ukládá nastavení.</summary>
    [Fact]
    public void SurvivesBeingSaved()
    {
        var loaded = JsonSerializer.Deserialize<IReadOnlyDictionary<Guid, SharedFolder>>(JsonSerializer.Serialize<IReadOnlyDictionary<Guid, SharedFolder>>(Folders));
        Assert.Equal(Folders[Computer.Id], SharedFolder.Of(Computer, loaded));
    }
}
