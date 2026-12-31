namespace RemoteApps.Kit.Tests;

public sealed class SshKeyTests
{
    // Vyrobil ssh-keygen -t ed25519.
    private const string PublicKey = "AAAAC3NzaC1lZDI1NTE5AAAAINoNYcO8piInBDlufe0f5ipwjgICLqBVBpeeYLF3LSBL";
    private const string Fingerprint = "SHA256:vb814xf2l8qYTDmGZHg8HsskXmn535yW8G93l1SqEQE";

    private static SshKeyInfo Info(string name) => new(Guid.NewGuid(), name, "ssh-ed25519", Convert.FromBase64String(PublicKey), false);

    [Fact]
    public void FingerprintMatchesSshKeygen() => Assert.Equal(Fingerprint, Info("x").Fingerprint());

    [Theory]
    [InlineData("Můj klíč", "Můjklíč")]
    [InlineData("test na iPadu; rm -rf /", "testnaiPadurm-rf")]
    [InlineData("jana@pc_1.local", "jana@pc_1.local")]
    [InlineData("a\nssh-rsa AAAA", "assh-rsaAAAA")]
    [InlineData("$(`')\"", "RemoteApps")]
    [InlineData("", "RemoteApps")]
    [InlineData("u\u030A", "ů")]
    public void TheCommentIsHarmless(string name, string comment) =>
        Assert.Equal($"ssh-ed25519 {PublicKey} {comment}", Info(name).AuthorizedKeysLine());

    [Fact]
    public void RewrappingChangesOnlyTheLines()
    {
        static byte[] Bytes(params string[] lines) => System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lines));
        static string Line(char unit, int length) => new(unit, length);
        const string begin = "-----BEGIN RSA PRIVATE KEY-----", end = "-----END RSA PRIVATE KEY-----";
        string[] headers = ["Proc-Type: 4,ENCRYPTED", $"DEK-Info: AES-256-CBC,{Line('A', 90)}", "Comment: háček", ""];
        var expected = Bytes([begin, .. headers, Line('a', 64), Line('a', 6) + Line('b', 58), Line('b', 12) + "c+/=", end, ""]);
        Assert.Equal(expected, SshKeys.Rewrapped(Bytes([begin, .. headers, Line('a', 70), Line('b', 70), "c+/=", end, ""])));
        Assert.Equal(expected, SshKeys.Rewrapped(expected));
        // Co klíč není, zůstane, jak je.
        foreach (var other in new byte[][] { [], [1, 2, 0xFF], Bytes(Line('a', 70)) }) Assert.Same(other, SshKeys.Rewrapped(other));
    }

    [Fact]
    public void MemoryStore()
    {
        var store = new InMemorySshKeyStore();
        Assert.Empty(store.List());
        Assert.Null(store.LoadDeviceKey());
        var keys = new[] { "Klíč 10", "Žaneta", "klíč 2" }.Select(name => new StoredSshKey(Info(name), [1, 2], "tajné")).ToArray();
        foreach (var key in keys) store.Save(key);
        Assert.Equal(["klíč 2", "Klíč 10", "Žaneta"], store.List().Select(key => key.Name));
        Assert.Same(keys[1], store.Load(keys[1].Info.Id));
        Assert.DoesNotContain("tajné", keys[1].ToString());
        store.Delete(keys[1].Info.Id);
        store.Delete(keys[1].Info.Id);
        Assert.Null(store.Load(keys[1].Info.Id));
        byte[] seed = [1, 2, 3];
        store.SaveDeviceKey(seed);
        seed[0] = 9;
        Assert.Equal([1, 2, 3], store.LoadDeviceKey());
    }
}
