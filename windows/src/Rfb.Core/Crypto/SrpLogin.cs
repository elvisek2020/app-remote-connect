// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCrypto/SRPLogin.swift, DiffieHellmanLogin.swift), upraveno pro RemoteApps.

using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Rfb.Core.Wire;

namespace Rfb.Core.Crypto;

public enum SrpError
{
    CredentialTooLong,
    /// <summary>Mac nabídl něco, co klient odmítá: jinou grupu, degenerovaný klíč, jiný hash nebo nesmyslný počet iterací.</summary>
    InvalidParameters,
    /// <summary>Důkaz serveru nesedí. Kdo odpověděl, není ten Mac, nebo se účet během přihlášení změnil.</summary>
    ServerNotAuthenticated,
}

public sealed class SrpException(SrpError error, string message) : Exception(message)
{
    public SrpError Error { get; } = error;
}

/// <summary>
/// Typ zabezpečení 36: SRP-6a nad 4096bitovou grupou z RFC 5054 se SHA-512, heslo je napřed protažené přes PBKDF2.
/// Dokazuje obě strany: Mac se dozví, že klient heslo zná, aniž ho uvidí, a klient ověří, že Mac drží ověřovač účtu.
/// </summary>
/// <remarks>
/// 1. klient: `36`, délka u32 a buffer { utf8(U) utf8(I) utf8(sid) os(cn) }, jméno účtu jako U i I;
/// 2. Mac: délka a { 0 mpi(N) mpi(g) os(sůl) mpi(B) u64(iterace) utf8(L) }; neexistující účet dostane smyšlené hodnoty
///    a prostě neprojde důkaz;
/// 3. klient: délka a { mpi(A) os(M1) utf8(o) os(cIV) };
/// 4. Mac: délka a { os(M2) os(sIV) utf8(sid) u32(ttl) } a za tím slovo s výsledkem; při špatném důkazu jen to slovo.
/// Buffer je sám délka u32 a pole: `mpi` má délku u16, `os` u8, `utf8` u16.
/// </remarks>
public static class SrpLogin
{
    private const byte SecurityType = 36;

    /// <summary>Délka N v bajtech; na ni se zleva doplňuje každé číslo.</summary>
    internal const int Length = 512;
    private const int DigestLength = SHA512.HashSizeInBytes;
    private const int MaximumMessage = 1 << 16;

    /// <summary>RFC 5054, příloha A, 4096bitová grupa s generátorem 5. Jiná se nepřijme: prostředník nesmí mít jak
    /// podstrčit slabou nebo upravenou.</summary>
    internal static readonly byte[] Modulus = Convert.FromHexString(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74" +
        "020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F1437" +
        "4FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF05" +
        "98DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB" +
        "9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
        "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
        "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33" +
        "A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
        "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864" +
        "D87602733EC86A64521F2B18177B200CBBE117577A615D6C770988C0BAD946E2" +
        "08E24FA074E5AB3143DB5BFCE0FD108E4B82D120A92108011A723C12A787E6D7" +
        "88719A10BDBA5B2699C327186AF4E23C1A946834B6150BDA2583E9CA2AD44CE8" +
        "DBBBC2DB04DE8EF92E8EFC141FBECAA6287C59474E6BC05D99B2964FA090C3A2" +
        "233BA186515BE7ED1F612970CEE2D7AFB81BDD762170481CD0069127D5B05AA9" +
        "93B4EA988D8FDDC186FFB7DC90A6C08F4DF435C934063199FFFFFFFFFFFFFFFF");
    private const int GeneratorValue = 5;

    internal static readonly ModularPower Arithmetic = new(Modulus);
    internal static readonly ulong[] Generator = ModularPower.Limbs([GeneratorValue], Length / 8);

    /// <summary>
    /// O co si klient říká. Mac odmítne přihlášení bez ochrany proti opakování („abort: SRP not using replay detection“)
    /// i bez jména odvození klíče („Error initializing security layer“). Žádná z vrstev se pak nepoužije: záznamy relace
    /// šifruje až AES po výměně klíčů.
    /// </summary>
    internal const string Options = "mda=SHA-512,replay_detection,kdf=SALTED-SHA512-PBKDF2";

    /// <summary>Pod dolní mezí by prostředník mohl ze zachyceného důkazu levně hádat heslo, nad horní by přihlášení viselo.</summary>
    internal const ulong MinimumIterations = 1_000, MaximumIterations = 20_000_000;

    /// <summary>
    /// Bajt s volbou typu a zpráva 1 v jednom poli. Musí odejít jedním zápisem: dorazí-li Macu rozdělené a přesto spolu,
    /// macOS 15.6 se zacyklí na „SRP invalid step“, dokud se jeho démon nerestartuje.
    /// </summary>
    public static byte[] FirstMessage(string username)
    {
        var name = Encoding.UTF8.GetBytes(username);
        if (name.Length > 255) throw new SrpException(SrpError.CredentialTooLong, "Jméno účtu je moc dlouhé.");
        var fields = new WireWriter()
            .U16((ushort)name.Length).Bytes(name)
            .U16((ushort)name.Length).Bytes(name)
            .U16(0)
            .U8(0);
        return [SecurityType, .. Framed(fields.ToArray())];
    }

