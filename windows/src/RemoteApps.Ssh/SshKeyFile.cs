using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.OpenSsl;
using RemoteApps.Kit;
using Renci.SshNet;
using Renci.SshNet.Security;
using Renci.SshNet.Security.Cryptography;

namespace RemoteApps.Ssh;

/// <summary>Soubor se soukromým klíčem před importem.</summary>
public sealed class SshKeyFile
{
    /// <summary>Kolik kol odvození klíče z hesla je ještě únosných; tolik jich trvá pár vteřin. ssh-keygen jich dává 24.</summary>
    internal const int MostBcryptRounds = 500;
    /// <summary>Totéž pro PBKDF2, kde je jedno kolo mnohem rychlejší. OpenSSL jich dává 2048.</summary>
    internal const int MostPbkdf2Rounds = 2_000_000;

    private const string OpenSsh = "OPENSSH PRIVATE KEY", Pkcs8 = "PRIVATE KEY", EncryptedPkcs8 = "ENCRYPTED PRIVATE KEY";

    private readonly string _kind;
    /// <summary>Jen část s klíčem, s jednotnými konci a délkou řádků.</summary>
    private readonly byte[] _contents;

    private SshKeyFile(string kind, byte[] contents, bool isEncrypted) => (_kind, _contents, IsEncrypted) = (kind, contents, isEncrypted);

    /// <summary>Bez hesla ho nejde otevřít.</summary>
    public bool IsEncrypted { get; }

