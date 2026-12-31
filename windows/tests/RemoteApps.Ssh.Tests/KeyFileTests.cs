using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RemoteApps.Kit;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace RemoteApps.Ssh.Tests;

public sealed class KeyFileTests
{
    public static TheoryData<int> AllSamples => [.. Enumerable.Range(0, KeyFactory.Samples.Length)];

    private static SshKeyProblem Problem(Action action) => Assert.Throws<SshKeyImportException>(action).Problem;
    private static SshKeyProblem Problem(byte[] file) => Problem(() => SshKeyFiles.Parse(file));
    private static SshKeyProblem Problem(string file) => Problem(Encoding.UTF8.GetBytes(file));

    [Theory, MemberData(nameof(AllSamples))]
    public void ReadsEveryCommonFormat(int index)
    {
        var sample = KeyFactory.Samples[index];
        var (data, publicLine, fingerprint) = KeyFactory.Make(sample);
        var file = SshKeyFiles.Parse(data);
        Assert.Equal(sample.Passphrase.Length > 0, file.IsEncrypted);
        var key = file.Unlock(" Můj klíč ", sample.Passphrase, savePassphrase: true);
        Assert.Equal(publicLine.Trim().Split(' ')[..2], key.Info.AuthorizedKeysLine().Split(' ')[..2]);
        Assert.Equal(fingerprint, key.Info.Fingerprint());
        Assert.Equal("Můj klíč", key.Info.Name);
        Assert.False(key.Info.AsksForPassphrase);
        Assert.Equal(sample.Passphrase.Length == 0 ? null : sample.Passphrase, key.Passphrase);

        // Podpis se ověřuje jen veřejnou částí, takže tenhle test nevěří ničemu, co spočítal soukromý klíč.
        var signed = "zpráva"u8.ToArray();
        var signature = SshKeyFile.Algorithm(SshKeyFiles.Parse(key.File).Open(sample.Passphrase)).Sign(signed);
        Assert.True(Verifier(key.Info).VerifySignature(signed, signature));

        if (!file.IsEncrypted) return;
        foreach (var wrong in new[] { null, "", "jiné" })
            Assert.Equal(SshKeyProblem.Passphrase, Problem(() => file.Unlock("", wrong, true)));
        var unsaved = file.Unlock("", sample.Passphrase, savePassphrase: false);
        Assert.Null(unsaved.Passphrase);
        Assert.True(unsaved.Info.AsksForPassphrase);
        Assert.Equal("SSH klíč", unsaved.Info.Name);
    }

    private static KeyHostAlgorithm Verifier(SshKeyInfo info)
    {
        var data = new SshKeyData(info.PublicKey);
        Key key = info.Algorithm switch { "ssh-ed25519" => new ED25519Key(data), "ssh-rsa" => new RsaKey(data), _ => new EcdsaKey(data) };
        return key is RsaKey rsa ? new("rsa-sha2-256", rsa, new Renci.SshNet.Security.Cryptography.RsaDigitalSignature(rsa, HashAlgorithmName.SHA256)) : new(info.Algorithm, key);
    }

    /// <summary>Co se s textem stane při kopírování, posílání a ukládání na Windows.</summary>
    [Theory, InlineData(0), InlineData(13), InlineData(15)]
    public void SurvivesCopying(int index)
    {
        var sample = KeyFactory.Samples[index];
        var (data, _, fingerprint) = KeyFactory.Make(sample);
        var text = Encoding.UTF8.GetString(data);
        string[] variants =
        [
            text.Replace("\n", "\r\n"), text.Trim('\n'), "\uFEFF" + text,
            // Klíč uložený na jednom řádku, třeba v proměnné prostředí.
            text.Contains("Proc-Type") ? text : Regex.Replace(text, "([^-])\n([^-])", "$1$2"),
            "Tady je klíč:\n\n" + text + "\nMěj se", string.Join('\n', text.Split('\n').Select(line => $"  {line} ")),
        ];
        foreach (var variant in variants)
            Assert.Equal(fingerprint, SshKeyFiles.Parse(Encoding.UTF8.GetBytes(variant)).Unlock("", sample.Passphrase, false).Info.Fingerprint());
    }