    public sealed record Challenge(byte[] Modulus, byte[] Generator, byte[] Salt, byte[] ServerPublicKey, ulong Iterations, string Options);

    /// <summary>Zpráva 2 i s vnější délkou. Vhodné jako <see cref="WireParser{T}"/>.</summary>
    public static Challenge ParseChallenge(ref WireReader reader)
    {
        var buffer = Unframe(ref reader);
        if (buffer.U8() != 0) throw new MalformedException("SRP: server nabízí navázání na starou relaci");
        return new(
            Modulus: Number(ref buffer),
            Generator: Number(ref buffer),
            Salt: buffer.Take(buffer.U8()),
            ServerPublicKey: Number(ref buffer),
            Iterations: buffer.U64(),
            Options: Encoding.UTF8.GetString(buffer.Span(buffer.U16())));
    }

    /// <param name="Message">Zpráva 3.</param>
    /// <param name="ExpectedServerProof">Důkaz, kterým musí Mac odpovědět; porovnat přes <see cref="Verify"/>.</param>
    /// <param name="WrapKey">Klíč, pod kterým přijdou klíče záznamové vrstvy: prvních 16 bajtů SHA-256 z K. Po použití smazat.</param>
    public sealed record Response(byte[] Message, byte[] ExpectedServerProof, byte[] WrapKey);

    /// <summary>
    /// Zpráva 4: důkaz serveru, za kterým ještě přijde slovo s výsledkem. Null znamená, že Mac místo ní poslal rovnou
    /// to slovo, tedy odmítl heslo.
    /// </summary>
    public static byte[]? ParseVerdict(ref WireReader reader)
    {
        // Skutečná odpověď má aspoň 76 bajtů; výsledek je malé číslo a nic za ním.
        var length = reader.Length32(MaximumMessage, "SRP zpráva");
        if (length < 8) return null;
        var buffer = UnframeInner(reader.Sub(length));
        return buffer.Take(buffer.U8());
    }

