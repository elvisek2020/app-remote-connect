using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RemoteApps.Kit;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace RemoteApps.Ssh.Tests;

public sealed class KeyFileTests(Xunit.Abstractions.ITestOutputHelper log)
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
        Assert.Equal("Klíč", file.Unlock("\u200BKlíč \u200B", sample.Passphrase, true).Info.Name);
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
        foreach (var rounds in new uint[] { SshKeyFile.MostBcryptRounds + 1, 100_000, uint.MaxValue })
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

    /// <summary>Nejdražší soubor, který ještě projde, se musí otevřít v rozumném čase a mimo vlákno okna. Mez je stejná
    /// jako v aplikaci pro Apple, jinak by klíč z jejího exportu neprošel.</summary>
    [Fact]
    public async Task TheMostExpensiveKeyStaysBearable()
    {
        Assert.Equal(1000, SshKeyFile.MostBcryptRounds);
        var file = SshKeyFiles.Parse(KeyFactory.MakeWithRounds(SshKeyFile.MostBcryptRounds));
        var clock = Stopwatch.StartNew();
        var import = SshKeyFiles.ImportAsync(new InMemorySshKeyStore(), file, "", "heslo", false);
        // Kdyby se počítalo ve volajícím vlákně, vrátil by se až hotový import.
        Assert.False(import.IsCompleted);
        await import;
        log.WriteLine($"{SshKeyFile.MostBcryptRounds} kol: {clock.Elapsed.TotalSeconds:0.00} s");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"{clock.Elapsed}");
    }

    // Délka řádků

    /// <summary>Jak klíč ukládala dřívější verze.</summary>
    private static byte[] InLongLines(byte[] file)
    {
        var lines = Encoding.ASCII.GetString(file).Split('\n');
        var body = lines.Where(line => line.Length > 0 && !line.StartsWith('-') && !line.Contains(':')).ToArray();
        var first = Array.IndexOf(lines, body[0]);
        return Encoding.ASCII.GetBytes(string.Join('\n', [.. lines[..first], .. string.Concat(body).Chunk(70).Select(chunk => new string(chunk)), .. lines[(first + body.Length)..]]));
    }

    /// <summary>Klíč vložený do jednořádkového pole: z konců řádků uvnitř Base64 jsou mezery.</summary>
    private static byte[] WithSpaces(byte[] file)
    {
        var lines = Encoding.ASCII.GetString(file).Split('\n');
        var body = lines.Where(line => line.Length > 0 && !line.StartsWith('-') && !line.Contains(':')).ToArray();
        var first = Array.IndexOf(lines, body[0]);
        return Encoding.ASCII.GetBytes(string.Join('\n', [.. lines[..first], string.Join(' ', body), .. lines[(first + body.Length)..]]));
    }

    /// <summary>Uložený i exportovaný soubor musí otevřít i jiné programy, u klíčů s Proc-Type hlavně OpenSSL v aplikaci pro Apple.</summary>
    [Fact]
    public async Task OtherToolsOpenWhatIsStoredAndExported()
    {
        var folder = Directory.CreateTempSubdirectory("ra-klice-");
        try
        {
            var (secrets, keys) = (new InMemorySecretStore(), new InMemorySshKeyStore());
            var path = Path.Combine(folder.FullName, "klic");
            string Reads(string what, byte[] file, string passphrase, bool isOpenSsh)
            {
                File.WriteAllBytes(path, file);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Assert.True(Encoding.UTF8.GetString(file).Split('\n').All(line => line.Contains(':') || line.Length <= 64), what);
                return isOpenSsh ? KeyFactory.Run("ssh-keygen", "-y", "-P", passphrase, "-f", path) : KeyFactory.Run("openssl", "pkey", "-in", path, "-passin", "pass:" + passphrase, "-pubout");
            }

            (string What, byte[] File, string Passphrase)[] files =
            [
                .. KeyFactory.Traditional().Select(key => (key.What, key.File, "heslo")),
                .. KeyFactory.Samples.Select(sample => ($"{sample}", KeyFactory.Make(sample).File, sample.Passphrase)),
            ];
            Dictionary<Guid, (string What, string Passphrase, bool IsOpenSsh, string PublicKey)> expected = [];
            foreach (var (what, file, passphrase) in files)
            {
                var isOpenSsh = Encoding.ASCII.GetString(file).StartsWith("-----BEGIN OPENSSH", StringComparison.Ordinal);
                var stored = SshKeyFiles.Parse(file).Unlock(what, passphrase, savePassphrase: true);
                var publicKey = Reads(what, stored.File, passphrase, isOpenSsh);
                var old = InLongLines(stored.File);
                // Co je uložené po staru, se zalomí znovu už při čtení. Obsah ani hlavičky se nemění.
                Assert.Equal(stored.File, SshKeyFiles.Parse(old).Unlock(what, passphrase, true).File);
                Assert.Equal(stored.File, SshKeyFiles.Parse(WithSpaces(file)).Unlock(what, passphrase, true).File);
                Assert.Equal(Encoding.ASCII.GetString(file).ReplaceLineEndings("").TrimEnd(), Encoding.ASCII.GetString(stored.File).ReplaceLineEndings(""));
                keys.Save(stored with { File = old });
                expected[stored.Info.Id] = (what, passphrase, isOpenSsh, publicKey);
            }

            var (export, missing) = await ExportContent.ExportAsync(new(folder.FullName, secrets, keys), true, "dlouhé heslo");
            Assert.Empty(missing);
            using var content = JsonDocument.Parse(ExportFile.Parse(export).Decrypt("dlouhé heslo"));
            var exported = content.RootElement.GetProperty("keys").EnumerateArray().ToArray();
            Assert.Equal(expected.Count, exported.Length);
            foreach (var key in exported)
            {
                var (what, passphrase, isOpenSsh, publicKey) = expected[key.GetProperty("id").GetGuid()];
                Assert.Equal(publicKey, Reads(what, key.GetProperty("file").GetBytesFromBase64(), passphrase, isOpenSsh));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    // Soukromá část, která k veřejné nepatří

    /// <summary>Pole nešifrovaného klíče OpenSSH: veřejný klíč a soukromá část bez kontrolních čísel a výplně.</summary>
    private static (byte[] PublicKey, List<byte[]> Private) Take(KeyFactory.Sample sample)
    {
        var lines = Encoding.ASCII.GetString(KeyFactory.Make(sample).File).Split('\n');
        var rest = Convert.FromBase64String(string.Concat(lines.Where(line => !line.StartsWith('-'))))["openssh-key-v1\0".Length..];
        byte[] Next(ref byte[] from)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(from);
            var field = from[4..(4 + length)];
            from = from[(4 + length)..];
            return field;
        }
        for (var field = 0; field < 3; field++) Next(ref rest);
        rest = rest[4..];
        var publicKey = Next(ref rest);
        var secret = Next(ref rest)[8..];
        List<byte[]> fields = [];
        while (secret.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(secret) <= secret.Length - 4) fields.Add(Next(ref secret));
        return (publicKey, fields);
    }

    private static string OpenSsh(byte[] publicKey, IEnumerable<byte[]> fields)
    {
        List<byte> secret = [1, 2, 3, 4, 1, 2, 3, 4, .. fields.SelectMany(field => Field(field))];
        for (byte padding = 1; secret.Count % 8 != 0; padding++) secret.Add(padding);
        return Pem("OPENSSH PRIVATE KEY", [.. "openssh-key-v1\0"u8, .. Field("none"), .. Field("none"), .. Field(""), .. Number(1), .. Field(publicKey), .. Field([.. secret])]);
    }

    /// <summary>Ruční import i kontrola klíče z exportu musí skončit stejně.</summary>
    private static async Task RefusesAsDamaged(string what, string file, byte[] publicKey, string? passphrase = null)
    {
        var data = Encoding.ASCII.GetBytes(file);
        var keys = new InMemorySshKeyStore();
        var error = await Assert.ThrowsAsync<SshKeyImportException>(() => SshKeyFiles.ImportAsync(keys, SshKeyFiles.Parse(data), what, passphrase, true));
        Assert.True(error.Problem == SshKeyProblem.Damaged, $"{what}: {error.Problem}");
        Assert.Empty(keys.List());
        Assert.True(SshKeyFiles.Check(new(Guid.NewGuid(), what, "", publicKey, data, passphrase)) is null, what);
    }

    [Fact]
    public async Task AForeignPrivatePartIsDamage()
    {
        // Pole u RSA: druh, n, e, d, iqmp, p, q, poznámka; u ECDSA: druh, křivka, veřejný bod, d, poznámka.
        foreach (var (arguments, foreign) in new (string, int[][])[]
        {
            ("-t rsa -b 2048", [[3, 4, 5, 6], [3]]), ("-t ecdsa -b 256", [[3]]), ("-t ecdsa -b 384", [[3]]), ("-t ecdsa -b 521", [[3]]), ("-t ed25519", []),
        })
        {
            var ((mine, own), (theirs, other)) = (Take(new(arguments)), Take(new(arguments)));
            Assert.Equal(mine, SshKeyFiles.Parse(Encoding.ASCII.GetBytes(OpenSsh(mine, own))).Unlock("", null, false).Info.PublicKey);
            foreach (var fields in foreign)
                await RefusesAsDamaged($"{arguments}, cizí pole {string.Join(' ', fields)}", OpenSsh(mine, own.Select((field, index) => fields.Contains(index) ? other[index] : field)), mine);
            await RefusesAsDamaged($"{arguments}, cizí hlavička", OpenSsh(theirs, own), theirs);
        }
    }

    [Fact]
    public async Task AForeignPrivatePartInPemIsDamage()
    {
        // RSA: modul jednoho klíče a zbytek druhého.
        using RSA mine = RSA.Create(2048), other = RSA.Create(2048);
        RSAParameters own = mine.ExportParameters(true), foreign = other.ExportParameters(true);
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(0);
            foreach (var value in new[] { own.Modulus, own.Exponent, foreign.D, foreign.P, foreign.Q, foreign.DP, foreign.DQ, foreign.InverseQ }) writer.WriteInteger(new System.Numerics.BigInteger(value, isUnsigned: true, isBigEndian: true));
        }
        await RefusesAsDamaged("RSA", Pem("RSA PRIVATE KEY", writer.Encode()), [.. Field("ssh-rsa"), .. Field(own.Exponent), .. Field([0, .. own.Modulus!])]);

        // ECDSA: na konci obou formátů je nepovinný veřejný bod. OpenSSL mu věří, aplikace ho počítá ze soukromé části.
        foreach (var (curve, length) in new[] { ("P-256", 65), ("P-384", 97), ("P-521", 133) })
        {
            string Make() => KeyFactory.Run("openssl", "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:" + curve);
            byte[] Der(string pem) => Convert.FromBase64String(string.Concat(pem.Split('\n').Where(line => !line.StartsWith('-'))));
            byte[] first = Der(Make()), second = Der(Make());
            var mixed = Pem("PRIVATE KEY", [.. first[..^length], .. second[^length..]]);
            foreach (var point in new[] { first, second })
            {
                byte[] publicKey = [.. Field("ecdsa-sha2-nistp" + curve[2..]), .. Field("nistp" + curve[2..]), .. Field(point[^length..])];
                await RefusesAsDamaged($"PKCS#8 {curve}", mixed, publicKey);
                await RefusesAsDamaged($"PKCS#8 {curve} s heslem", Encrypted(mixed), publicKey, "heslo");
                var inner = new AsnReader(Der(mixed), AsnEncodingRules.DER).ReadSequence();
                inner.ReadInteger();
                inner.ReadSequence().ReadObjectIdentifier();
                // Křivka je v PKCS#8 jen venku, takže se do starého formátu musí doplnit.
                var old = new AsnReader(inner.ReadOctetString(), AsnEncodingRules.DER).ReadSequence();
                writer.Reset();
                using (writer.PushSequence())
                {
                    writer.WriteInteger(old.ReadInteger());
                    writer.WriteOctetString(old.ReadOctetString());
                    using (writer.PushSequence(new(TagClass.ContextSpecific, 0)))
                        writer.WriteObjectIdentifier(curve switch { "P-256" => "1.2.840.10045.3.1.7", "P-384" => "1.3.132.0.34", _ => "1.3.132.0.35" });
                    writer.WriteEncodedValue(old.ReadEncodedValue().Span);
                }
                await RefusesAsDamaged($"PEM {curve}", Pem("EC PRIVATE KEY", writer.Encode()), publicKey);
            }
        }
    }

    private static string Encrypted(string pkcs8)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, pkcs8);
            return KeyFactory.Run("openssl", "pkcs8", "-topk8", "-in", path, "-passout", "pass:heslo");
        }
        finally { File.Delete(path); }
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
    public void PinnedLibraryHasTheFileOperationsWeNeed()
    {
        using var client = new SftpClient("127.0.0.1", "nikdo", "nic");
        Assert.Null(SshInternals.Files(client));
        // Bez spojení stačí, že se zavolá ta pravá metoda: se zrušeným čekáním hned skončí.
        var files = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SftpClient).Assembly.GetType("Renci.SshNet.Sftp.SftpSession", throwOnError: true)!);
        var cancelled = new CancellationToken(true);
        Assert.All(new Task[]
        {
            SshInternals.OpenDirectory(files, "/a", cancelled), SshInternals.ReadDirectory(files, [1], cancelled), SshInternals.Close(files, [1], cancelled),
            SshInternals.Attributes(files, "/a", cancelled), SshInternals.CreateDirectory(files, "/a", cancelled), SshInternals.RemoveFile(files, "/a", cancelled),
            SshInternals.RemoveDirectory(files, "/a", cancelled), SshInternals.Rename(files, "/a", "/b", cancelled), SshInternals.Resolve(files, "/a", cancelled),
        }, task => Assert.True(task.IsCanceled));
        Assert.Throws<NotSupportedException>(() => SshInternals.Replace(files, "/a", "/b"));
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
