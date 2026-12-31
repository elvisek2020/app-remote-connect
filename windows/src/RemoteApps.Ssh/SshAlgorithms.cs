using Renci.SshNet;

namespace RemoteApps.Ssh;

/// <summary>Co smí spojení použít, v pořadí podle oblíbenosti. SSH.NET sama nabízí i SHA-1, CBC a 3DES.</summary>
internal static class SshAlgorithms
{
    public static readonly string[] KeyExchange =
    [
        "mlkem768x25519-sha256", "sntrup761x25519-sha512", "sntrup761x25519-sha512@openssh.com",
        "curve25519-sha256", "curve25519-sha256@libssh.org", "ecdh-sha2-nistp256", "ecdh-sha2-nistp384", "ecdh-sha2-nistp521",
        "diffie-hellman-group-exchange-sha256", "diffie-hellman-group16-sha512", "diffie-hellman-group18-sha512", "diffie-hellman-group14-sha256",
    ];

    // GCM je první: útok Terrapin se ho netýká ani u serverů, které neznají přísnou výměnu klíčů.
    public static readonly string[] Ciphers =
        ["aes256-gcm@openssh.com", "aes128-gcm@openssh.com", "chacha20-poly1305@openssh.com", "aes256-ctr", "aes192-ctr", "aes128-ctr"];

    public static readonly string[] Macs =
        ["hmac-sha2-256-etm@openssh.com", "hmac-sha2-512-etm@openssh.com", "hmac-sha2-256", "hmac-sha2-512"];

    public static readonly string[] HostKeys =
        ["ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521", RsaSha512, RsaSha256];

    public const string RsaSha512 = "rsa-sha2-512";
    public const string RsaSha256 = "rsa-sha2-256";
    /// <summary>Druh klíče RSA; podpis SHA-1 stejného jména se nepoužívá.</summary>
    public const string Rsa = "ssh-rsa";

    /// <param name="knownKey">Druh klíče, který server ukázal minule. Server jich mívá víc; bez téhle přednosti by nový klíč
    /// jiného druhu vypadal jako změna totožnosti.</param>
    public static void Restrict(ConnectionInfo info, string? knownKey)
    {
        Keep(info.KeyExchangeAlgorithms, KeyExchange);
        Keep(info.Encryptions, Ciphers);
        Keep(info.HmacAlgorithms, Macs);
        Keep(info.HostKeyAlgorithms, HostKeys.OrderByDescending(name => name == knownKey || (knownKey == Rsa && name is RsaSha512 or RsaSha256)));
        Keep(info.CompressionAlgorithms, ["none"]);
    }

    private static void Keep<T>(IOrderedDictionary<string, T> offered, IEnumerable<string> allowed)
    {
        KeyValuePair<string, T>[] kept = [.. allowed.Select(name => KeyValuePair.Create(name, offered[name]))];
        offered.Clear();
        foreach (var (name, value) in kept) offered.Add(name, value);
    }
}
