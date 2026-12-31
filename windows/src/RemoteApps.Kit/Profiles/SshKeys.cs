using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace RemoteApps.Kit;

/// <summary>Veřejné údaje o klíči ve tvaru, jaký znají nástroje OpenSSH.</summary>
public static class SshKeys
{
    /// <summary>Jako `ssh-keygen -lf`.</summary>
    public static string Fingerprint(ReadOnlySpan<byte> publicKey) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(publicKey)).TrimEnd('=');

    /// <summary>Řádek do souboru `~/.ssh/authorized_keys`. Uživatel ho často vkládá do shellu, proto z poznámky zbydou jen
    /// neškodné znaky.</summary>
    public static string AuthorizedKeysLine(string algorithm, byte[] publicKey, string comment)
    {
        var safe = string.Concat(comment.Normalize().EnumerateRunes().Where(rune => Rune.IsLetterOrDigit(rune) || "-_.@".Contains(rune.ToString())));
        return $"{algorithm} {Convert.ToBase64String(publicKey)} {(safe.Length == 0 ? "RemoteApps" : safe)}";
    }

    /// <summary>
    /// Soubor s klíčem se stejným obsahem, ale s Base64 v řádcích po 64 znacích; hlavičky nemění. Delší řádky OpenSSL odmítá
    /// u starých klíčů s hlavičkou Proc-Type, ostatním formátům délka nevadí. Dřívější verze ukládala řádky po 70 znacích.
    /// </summary>
    public static byte[] Rewrapped(byte[] file)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=";
        if (!file.AsSpan().StartsWith("-----BEGIN "u8)) return file;
        List<string> lines = [];
        var base64 = new StringBuilder();
        void Flush()
        {
            lines.AddRange(base64.ToString().Chunk(64).Select(chunk => new string(chunk)));
            base64.Clear();
        }
        // Latin-1 zachová každý bajt, i kdyby v hlavičce bylo cokoli.
        foreach (var line in Encoding.Latin1.GetString(file).Split('\n'))
        {
            if (line.Length > 0 && line.AsSpan().IndexOfAnyExcept(Alphabet) < 0)
            {
                base64.Append(line);
                continue;
            }
            Flush();
            lines.Add(line);
        }
        Flush();
        return Encoding.Latin1.GetBytes(string.Join('\n', lines));
    }

    public static string Fingerprint(this SshKeyInfo key) => Fingerprint(key.PublicKey);
    public static string AuthorizedKeysLine(this SshKeyInfo key) => AuthorizedKeysLine(key.Algorithm, key.PublicKey, key.Name);

    /// <summary>Pořadí, ve kterém klíče vrací <see cref="ISshKeyStore.List"/>.</summary>
    public static IReadOnlyList<SshKeyInfo> ByName(this IEnumerable<SshKeyInfo> keys) =>
        [.. keys.Order(Comparer<SshKeyInfo>.Create((left, right) => NaturalOrder.Compare(left.Name, right.Name)))];
}

/// <summary>Jen v paměti; pro testy.</summary>
public sealed class InMemorySshKeyStore : ISshKeyStore
{
    private readonly ConcurrentDictionary<Guid, StoredSshKey> _keys = new();
    private volatile byte[]? _deviceKey;

    public IReadOnlyList<SshKeyInfo> List() => _keys.Values.Select(key => key.Info).ByName();
    public StoredSshKey? Load(Guid id) => _keys.GetValueOrDefault(id);
    public void Save(StoredSshKey key) => _keys[key.Info.Id] = key;
    public void Delete(Guid id) => _keys.TryRemove(id, out _);
    public byte[]? LoadDeviceKey() => _deviceKey?.ToArray();
    public void SaveDeviceKey(byte[] seed) => _deviceKey = [.. seed];
}