    private static byte[] Field(params ReadOnlySpan<byte> value)
    {
        var field = new byte[4 + value.Length];
        BinaryPrimitives.WriteInt32BigEndian(field, value.Length);
        value.CopyTo(field.AsSpan(4));
        return field;
    }

    private static byte[] Field(string value) => Field(Encoding.UTF8.GetBytes(value));

    private static byte[] Number(uint value)
    {
        var field = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(field, value);
        return field;
    }

    private static string Pem(string kind, byte[] data) => $"-----BEGIN {kind}-----\n{Convert.ToBase64String(data)}\n-----END {kind}-----";

    [Fact]
    public void ExplainsWhatIsWrong()
    {
        var (data, publicLine, _) = KeyFactory.Make(KeyFactory.Plain);
        Assert.Equal(SshKeyProblem.PublicKey, Problem(publicLine));
        Assert.Equal(SshKeyProblem.PublicKey, Problem("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----"));
        Assert.Equal(SshKeyProblem.Putty, Problem("PuTTY-User-Key-File-3: ssh-ed25519\r\nEncryption: none"));
        Assert.Equal(SshKeyProblem.TooLarge, Problem(new byte[70000]));
        Assert.Equal(SshKeyProblem.NotAKey, Problem(data[..^60]));
        foreach (var junk in new byte[][] { [], [0xFF, 0, 1], [.. "ahoj"u8] }) Assert.Equal(SshKeyProblem.NotAKey, Problem(junk));
        Assert.Equal(SshKeyProblem.Damaged, Problem("-----BEGIN OPENSSH PRIVATE KEY-----\nAAAA\n-----END OPENSSH PRIVATE KEY-----"));
        Assert.Equal(SshKeyProblem.Unsupported, Problem("-----BEGIN DSA PRIVATE KEY-----\nAAAA\n-----END DSA PRIVATE KEY-----"));
        var rubbish = SshKeyFiles.Parse("-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----"u8);
        Assert.Equal(SshKeyProblem.Unsupported, Problem(() => rubbish.Unlock("", null, false)));
        Assert.Contains("PuTTYgen", Assert.Throws<SshKeyImportException>(() => SshKeyFiles.Parse("PuTTY-User-Key-File-2: x"u8)).Message);
    }

    /// <summary>Klíč z YubiKey bez zařízení vyrobit nejde, stačí jeho hlavička.</summary>
    [Fact]
    public void ReadsTheHeaderBeforeTheLibraryDoes()
    {
        void Check(SshKeyProblem expected, string algorithm, string cipher = "none", string kdf = "none", byte[]? options = null)
        {
            byte[] file = [.. "openssh-key-v1\0"u8, .. Field(cipher), .. Field(kdf), .. Field(options ?? []), .. Number(1), .. Field(Field(algorithm))];
            Assert.Equal(expected, Problem(Pem("OPENSSH PRIVATE KEY", file)));
        }
        Check(SshKeyProblem.HardwareKey, "sk-ssh-ed25519@openssh.com");
        Check(SshKeyProblem.Unsupported, "ssh-dss", "aes256-ctr", "bcrypt", [.. Field("sůl"), .. Number(16)]);
        foreach (var options in new byte[][] { [], [.. Field(""), .. Number(16)], [.. Field("sůl"), .. Number(0)], Field("sůl") })
            Check(SshKeyProblem.Damaged, "ssh-ed25519", "aes256-ctr", "bcrypt", options);
        foreach (var rounds in new uint[] { 100_000, uint.MaxValue })
            Check(SshKeyProblem.TooSlow, "ssh-ed25519", "aes256-ctr", "bcrypt", [.. Field("sůl"), .. Number(rounds)]);
    }

    /// <summary>Knihovna by klíč na cizí křivce vydávala za nistp256.</summary>
    [Theory, InlineData("secp256k1"), InlineData("secp224r1"), InlineData("brainpoolP256r1")]
    public void RefusesOtherCurves(string curve)
    {
        var pem = KeyFactory.Run("openssl", "ecparam", "-name", curve, "-genkey", "-noout");
        Assert.Equal(SshKeyProblem.Unsupported, Problem(() => SshKeyFiles.Parse(Encoding.UTF8.GetBytes(pem)).Unlock("", null, false)));
    }

