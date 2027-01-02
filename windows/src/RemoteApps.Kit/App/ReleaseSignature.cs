using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RemoteApps.Kit;

/// <summary>
/// Podpis programu ze souboru vedle něj, dělá ho windows/sign.sh. Instance vznikne, jen když ho opravdu udělal autor aplikace, takže
/// údajům v ní jde věřit. Obsah je pět řádků: hlavička, verze, velikost, otisk a podpis předchozích čtyř.
/// </summary>
public sealed class ReleaseSignature
{
    internal const int LargestFile = 4096;
    private const string Header = "remoteapps-windows/1";

    private ReleaseSignature(ReleaseVersion version, long size, string sha256) => (Version, Size, Sha256) = (version, size, sha256);

    public ReleaseVersion Version { get; }
    public long Size { get; }
    /// <summary>Malé hexadecimální číslice.</summary>
    public string Sha256 { get; }

    /// <summary>Klíč je součástí programu. Nesmí jít změnit nastavením, souborem ani parametrem, jinak by podpis nic nezaručoval.</summary>
    private static byte[] AuthorKey { get; } = ReadAuthorKey();

    /// <exception cref="UpdateException">Podpis není od autora aplikace nebo nemá přesně daný tvar.</exception>
    public static ReleaseSignature Verify(ReadOnlySpan<byte> file) => Verify(file, AuthorKey);

    /// <param name="publicKey">SubjectPublicKeyInfo. Jiný než vložený jen v testech.</param>
    internal static ReleaseSignature Verify(ReadOnlySpan<byte> file, ReadOnlySpan<byte> publicKey)
    {
        if (file.Length > LargestFile || !Ascii.IsValid(file)) throw Invalid();
        var lines = Encoding.ASCII.GetString(file).Split('\n');
        // Za posledním řádkem je ještě konec řádku, za ním už nic.
        if (lines is not [Header, var version, var size, var sha256, var signature, ""]) throw Invalid();

        var encoded = new byte[signature.Length];
        if (!Convert.TryFromBase64String(signature, encoded, out var length) || Convert.ToBase64String(encoded, 0, length) != signature) throw Invalid();
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            var signed = file[..(file.Length - signature.Length - 1)];
            if (!key.VerifyData(signed, encoded.AsSpan(0, length), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) throw Invalid();
        }
        catch (CryptographicException) { throw Invalid(); }

        if (version is not { Length: 13 } || version[8] != '.' || ReleaseVersion.Parse(version) is not { } parsed
            || !long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) || bytes <= 0 || bytes.ToString(CultureInfo.InvariantCulture) != size
            || sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigitLower)) throw Invalid();
        return new(parsed, bytes, sha256);
    }

    private static byte[] ReadAuthorKey()
    {
        using var reader = new StreamReader(typeof(ReleaseSignature).Assembly.GetManifestResourceStream("signing-key.pub")!);
        return Convert.FromBase64String(reader.ReadToEnd());
    }

    private static UpdateException Invalid() => new("Nová verze nemá platný podpis autora, proto se nepoužije.");
}
