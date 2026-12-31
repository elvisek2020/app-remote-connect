using System.Text.Json.Nodes;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public sealed class KnownServersTests : IDisposable
{
    // Skutečný výstup HostKeyFileStore ze Swiftu.
    private const string Swift = """
        {
          "[fe80::1]:22" : {
            "algorithm" : "ssh-ed25519",
            "fingerprint" : "SHA256:a\/b+c",
            "keyData" : "+\/8B"
          },
          "mac.local:22" : {
            "algorithm" : "ssh-ed25519",
            "fingerprint" : "SHA256:abc",
            "keyData" : "AQID"
          }
        }
        """;

    private static readonly Endpoint Server = new("Mac.local", 22);
    private static readonly KnownServer Key = new("ssh-ed25519", [1, 2, 3], "SHA256:abc");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");
    private string FilePath => Path.Combine(_directory, "known-hosts.json");

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private KnownServersFile Store(string? content = null)
    {
        if (content is not null)
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(FilePath, content);
        }
        return new(FilePath);
    }

    private static void AssertSame(KnownServer expected, KnownServer? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal((expected.Algorithm, expected.Fingerprint), (actual.Algorithm, actual.Fingerprint));
        Assert.Equal(expected.KeyData, actual.KeyData);
    }

    [Fact]
    public void PersistsAndForgets()
    {
        Assert.Null(Store().Find(Server));
        Store().Remember(Server, Key);
        AssertSame(Key, Store().Find(new("mac.local", 22)));
        Assert.Null(Store().Find(new("mac.local", 2222)));
        Store().Forget(Server);
        Assert.Null(Store().Find(Server));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public void ReadsAndWritesWhatSwiftDoes()
    {
        var store = Store(Swift);
        AssertSame(Key, store.Find(Server));
        AssertSame(new("ssh-ed25519", [0xFB, 0xFF, 1], "SHA256:a/b+c"), store.Find(new("FE80::1", 22)));
        store.Remember(Server, Key);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Swift), JsonNode.Parse(File.ReadAllText(FilePath))));
    }

    [Theory]
    [InlineData("poškozeno")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"mac.local:22": null}""")]
    [InlineData("""{"mac.local:22": {"algorithm": "ssh-ed25519", "keyData": "AQID"}}""")]
    [InlineData("""{"mac.local:22": {"algorithm": null, "keyData": "AQID", "fingerprint": "x"}}""")]
    [InlineData("""{"mac.local:22": {"algorithm": "a", "keyData": "%", "fingerprint": "x"}}""")]
    public void ADamagedFileNeverLooksLikeAnUnknownServer(string content)
    {
        var store = Store(content);
        Assert.NotNull(store.Find(Server));
        Assert.NotNull(store.Find(new("jiny", 1)));
        store.Remember(Server, Key);
        Assert.Equal(content, File.ReadAllText(FilePath));
        // Vědomé zapomenutí úložiště opraví a poškozený soubor nechá stranou.
        store.Forget(Server);
        Assert.Null(store.Find(Server));
        store.Remember(Server, Key);
        AssertSame(Key, Store().Find(Server));
        var aside = Assert.Single(Directory.GetFiles(_directory), file => file != FilePath);
        Assert.StartsWith("known-hosts.damaged-", Path.GetFileName(aside));
        Assert.Equal(content, File.ReadAllText(aside));
    }

    [Fact]
    public void AnUnreadableFileCountsAsDamaged()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Store(Swift);
        File.SetUnixFileMode(FilePath, UnixFileMode.None);
        Assert.Equal("?", store.Find(Server)!.Algorithm);
    }

    [Fact]
    public void AFailedWriteOnlyMeansAskingAgain()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Store(Swift);
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            store.Remember(new("novy", 22), Key);
            Assert.Null(store.Find(new("novy", 22)));
            Assert.Throws<UnauthorizedAccessException>(() => store.Forget(Server));
            AssertSame(Key, store.Find(Server));
        }
        finally { File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void ManyThreadsLoseNothing()
    {
        var store = Store();
        Parallel.For(0, 60, number => store.Remember(new("server", (ushort)(number + 1)), Key));
        Assert.All(Enumerable.Range(1, 60), port => Assert.NotNull(store.Find(new("server", (ushort)port))));
    }

    [Fact]
    public void MemoryStore()
    {
        var store = new InMemoryKnownServers();
        store.Remember(Server, Key);
        Assert.Same(Key, store.Find(new("mac.LOCAL", 22)));
        store.Forget(Server);
        Assert.Null(store.Find(Server));
    }
}