    /// <summary>Počet kol odvození i použitou paměť si určuje soubor, takže by na něm šlo aplikaci zastavit.</summary>
    [Fact]
    public void RefusesExpensivePkcs8BeforeItStarts()
    {
        var folder = Directory.CreateTempSubdirectory("ra-klice-");
        try
        {
            var plain = Path.Combine(folder.FullName, "klic");
            File.WriteAllText(plain, KeyFactory.Run("openssl", "genpkey", "-algorithm", "ed25519"));
            byte[] Encrypt(params string[] options) =>
                Encoding.UTF8.GetBytes(KeyFactory.Run("openssl", ["pkcs8", "-topk8", "-in", plain, "-passout", "pass:heslo", .. options]));
            Assert.Equal(SshKeyProblem.TooSlow, Problem(Encrypt("-iter", (SshKeyFile.MostPbkdf2Rounds + 1).ToString())));
            Assert.Equal(SshKeyProblem.Unsupported, Problem(Encrypt("-scrypt")));
            Assert.Equal("ssh-ed25519", SshKeyFiles.Parse(Encrypt("-iter", "600000")).Unlock("", "heslo", false).Info.Algorithm);
            Assert.Equal("ssh-ed25519", SshKeyFiles.Parse(Encrypt("-v1", "PBE-SHA1-3DES")).Unlock("", "heslo", false).Info.Algorithm);
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Nejdražší soubor, který ještě projde, se musí otevřít v rozumném čase.</summary>
    [Fact]
    public void TheMostExpensiveKeyStaysBearable()
    {
        var folder = Directory.CreateTempSubdirectory("ra-klice-");
        try
        {
            var path = Path.Combine(folder.FullName, "klic");
            KeyFactory.Run("ssh-keygen", "-q", "-t", "ed25519", "-N", "heslo", "-a", $"{SshKeyFile.MostBcryptRounds}", "-f", path);
            var file = SshKeyFiles.ReadFile(path);
            var clock = Stopwatch.StartNew();
            file.Unlock("", "heslo", false);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"{clock.Elapsed}");
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Poškozené a zákeřné soubory: vždycky srozumitelná chyba, nikdy pád ani dlouhé čekání.</summary>
    [Fact]
    public void GarbageNeverCrashesOrHangs()
    {
        var random = new Random(7);
        List<string> unexpected = [];
        List<(byte[] File, string Passphrase)> files = [.. new[] { 0, 1, 9, 12, 13, 14, 15, 17, 20, 22, 23, 25 }.Select(index => (KeyFactory.Make(KeyFactory.Samples[index]).File, KeyFactory.Samples[index].Passphrase))];
        void Try(byte[] file, string passphrase)
        {
            // Stejně malý zásobník, jaký má ve Windows hlavní vlákno; přetečení by shodilo celý test.
            var thread = new Thread(() => TryHere(file, passphrase), 1 << 20);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)), Encoding.UTF8.GetString(file));
        }
        void TryHere(byte[] file, string passphrase)
        {
            try { SshKeyFiles.Parse(file).Unlock("", passphrase, false); }
            catch (SshKeyImportException) { }
            catch (Exception error) { unexpected.Add($"{error}\n{Encoding.UTF8.GetString(file)}"); }
        }
        // SSH_FUZZ_ROUNDS prodlouží zkoušku, když se mění čtení souborů.
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("SSH_FUZZ_ROUNDS"), out var wanted) ? wanted : 500;
        for (var round = 0; round < rounds; round++)
        {
            var (original, passphrase) = files[round % files.Count];
            var text = Encoding.UTF8.GetString(original).Split('\n');
            var kind = text[0]["-----BEGIN ".Length..^5];
            var body = text[1..].TakeWhile(line => !line.StartsWith('-')).ToArray();
            var headers = body.Where(line => line.Contains(':')).ToArray();
            var data = Convert.FromBase64String(string.Concat(body.Where(line => !line.Contains(':'))));
            // Zašifrovaný obsah by po změně jen neprošel; zajímavé jsou hlavičky na začátku.
            var limit = passphrase.Length > 0 ? Math.Min(data.Length, 120) : data.Length;
            for (var change = random.Next(1, 5); change > 0; change--)
            {
                switch (random.Next(4))
                {
                    case 0: data[random.Next(limit)] = (byte)random.Next(256); break;
                    case 1: data[random.Next(limit)] ^= (byte)(1 << random.Next(8)); break;
                    case 2: data[random.Next(limit)] = 0xFF; break;
                    default: if (data.Length > 40 && random.Next(4) == 0) data = data[..random.Next(20, data.Length)]; limit = Math.Min(limit, data.Length); break;
                }
            }
            Try(Encoding.UTF8.GetBytes(string.Join('\n', [text[0], .. headers, .. headers.Length > 0 ? [""] : Array.Empty<string>(), Convert.ToBase64String(data), $"-----END {kind}-----"])), passphrase);
        }
        foreach (var kind in new[] { "PRIVATE KEY", "ENCRYPTED PRIVATE KEY", "RSA PRIVATE KEY", "EC PRIVATE KEY", "OPENSSH PRIVATE KEY" })
        {
            // Tisíce vnořených seznamů: rekurzivní čtečka by přetekla zásobník a shodila celou aplikaci.
            byte[] nested = [5, 0], indefinite = [.. Enumerable.Repeat<byte[]>([0x30, 0x80], 24000).SelectMany(pair => pair)];
            while (nested.Length < 48000)
                nested = nested.Length < 128 ? [0x30, (byte)nested.Length, .. nested] : [0x30, 0x82, (byte)(nested.Length >> 8), (byte)nested.Length, .. nested];
            foreach (var data in new[] { nested, indefinite, new byte[20000], RandomNumberGenerator.GetBytes(20000) }) Try(Encoding.UTF8.GetBytes(Pem(kind, data)), "heslo");
            // Totéž na místě, kam se dostane až čtení parametrů.
            byte[] Wrap(byte tag, byte[] content) => [tag, 0x82, (byte)(content.Length >> 8), (byte)content.Length, .. content];
            byte[] ed25519 = [6, 3, 0x2B, 0x65, 0x70];
            Try(Encoding.UTF8.GetBytes(Pem(kind, Wrap(0x30, [2, 1, 0, .. Wrap(0x30, [.. ed25519, .. nested]), .. Wrap(4, [5, 0])]))), "heslo");
            Try(Encoding.UTF8.GetBytes(Pem(kind, Wrap(0x30, [2, 1, 0, .. Wrap(0x30, ed25519), .. Wrap(4, nested)]))), "heslo");
        }
        Assert.Empty(unexpected);
    }

    [Fact]
    public void AFileThatIsTooLargeIsNotReadWhole()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var file = File.OpenWrite(path)) file.SetLength(3L << 30);
            Assert.Equal(SshKeyProblem.TooLarge, Problem(() => SshKeyFiles.ReadFile(path)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ImportSavesOnlyNewKeys()
    {
        var keys = new InMemorySshKeyStore();
        var file = SshKeyFiles.Parse(KeyFactory.Make(KeyFactory.Encrypted).File);
        await Assert.ThrowsAsync<SshKeyImportException>(() => SshKeyFiles.ImportAsync(keys, file, "Žaneta", "špatně", true));
        Assert.Empty(keys.List());
        var info = await SshKeyFiles.ImportAsync(keys, file, "Žaneta", KeyFactory.Czech, savePassphrase: true);
        Assert.Equal(info, Assert.Single(keys.List()));
        Assert.Equal(KeyFactory.Czech, keys.Load(info.Id)!.Passphrase);
        var error = await Assert.ThrowsAsync<SshKeyImportException>(() => SshKeyFiles.ImportAsync(keys, file, "Jiný", KeyFactory.Czech, true));
        Assert.Equal(SshKeyProblem.Duplicate, error.Problem);
        Assert.Contains("Žaneta", error.Message);
        // Zašifrovaný soubor zůstává zašifrovaný a heslo se neobjeví v textu.
        Assert.Equal(SshKeyProblem.Passphrase, Problem(() => SshKeyFiles.Parse(keys.Load(info.Id)!.File).Open("")));
        Assert.DoesNotContain(KeyFactory.Czech, keys.Load(info.Id)!.ToString());
    }

    // Klíč tohoto počítače

    [Fact]
    public void DeviceKeyIsCreatedOnceAndSurvivesStorage()
    {
        var keys = new InMemorySshKeyStore();
        Assert.Null(keys.LoadDeviceKey());
        var lines = new string[8];
        Parallel.For(0, lines.Length, index => lines[index] = SshKeyFiles.DeviceKeyLine(keys, "test na notebooku; rm -rf /"));
        Assert.Single(lines.Distinct());
        Assert.StartsWith("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI", lines[0]);
        Assert.EndsWith(" testnanotebookurm-rf", lines[0]);
        Assert.Contains(keys.LoadDeviceKey()!, unit => unit != 0);
        keys.SaveDeviceKey(new byte[5]);
        Assert.Throws<SecretStoreException>(() => SshKeyFiles.DeviceKeyLine(keys, ""));
    }

    /// <summary>Knihovna drží veřejný klíč jako číslo; nuly na začátku ani nejvyšší bit se nesmí ztratit.</summary>
    [Fact]
    public void EveryPublicKeyHasTheRightShape()
    {
        for (var number = 0; number < 600; number++)
        {
            var seed = SHA256.HashData(BitConverter.GetBytes(number));
            var keys = new InMemorySshKeyStore();
            keys.SaveDeviceKey(seed);
            var expected = new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(seed).GeneratePublicKey().GetEncoded();
            byte[] blob = [.. Field("ssh-ed25519"), .. Field(expected)];
            Assert.Equal($"ssh-ed25519 {Convert.ToBase64String(blob)} pc", SshKeyFiles.DeviceKeyLine(keys, "pc"));
        }
    }

    // Na čem závisí zbytek

    [Fact]
    public void PinnedLibraryHasTheMembersWeNeed()
    {
        const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        Assert.Equal(typeof(System.Net.Sockets.Socket), typeof(Session).GetField("_socket", Hidden)!.FieldType);
        Assert.NotNull(typeof(Session).GetMethod("SendMessage", Hidden, [typeof(Renci.SshNet.Messages.Message)]));
        using var client = new SshClient("127.0.0.1", "nikdo", "nic");
        Assert.Null(SshInternals.Session(client));
    }

    [Fact]
    public void WeakAlgorithmsAreNotOffered()
    {
        var info = new ConnectionInfo("127.0.0.1", "nikdo", new NoneAuthenticationMethod("nikdo"));
        SshAlgorithms.Restrict(info, null);
        string[] offered = [.. info.KeyExchangeAlgorithms.Keys, .. info.Encryptions.Keys, .. info.HmacAlgorithms.Keys, .. info.HostKeyAlgorithms.Keys];
        Assert.DoesNotContain(offered, name => name.Contains("sha1") || name.Contains("md5") || name.Contains("cbc") || name.Contains("cert") || name is "ssh-rsa" or "ssh-dss");
        Assert.Equal(["none"], info.CompressionAlgorithms.Keys);
        Assert.Equal("ssh-ed25519", info.HostKeyAlgorithms.Keys.First());
        // Druh klíče, který server ukázal minule, má přednost.
        SshAlgorithms.Restrict(info, "ssh-rsa");
        Assert.Equal(["rsa-sha2-512", "rsa-sha2-256", "ssh-ed25519"], info.HostKeyAlgorithms.Keys.Take(3));
        SshAlgorithms.Restrict(info, "ecdsa-sha2-nistp384");
        Assert.Equal("ecdsa-sha2-nistp384", info.HostKeyAlgorithms.Keys.First());
    }

    [Fact]
    public void ServerTextIsShortAndPlain()
    {
        Assert.Equal("a [31mb c", SshFailures.Clean("a\u001b[31mb\nc\u0007"));
        Assert.Equal(301, SshFailures.Clean(new string('x', 5000)).Length);
    }
}