    /// <summary>Spočítá zprávu 3. Trvá desítky až stovky milisekund (PBKDF2), patří mimo vlákno okna.</summary>
    public static Response Respond(Challenge challenge, string password)
    {
        Span<byte> privateKey = stackalloc byte[64];
        RandomNumberGenerator.Fill(privateKey);
        try
        {
            return Respond(challenge, password, privateKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    /// <param name="privateKey">Tajný exponent a, 64 náhodných bajtů.</param>
    internal static Response Respond(Challenge challenge, string password, ReadOnlySpan<byte> privateKey)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(privateKey.Length, 64);
        var serverKey = Check(challenge);
        var N = Arithmetic;
        // Všechno tajné, co leží v našich polích, se na konci smaže. Samotné heslo je string, a ten smazat nejde.
        var secrets = new List<byte[]>();
        var secretNumbers = new List<ulong[]>();
        byte[] Secret(byte[] bytes) { secrets.Add(bytes); return bytes; }
        ulong[] SecretNumber(ulong[] number) { secretNumbers.Add(number); return number; }
        try
        {
            var passwordBytes = Secret(Encoding.UTF8.GetBytes(password));
            if (passwordBytes.Length > 1024) throw new SrpException(SrpError.CredentialTooLong, "Heslo je moc dlouhé.");
            var x = Secret(PasswordKey(passwordBytes, challenge.Salt, challenge.Iterations));

            var a = Secret(privateKey.ToArray());
            if (!a.AsSpan().ContainsAnyExcept((byte)0)) a[^1] = 1;
            var paddedA = ModularPower.Bytes(N.Power(Generator, a));
            var paddedB = LeftPadded(challenge.ServerPublicKey, Length);
            var paddedG = LeftPadded([GeneratorValue], Length);
            var k = Sha512(Modulus, paddedG);
            var u = Sha512(paddedA, paddedB);
            if (!u.AsSpan().ContainsAnyExcept((byte)0)) throw Invalid("degenerovaný parametr u");

            // S = (B − k·g^x)^(a + u·x) mod N
            var verifier = SecretNumber(N.Power(Generator, x));
            var product = SecretNumber(N.Multiply(ModularPower.Limbs(k, N.Count), verifier));
            var difference = SecretNumber(N.Subtract(serverKey, product));
            var exponent = Secret(ModularPower.MultiplyAdd(a, u, x));
            var S = Secret(ModularPower.Bytes(SecretNumber(N.Power(difference, exponent))));
            var K = Secret(Sha512(S));

            // M z corecrypto s prázdným jménem, jak ho počítá screensharingd.
            byte[] mixed = Sha512(Modulus), hashG = Sha512(paddedG);
            for (var index = 0; index < mixed.Length; index++) mixed[index] ^= hashG[index];
            var proof = Sha512(mixed, Sha512(), challenge.Salt, paddedA, paddedB, K);
            var serverProof = Sha512(paddedA, proof, K);

            var options = Encoding.UTF8.GetBytes(Options);
            var fields = new WireWriter(Length + DigestLength + options.Length + 8)
                .U16((ushort)paddedA.Length).Bytes(paddedA)
                .U8((byte)proof.Length).Bytes(proof)
                .U16((ushort)options.Length).Bytes(options)
                .U8(0);
            return new(Framed(fields.ToArray()), serverProof, Secret(SHA256.HashData(K))[..16]);
        }
        finally
        {
            secrets.ForEach(bytes => CryptographicOperations.ZeroMemory(bytes));
            secretNumbers.ForEach(number => ModularPower.Clear(number));
        }
    }

    /// <summary>Ověří důkaz serveru v konstantním čase.</summary>
    public static void Verify(ReadOnlySpan<byte> serverProof, ReadOnlySpan<byte> expected)
    {
        if (!CryptographicOperations.FixedTimeEquals(serverProof, expected))
            throw new SrpException(SrpError.ServerNotAuthenticated, "Server neprokázal, že je to ten Mac.");
    }

    /// <summary>Projde nabídku serveru a vrátí jeho veřejný klíč B.</summary>
    private static ulong[] Check(Challenge challenge)
    {
        static BigInteger Value(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

        var modulus = Value(Modulus);
        if (Value(challenge.Modulus) != modulus || Value(challenge.Generator) != GeneratorValue)
            throw Invalid("server nabídl jinou grupu než 4096bitovou z RFC 5054");
        var offered = challenge.Options.Split(',');
        if (!offered.Contains("mda=SHA-512", StringComparer.OrdinalIgnoreCase) || !offered.Contains("kdf=SALTED-SHA512-PBKDF2", StringComparer.OrdinalIgnoreCase))
            throw Invalid($"server nabídl volby {(challenge.Options.Length <= 200 ? challenge.Options : challenge.Options[..200] + "…")}");
        if (challenge.Iterations is < MinimumIterations or > MaximumIterations) throw Invalid($"server chce {challenge.Iterations} kol PBKDF2");
        if (challenge.Salt.Length == 0) throw Invalid("prázdná sůl");
        // S B ≡ 0 by sdílené tajemství znal kdokoli.
        var serverKey = Value(challenge.ServerPublicKey);
        if (serverKey.IsZero || serverKey >= modulus) throw Invalid("degenerovaný klíč serveru");
        return ModularPower.Limbs(challenge.ServerPublicKey, Length / 8);
    }

    private static SrpException Invalid(string detail) => new(SrpError.InvalidParameters, $"SRP: {detail}");

    /// <summary>x = SHA-512(sůl ‖ SHA-512(":" ‖ PBKDF2-HMAC-SHA512(heslo, sůl, iterace, 128))). Jméno účtu se vynechává,
    /// stejně jako v ověřovačích, které macOS ukládá.</summary>
    internal static byte[] PasswordKey(ReadOnlySpan<byte> password, byte[] salt, ulong iterations)
    {
        var stretched = new byte[128];
        byte[] inner = [];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password, salt, stretched, checked((int)iterations), HashAlgorithmName.SHA512);
            inner = Sha512([(byte)':'], stretched);
            return Sha512(salt, inner);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(stretched);
            CryptographicOperations.ZeroMemory(inner);
        }
    }

    private static byte[] Sha512(params ReadOnlySpan<byte[]> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        foreach (var part in parts) hash.AppendData(part);
        return hash.GetHashAndReset();
    }

    internal static byte[] LeftPadded(ReadOnlySpan<byte> data, int length)
    {
        var padded = new byte[length];
        if (data.Length > length) data = data[^length..];
        data.CopyTo(padded.AsSpan(length - data.Length));
        return padded;
    }

    private static byte[] Number(ref WireReader reader)
    {
        var count = reader.U16();
        if (count > Length) throw new MalformedException($"SRP číslo o {count} B");
        return reader.Take(count);
    }

    /// <summary>Buffer SASL uvnitř vnější délky, kterou Mac dává kolem každé zprávy SRP.</summary>
    internal static byte[] Framed(ReadOnlySpan<byte> fields) =>
        new WireWriter(fields.Length + 8).U32((uint)fields.Length + 4).U32((uint)fields.Length).Bytes(fields).ToArray();

    private static WireReader Unframe(ref WireReader reader) => UnframeInner(reader.Sub(reader.Length32(MaximumMessage, "SRP zpráva")));

    private static WireReader UnframeInner(WireReader outer)
    {
        var inner = outer.U32();
        if (inner != (uint)outer.Remaining) throw new MalformedException($"SRP: buffer {inner} B v poli {outer.Remaining} B");
        return outer.Sub(outer.Remaining);
    }
}
