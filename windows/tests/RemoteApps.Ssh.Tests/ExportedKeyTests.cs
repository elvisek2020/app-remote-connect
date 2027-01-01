using RemoteApps.Kit;

namespace RemoteApps.Ssh.Tests;

/// <summary>Klíč z exportu musí projít stejnou kontrolou jako ruční import.</summary>
public sealed class ExportedKeyTests
{
    private static ExportedKey Export(KeyFactory.Sample sample, bool withPassphrase = true)
    {
        var (file, publicLine, _) = KeyFactory.Make(sample);
        var parts = publicLine.Split(' ');
        return new(Guid.NewGuid(), " Můj klíč ", parts[0], Convert.FromBase64String(parts[1]), file, withPassphrase && sample.Passphrase.Length > 0 ? sample.Passphrase : null);
    }

    [Theory, MemberData(nameof(KeyFileTests.AllSamples), MemberType = typeof(KeyFileTests))]
    public void AcceptsWhatManualImportDoes(int index)
    {
        var sample = KeyFactory.Samples[index];
        var exported = Export(sample);
        var key = SshKeyFiles.Check(exported)!;
        Assert.Equal((exported.Id, "Můj klíč", exported.Algorithm, false), (key.Info.Id, key.Info.Name, key.Info.Algorithm, key.Info.AsksForPassphrase));
        Assert.Equal(exported.PublicKey, key.Info.PublicKey);
        Assert.Equal(exported.Passphrase, key.Passphrase);
        Assert.NotNull(SshKeyFiles.Parse(key.File).Open(sample.Passphrase));

        if (sample.Passphrase.Length == 0) return;
        Assert.Null(SshKeyFiles.Check(exported with { Passphrase = "jiné" }));
        // Prázdné heslo je totéž jako žádné.
        foreach (var none in new[] { null, "" })
        {
            var locked = SshKeyFiles.Check(exported with { Passphrase = none })!;
            Assert.True(locked.Info.AsksForPassphrase);
            Assert.Null(locked.Passphrase);
            Assert.Equal(exported.Algorithm, locked.Info.Algorithm);
            Assert.Equal(exported.PublicKey, locked.Info.PublicKey);
            Assert.NotNull(SshKeyFiles.Parse(locked.File).Open(sample.Passphrase));
        }
    }

    [Fact]
    public void ThePublicKeyHasToMatch()
    {
        ExportedKey plain = Export(KeyFactory.Plain), locked = Export(KeyFactory.Encrypted, withPassphrase: false), other = Export(KeyFactory.Plain), pem = Export(KeyFactory.EncryptedPem, withPassphrase: false);
        foreach (var key in new[] { plain, locked })
        {
            Assert.NotNull(SshKeyFiles.Check(key));
            // OpenSSH má veřejný klíč čitelný i bez hesla, takže se podvržený pozná vždycky.
            Assert.Null(SshKeyFiles.Check(key with { PublicKey = other.PublicKey }));
            Assert.Null(SshKeyFiles.Check(key with { PublicKey = [] }));
            // Druh se bere z klíče, ne z údaje vedle něj.
            Assert.Equal("ssh-ed25519", SshKeyFiles.Check(key with { Algorithm = "ssh-rsa" })!.Info.Algorithm);
        }
        // Zašifrovaný PEM veřejný klíč neprozradí; údaj musí aspoň sedět sám se sebou.
        Assert.NotNull(SshKeyFiles.Check(pem));
        Assert.Null(SshKeyFiles.Check(pem with { PublicKey = [0, 0, 0, 7, .. "ssh-dss"u8, 0, 0, 0, 1, 1] }));
        Assert.Null(SshKeyFiles.Check(pem with { PublicKey = [0, 0, 0, 7, .. "ssh-rsa"u8] }));
        // Heslo navíc u nešifrovaného klíče se neukládá.
        Assert.Null(SshKeyFiles.Check(plain with { Passphrase = "navíc" })!.Passphrase);
        foreach (var junk in new byte[][] { [], [1, 2, 3], new byte[70_000], [.. "ssh-ed25519 AAAA"u8] }) Assert.Null(SshKeyFiles.Check(plain with { File = junk }));
    }

    [Theory, InlineData("sample.remoteapps", 6, 4), InlineData("sample-2.remoteapps", 13, 7)]
    public async Task ReadsKeysFromTheSharedFixture(string name, int profiles, int passwords)
    {
        var folder = Directory.CreateTempSubdirectory("ra-export-");
        try
        {
            string? sample = null;
            for (var parent = new DirectoryInfo(AppContext.BaseDirectory); parent is not null && !File.Exists(sample); parent = parent.Parent)
                sample = Path.Combine(parent.FullName, "testing", "export", name);
            var (secrets, keys) = (new InMemorySecretStore(), new InMemorySshKeyStore());
            var plan = await ImportPlan.OpenAsync(ExportFile.ReadFile(sample!), "Příliš žluťoučký kůň", SshKeyFiles.Check,
                new(folder.FullName, secrets, keys));
            Assert.False(plan.Preview(false).Skipped.ContainsKey(ImportSkip.Key));
            var result = plan.Apply(false);
            Assert.Equal((profiles, 2, passwords), (result.Added, result.Keys, result.Passwords));
            foreach (var info in keys.List())
            {
                var key = keys.Load(info.Id)!;
                Assert.Equal(info.PublicKey, SshKeyFile.Algorithm(SshKeyFiles.Parse(key.File).Open(key.Passphrase)).Data);
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