    internal static SshKeyFile Parse(ReadOnlySpan<byte> file)
    {
        if (file.Length > SshKeyFiles.Largest) throw new SshKeyImportException(SshKeyProblem.TooLarge);
        // Kopírováním a posíláním přibývají mezery, znak BOM i cizí konce řádků.
        string[] lines = [.. Encoding.UTF8.GetString(file).ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim().Trim('\uFEFF', '\0').Trim())];
        var start = Array.FindIndex(lines, line => line.StartsWith("-----BEGIN ", StringComparison.Ordinal) && line.EndsWith("PRIVATE KEY-----", StringComparison.Ordinal));
        var end = start < 0 ? -1 : Array.IndexOf(lines, lines[start].Replace("BEGIN", "END"), start);
        if (end < 0)
        {
            throw new SshKeyImportException(
                lines.Any(line => line.StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal)) ? SshKeyProblem.Putty
                : lines.Any(IsPublicKey) ? SshKeyProblem.PublicKey
                : SshKeyProblem.NotAKey);
        }

        var kind = lines[start]["-----BEGIN ".Length..^"-----".Length];
        string[] headers = [.. lines[(start + 1)..end].Where(line => line.Contains(':'))];
        var base64 = Base64(lines[start..(end + 1)]);
        var isEncrypted = kind switch
        {
            OpenSsh => InspectOpenSsh(base64),
            Pkcs8 => false,
            EncryptedPkcs8 => InspectEncryptedPkcs8(base64),
            "RSA PRIVATE KEY" or "EC PRIVATE KEY" => headers.Any(line => line.StartsWith("Proc-Type:", StringComparison.Ordinal) && line.Contains("ENCRYPTED")),
            _ => throw new SshKeyImportException(SshKeyProblem.Unsupported),
        };
        // Knihovna čte jen řádky do 80 znaků; klíč uložený na jednom řádku by odmítla.
        var body = base64.Chunk(70).Select(chunk => new string(chunk));
        string[] text = [lines[start], .. headers, .. headers.Length > 0 ? [""] : Array.Empty<string>(), .. body, lines[end], ""];
        return new(kind, Encoding.UTF8.GetBytes(string.Join('\n', text)), isEncrypted);
    }

    /// <summary>Obsah bez prvního a posledního řádku a bez hlaviček jako „DEK-Info:“.</summary>
    private static string Base64(string[] lines) => string.Concat(lines.Where(line => !line.StartsWith('-') && !line.Contains(':')));

    private static bool IsPublicKey(string line) =>
        (line.StartsWith("ssh-", StringComparison.Ordinal) || line.StartsWith("ecdsa-sha2-", StringComparison.Ordinal) || line.StartsWith("sk-", StringComparison.Ordinal)) && line.Contains(" AAAA")
        || line.StartsWith("-----BEGIN ", StringComparison.Ordinal) && line.EndsWith("PUBLIC KEY-----", StringComparison.Ordinal)
        || line == "---- BEGIN SSH2 PUBLIC KEY ----";

    /// <summary>Nešifrovaný začátek formátu OpenSSH: jestli je klíč zašifrovaný a jestli ho má smysl otevírat.</summary>
    private static bool InspectOpenSsh(string base64)
    {
        string cipher, kdf, algorithm;
        int saltLength = 0;
        uint rounds = 0;
        try
        {
            ReadOnlySpan<byte> rest = Convert.FromBase64String(base64), magic = "openssh-key-v1\0"u8;
            if (!rest.StartsWith(magic)) throw new FormatException();
            rest = rest[magic.Length..];
            cipher = Encoding.UTF8.GetString(Field(ref rest));
            kdf = Encoding.UTF8.GetString(Field(ref rest));
            var options = Field(ref rest);
            if (Number(ref rest) != 1) throw new FormatException();
            var key = Field(ref rest);
            algorithm = Encoding.UTF8.GetString(Field(ref key));
            if (options.Length > 0)
            {
                saltLength = Field(ref options).Length;
                rounds = Number(ref options);
            }
        }
        catch (Exception error) when (error is FormatException or ArgumentOutOfRangeException)
        {
            throw new SshKeyImportException(SshKeyProblem.Damaged);
        }
        if (algorithm.StartsWith("sk-", StringComparison.Ordinal)) throw new SshKeyImportException(SshKeyProblem.HardwareKey);
        if (algorithm == "ssh-dss") throw new SshKeyImportException(SshKeyProblem.Unsupported);
        if (cipher == "none") return false;
        if (kdf != "bcrypt" || saltLength == 0 || rounds == 0) throw new SshKeyImportException(SshKeyProblem.Damaged);
        if (rounds > MostBcryptRounds) throw new SshKeyImportException(SshKeyProblem.TooSlow);
        return true;
    }

    private static uint Number(ref ReadOnlySpan<byte> rest)
    {
        var value = BinaryPrimitives.ReadUInt32BigEndian(rest);
        rest = rest[4..];
        return value;
    }

    private static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> rest)
    {
        var length = Number(ref rest);
        if (length > rest.Length) throw new FormatException();
        var field = rest[..(int)length];
        rest = rest[(int)length..];
        return field;
    }

    private static bool InspectEncryptedPkcs8(string base64)
    {
        int rounds;
        try { (_, rounds) = Protection(Convert.FromBase64String(base64)); }
        catch (Exception error) when (error is FormatException or AsnContentException) { throw new SshKeyImportException(SshKeyProblem.Damaged); }
        if (rounds > MostPbkdf2Rounds) throw new SshKeyImportException(SshKeyProblem.TooSlow);
        return true;
    }

    /// <summary>Čím je PKCS#8 zašifrované. Počet kol je z cizího souboru, takže se musí znát dřív, než se začne počítat.</summary>
    private static (bool IsPkcs12, int Rounds) Protection(byte[] der)
    {
        var protection = new AsnReader(der, AsnEncodingRules.BER).ReadSequence().ReadSequence();
        var scheme = protection.ReadObjectIdentifier();
        var parameters = protection.ReadSequence();
        if (scheme == PkcsObjectIdentifiers.IdPbeS2.Id)
        {
            var derivation = parameters.ReadSequence();
            // Jiné odvození, třeba scrypt, si samo říká i o paměť.
            if (derivation.ReadObjectIdentifier() != PkcsObjectIdentifiers.IdPbkdf2.Id) throw new SshKeyImportException(SshKeyProblem.Unsupported);
            parameters = derivation.ReadSequence();
        }
        parameters.ReadOctetString();
        var rounds = parameters.TryReadInt32(out var count) ? count : int.MaxValue;
        return rounds > 0 ? (scheme.StartsWith("1.2.840.113549.1.12.", StringComparison.Ordinal), rounds) : throw new FormatException();
    }

    /// <summary>Otevře klíč a připraví ho k uložení.</summary>
    internal StoredSshKey Unlock(string name, string? passphrase, bool savePassphrase)
    {
        name = name.Trim();
        var key = Open(passphrase);
        try
        {
            return new(
                new(Guid.NewGuid(), name.Length == 0 ? "SSH klíč" : name, key.ToString()!, Algorithm(key).Data, IsEncrypted && !savePassphrase),
                _contents, IsEncrypted && savePassphrase ? passphrase : null);
        }
        finally { SshKeyFiles.Clear(key); }
    }

    /// <summary>Jeden podpis na klíč: každý další by server počítal jako neúspěšný pokus. U RSA umí SHA-256 všichni,
    /// kdo umějí SHA-512, opačně to neplatí (Dropbear).</summary>
    internal static HostAlgorithm Algorithm(Key key) =>
        key is RsaKey rsa
            ? new KeyHostAlgorithm(SshAlgorithms.RsaSha256, rsa, new RsaDigitalSignature(rsa, HashAlgorithmName.SHA256))
            : new KeyHostAlgorithm(key.ToString()!, key);

    /// <exception cref="SshKeyImportException">U zašifrovaného klíče nejspíš špatné heslo.</exception>
    internal Key Open(string? passphrase)
    {
        if (IsEncrypted && string.IsNullOrEmpty(passphrase)) throw new SshKeyImportException(SshKeyProblem.Passphrase);
        try
        {
            if (_kind != OpenSsh) return LoadPem(passphrase);
            using var stream = new MemoryStream(_contents, writable: false);
            return new PrivateKeyFile(stream, passphrase).Key;
        }
        catch (Exception)
        {
            // Soubor je cizí a knihovna na něm může selhat jakkoli. Její chyba by mohla nést kus obsahu, proto se zahodí.
            throw new SshKeyImportException(IsEncrypted ? SshKeyProblem.Passphrase : SshKeyProblem.Unsupported);
        }
    }

    /// <summary>PEM a PKCS#8 čte BouncyCastle. SSH.NET z Ed25519 v PKCS#8 udělá jiný klíč a nerozumí křivce zapsané čísly
    /// místo jménem, jak to dělá ssh-keygen na Macu.</summary>
    private Key LoadPem(string? passphrase)
    {
        using var reader = new PemReader(new StreamReader(new MemoryStream(_contents, writable: false)), IsEncrypted ? new Passphrase(PasswordFor(passphrase!)) : null);
        var parsed = reader.ReadObject();
        return (parsed is AsymmetricCipherKeyPair pair ? pair.Private : parsed) switch
        {
            Ed25519PrivateKeyParameters key => new ED25519Key(key.GetEncoded()),
            RsaPrivateCrtKeyParameters key => new RsaKey(
                Integer(key.Modulus), Integer(key.PublicExponent), Integer(key.Exponent), Integer(key.P), Integer(key.Q), Integer(key.QInv)),
            ECPrivateKeyParameters key => LoadNist(key),
            _ => throw new NotSupportedException(),
        };
    }

    private static Key LoadNist(ECPrivateKeyParameters key)
    {
        foreach (var (name, standard) in new[] { ("nistp256", "P-256"), ("nistp384", "P-384"), ("nistp521", "P-521") })
        {
            var nist = ECNamedCurveTable.GetByName(standard);
            if (!nist.Curve.Equals(key.Parameters.Curve) || !nist.G.Equals(key.Parameters.G) || !nist.N.Equals(key.Parameters.N)) continue;
            return new EcdsaKey(name, nist.G.Multiply(key.D).Normalize().GetEncoded(compressed: false), key.D.ToByteArrayUnsigned());
        }
        throw new NotSupportedException();
    }

    private static BigInteger Integer(Org.BouncyCastle.Math.BigInteger value) => new(value.ToByteArrayUnsigned(), isUnsigned: true, isBigEndian: true);

    /// <summary>BouncyCastle bere u hesla z každého znaku jen spodní bajt, takže se mu dají rovnou bajty UTF-8. PKCS#12 má
    /// vlastní kódování a to dělá správně.</summary>
    private char[] PasswordFor(string passphrase)
    {
        var isPkcs12 = _kind == EncryptedPkcs8 && Protection(Convert.FromBase64String(Base64(Encoding.ASCII.GetString(_contents).Split('\n')))).IsPkcs12;
        return isPkcs12 ? passphrase.ToCharArray() : Encoding.Latin1.GetChars(Encoding.UTF8.GetBytes(passphrase));
    }

    private sealed class Passphrase(char[] value) : IPasswordFinder
    {
        public char[] GetPassword() => value;
    }
}
