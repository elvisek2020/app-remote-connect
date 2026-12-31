using System.Diagnostics;
using RemoteApps.Kit;

namespace RemoteApps.Ssh.Tests;

/// <summary>Klíče vyrobené nástroji, které je vyrábějí i uživatelům.</summary>
internal static class KeyFactory
{
    /// <param name="Arguments">Pro ssh-keygen, nebo celý příkaz openssl, který vypíše klíč.</param>
    public sealed record Sample(string Arguments, string Passphrase = "")
    {
        public bool IsOpenSsl => Arguments.StartsWith("openssl ", StringComparison.Ordinal);
        public override string ToString() => Arguments + (Passphrase.Length == 0 ? "" : " s heslem");
    }

    public const string Czech = "příliš žluťoučký kůň";

    public static readonly Sample[] Samples =
    [
        new("-t ed25519"),
        new("-t ed25519", Czech),
        new("-t ed25519 -Z aes128-ctr", "heslo"),
        new("-t ed25519 -Z aes192-ctr", "heslo"),
        new("-t ed25519 -Z aes256-gcm@openssh.com", "heslo"),
        new("-t ed25519 -Z aes128-gcm@openssh.com", "heslo"),
        new("-t ed25519 -Z chacha20-poly1305@openssh.com", "heslo"),
        new("-t ed25519 -Z aes256-cbc -a 100", "heslo"),
        new("-t ed25519 -Z 3des-cbc", "heslo"),
        new("-t rsa -b 2048"),
        new("-t rsa -b 3072 -m PEM", Czech),
        new("-t rsa -b 4096", "heslo"),
        new("-t rsa -b 2048 -m PEM"),
        new("-t rsa -b 2048 -m PEM", "heslo"),
        new("-t rsa -b 2048 -m PKCS8"),
        new("-t rsa -b 2048 -m PKCS8", "heslo"),
        new("-t rsa -b 2048 -m PKCS8", Czech),
        new("-t ecdsa -b 256"),
        new("-t ecdsa -b 384", "heslo"),
        new("-t ecdsa -b 521"),
        new("-t ecdsa -b 256 -m PEM"),
        new("-t ecdsa -b 256 -m PEM", "heslo"),
        new("-t ecdsa -b 384 -m PKCS8", "heslo"),
        new("-t ecdsa -b 256 -m PKCS8"),
        new("-t ecdsa -b 521 -m PKCS8"),
        new("openssl genpkey -algorithm ed25519"),
        new("openssl genpkey -algorithm ed25519 -aes-256-cbc -pass pass:" + Czech, Czech),
        new("openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -aes-256-cbc -pass pass:heslo", "heslo"),
        new("openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-384"),
    ];

    public static Sample Plain => Samples[0];
    public static Sample Encrypted => Samples[1];
    public static Sample Rsa => Samples[9];
    public static Sample EncryptedPem => Samples[13];

    public static string Run(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{tool} {string.Join(' ', arguments)}: {errors.Result}");
        return output;
    }

    /// <summary>Heslo může obsahovat mezery, takže se připojí zvlášť.</summary>
    private static string[] Split(Sample sample) =>
        sample.Arguments.EndsWith(Czech, StringComparison.Ordinal) && sample.IsOpenSsl
            ? [.. sample.Arguments[..^Czech.Length].Split(' ')[..^1], "pass:" + Czech]
            : sample.Arguments.Split(' ');

    public static (byte[] File, string PublicLine, string Fingerprint) Make(Sample sample)
    {
        var folder = Directory.CreateTempSubdirectory("ra-klice-");
        try
        {
            var path = Path.Combine(folder.FullName, "klic");
            if (sample.IsOpenSsl)
            {
                var pem = Run("openssl", Split(sample)[1..]);
                // Otisk a veřejný klíč spočítá openssl, ne kód, který se zkouší.
                var name = Path.Combine(folder.FullName, "verejny.pem");
                File.WriteAllText(path, pem);
                Run("openssl", "pkey", "-in", path, "-passin", "pass:" + sample.Passphrase, "-pubout", "-out", name);
                File.WriteAllText(path + ".pub", sample.Arguments.Contains("ed25519") ? Ed25519Line(name) : Run("ssh-keygen", "-i", "-m", "PKCS8", "-f", name));
            }
            else
            {
                Run("ssh-keygen", ["-q", "-C", "test", "-N", sample.Passphrase, "-f", path, .. Split(sample)]);
            }
            return (File.ReadAllBytes(path), File.ReadAllText(path + ".pub"), Run("ssh-keygen", "-lf", path + ".pub").Split(' ')[1]);
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>ssh-keygen neumí číst Ed25519 z PEM, ale posledních 32 bajtů je celý veřejný klíč.</summary>
    private static string Ed25519Line(string pem)
    {
        var der = Convert.FromBase64String(string.Concat(File.ReadAllLines(pem).Where(line => !line.StartsWith('-'))));
        byte[] key = [0, 0, 0, 11, .. "ssh-ed25519"u8, 0, 0, 0, 32, .. der[^32..]];
        return $"ssh-ed25519 {Convert.ToBase64String(key)} test\n";
    }

    /// <summary>Klíč Ed25519 s heslem „heslo“ a daným počtem kol odvození.</summary>
    public static byte[] MakeWithRounds(int rounds) => Make(new($"-t ed25519 -a {rounds}", "heslo")).File;

    /// <summary>Všechny druhy klíčů se staršími hlavičkami Proc-Type a DEK-Info; heslo mají „heslo“.</summary>
    public static IEnumerable<(string What, byte[] File)> Traditional()
    {
        var folder = Directory.CreateTempSubdirectory("ra-klice-");
        try
        {
            var path = Path.Combine(folder.FullName, "klic");
            foreach (var curve in new[] { null, "P-256", "P-384", "P-521" })
            {
                File.WriteAllText(path, curve is null
                    ? Run("openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048")
                    : Run("openssl", "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:" + curve));
                foreach (var cipher in new[] { "-aes128", "-aes192", "-aes256", "-des3" })
                    yield return ($"{curve ?? "RSA"} {cipher}", System.Text.Encoding.ASCII.GetBytes(Run("openssl", "pkey", "-in", path, "-traditional", cipher, "-passout", "pass:heslo")));
            }
            foreach (var type in new[] { "rsa", "ecdsa" }) yield return ($"ssh-keygen {type}", Make(new($"-t {type} -m PEM", "heslo")).File);
        }
        finally { folder.Delete(recursive: true); }
    }

    public static StoredSshKey Import(Sample sample, string name = "Klíč", bool saves = true) =>
        SshKeyFiles.Parse(Make(sample).File).Unlock(name, sample.Passphrase, saves);
}
