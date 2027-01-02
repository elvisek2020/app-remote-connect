using System.Security.Cryptography;
using System.Text;

namespace RemoteApps.Kit.Tests;

/// <summary>Podepisuje jako windows/sign.sh, ale vlastním klíčem, který nikde jinde neplatí.</summary>
internal static class TestSigner
{
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public static byte[] PublicKey { get; } = Key.ExportSubjectPublicKeyInfo();

    public static string Sign(string version, byte[] program) => Sign($"remoteapps-windows/1\n{version}\n{program.Length}\n{Convert.ToHexStringLower(SHA256.HashData(program))}\n");
    public static string Sign(string text, ECDsa? key = null) =>
        text + Convert.ToBase64String((key ?? Key).SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) + "\n";
}

public sealed class ReleaseSignatureTests
{
    /// <summary>Skutečný výstup windows/sign.sh. Kdyby se klíč v aplikaci změnil, vydané aplikace by další verze odmítly.</summary>
    private const string Real = """
        remoteapps-windows/1
        20270102.0901
        160324377
        2f08c4cc6c91f7ecb09c3ae713042f8422e6ee2fec6fcaaf9f8a2dd597fedf40
        MEUCIQDKVac5zcNBNh4hVjzgR4LNARKtOwOoii65yKT1g2m0VgIgUjnr9wotMndtrKFWiEZL3EMkWW6MHbzvuoTFGQyIQfk=

        """;

    private const string Digest = "2f08c4cc6c91f7ecb09c3ae713042f8422e6ee2fec6fcaaf9f8a2dd597fedf40";
    private static readonly string Signed = TestSigner.Sign($"remoteapps-windows/1\n20270103.1205\n1000\n{Digest}\n");

    private static ReleaseSignature Verify(string file) => ReleaseSignature.Verify(Encoding.UTF8.GetBytes(file), TestSigner.PublicKey);
    private static void Rejects(string file) => Assert.Contains("platný podpis", Assert.Throws<UpdateException>(() => Verify(file)).Message);

    [Fact]
    public void AcceptsTheRealSignature()
    {
        var signature = ReleaseSignature.Verify(Encoding.ASCII.GetBytes(Real));
        Assert.Equal(("20270102.0901", 160324377, Digest), (signature.Version.ToString(), signature.Size, signature.Sha256));
        // Jeden změněný znak stačí.
        Assert.Throws<UpdateException>(() => ReleaseSignature.Verify(Encoding.ASCII.GetBytes(Real.Replace("20270102.0901", "20270102.0902"))));
    }

    [Fact]
    public void ReadsWhatWasSigned()
    {
        var signature = Verify(Signed);
        Assert.Equal(("20270103.1205", 1000, Digest), (signature.Version.ToString(), signature.Size, signature.Sha256));
    }

    [Fact]
    public void RejectsSomeoneElsesKey()
    {
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Rejects(TestSigner.Sign($"remoteapps-windows/1\n20270103.1205\n1000\n{Digest}\n", stranger));
        Rejects(Real);
        // Aplikace zná jen vložený klíč, podpis zkušebním nepřijme.
        Assert.Throws<UpdateException>(() => ReleaseSignature.Verify(Encoding.UTF8.GetBytes(Signed)));
    }

    [Theory]
    [InlineData("20270103.1205", "20270104.1205")]
    [InlineData("\n1000\n", "\n1001\n")]
    [InlineData("2f08c4", "2f08c5")]
    [InlineData("windows/1", "windows/2")]
    public void RejectsChangedContent(string original, string changed) => Rejects(Signed.Replace(original, changed));

    [Fact]
    public void RejectsAnotherShape()
    {
        Rejects("");
        for (var length = 0; length < Signed.Length; length++) Rejects(Signed[..length]);
        Rejects(Signed + "\n");
        Rejects(Signed + "navíc\n");
        Rejects("\n" + Signed);
        Rejects(Signed.Replace("\n", "\r\n"));
        Rejects(Signed[..^1] + "\r\n");
        Rejects(Signed[..^1] + " \n");
        Rejects("\uFEFF" + Signed);
        Rejects(Signed + new string('\n', 5000));
    }

    /// <summary>Platný podpis nestačí, údaje musí mít přesně jeden možný zápis.</summary>
    [Theory]
    [InlineData("remoteapps-windows/2\n20270103.1205\n1000\nH\n")]
    [InlineData("remoteapps-windows/1\nv20270103.1205\n1000\nH\n")]
    [InlineData("remoteapps-windows/1\n20270103.120\n1000\nH\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205.1\n1000\nH\n")]
    [InlineData("remoteapps-windows/1\n202701031205.\n1000\nH\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205\n01000\nH\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205\n+1000\nH\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205\n0\nH\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205\n-5\nH\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205\n99999999999999999999\nH\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205\n1000\nhH\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205\n1000\n2F08\n")]
    [InlineData("remoteapps-windows/1\n20270103.1205\n1000\nH\nnavíc\n")]
    [InlineData("remoteapps-windows/1\r\n20270103.1205\r\n1000\r\nH\r\n")]
    public void RejectsSignedNonsense(string text) => Rejects(TestSigner.Sign(text.Replace("H", Digest)));
}
