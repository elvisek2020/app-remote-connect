using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>
/// Klíče SSH v souborech, které rozšifruje jen přihlášený uživatel Windows na tomhle počítači (DPAPI). Veřejné údaje jsou
/// vedle zašifrované části, takže seznam žádné tajemství nečte. Poškozený soubor se ohlásí a zůstane na místě.
/// </summary>
internal sealed class DpapiSshKeyStore(string directory) : ISshKeyStore
{
    private const int CurrentSchema = 1;
    private const string DeviceKeyFile = "device.key";

    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        WriteIndented = true,
    };

    /// <param name="Secret">Zašifrovaný <see cref="SecretPart"/>.</param>
    private sealed record KeyFile(int Schema, Guid Id, string Name, string Algorithm, byte[] PublicKey, bool AsksForPassphrase, byte[] Secret);

    private sealed record SecretPart(byte[] File, string? Passphrase)
    {
        public override string ToString() => "SecretPart(…)";
    }

    private readonly Lock _gate = new();

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "Keys");

    /// <summary>Soubory, které při posledním <see cref="List"/> nešly přečíst.</summary>
    public IReadOnlyList<string> UnreadableFiles { get; private set; } = [];

    public IReadOnlyList<SshKeyInfo> List() => Guard("přečíst klíče", () =>
    {
        List<SshKeyInfo> keys = [];
        List<string> unreadable = [];
        foreach (var path in Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [])
        {
            try { keys.Add(Info(Read(path))); }
            catch (Exception error) when (error is SecretStoreException or IOException or UnauthorizedAccessException) { unreadable.Add(Path.GetFileName(path)); }
        }
        UnreadableFiles = unreadable;
        return keys.ByName();
    });

    public StoredSshKey? Load(Guid id) => Guard("přečíst klíč", () =>
    {
        if (!File.Exists(PathOf(id))) return null;
        var key = Read(PathOf(id));
        var data = Unprotect(key.Secret, Purpose(id));
        try
        {
            var secret = JsonSerializer.Deserialize<SecretPart>(data, Format) ?? throw Damaged(PathOf(id));
            return new StoredSshKey(Info(key), secret.File, secret.Passphrase);
        }
        catch (JsonException) { throw Damaged(PathOf(id)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    });

    public void Save(StoredSshKey key) => Guard("uložit klíč", () =>
    {
        var info = key.Info;
        var data = JsonSerializer.SerializeToUtf8Bytes(new SecretPart(key.File, key.Passphrase), Format);
        try
        {
            var file = new KeyFile(CurrentSchema, info.Id, info.Name, info.Algorithm, info.PublicKey, info.AsksForPassphrase, Protect(data, Purpose(info.Id)));
            Write(PathOf(info.Id), JsonSerializer.SerializeToUtf8Bytes(file, Format));
        }
        finally { CryptographicOperations.ZeroMemory(data); }
        return true;
    });

    public void Delete(Guid id) => Guard("smazat klíč", () =>
    {
        if (File.Exists(PathOf(id))) File.Delete(PathOf(id));
        return true;
    });

    public byte[]? LoadDeviceKey() => Guard("přečíst klíč tohoto počítače", () =>
        File.Exists(PathOf(DeviceKeyFile)) ? Unprotect(File.ReadAllBytes(PathOf(DeviceKeyFile)), "device") : null);

    public void SaveDeviceKey(byte[] seed) => Guard("uložit klíč tohoto počítače", () =>
    {
        // Klíč, který už může být na serverech, se nesmí přepsat; mezitím ho mohla vytvořit druhá spuštěná aplikace.
        if (File.Exists(PathOf(DeviceKeyFile))) throw new SecretStoreException("Klíč tohoto počítače už existuje. Zkus to znovu.");
        Write(PathOf(DeviceKeyFile), Protect(seed, "device"));
        return true;
    });

    private string PathOf(Guid id) => PathOf($"{id:D}.json");
    private string PathOf(string name) => Path.Combine(directory, name);

    private static SshKeyInfo Info(KeyFile key) => new(key.Id, key.Name, key.Algorithm, key.PublicKey, key.AsksForPassphrase);

    /// <summary>Jméno souboru je klíč: kopie pod jiným jménem by se vydávala za originál.</summary>
    private KeyFile Read(string path)
    {
        try
        {
            if (JsonSerializer.Deserialize<KeyFile>(File.ReadAllBytes(path), Format) is { Schema: CurrentSchema } key
                && string.Equals(PathOf(key.Id), path, StringComparison.OrdinalIgnoreCase)) return key;
        }
        catch (JsonException) { }
        throw Damaged(path);
    }

    private void Write(string path, byte[] data)
    {
        Directory.CreateDirectory(directory);
        AtomicFile.Write(path, data);
    }

    // Účel a číslo klíče jsou součástí šifrování, takže se zašifrovaná část nedá přenést k jinému klíči.

    private static string Purpose(Guid id) => $"imported/{id:D}";
    private static byte[] Entropy(string purpose) => Encoding.UTF8.GetBytes($"RemoteApps/ssh-keys/v1/{purpose}");
    private static byte[] Protect(byte[] data, string purpose) => ProtectedData.Protect(data, Entropy(purpose), DataProtectionScope.CurrentUser);

    private static byte[] Unprotect(byte[] data, string purpose)
    {
        try { return ProtectedData.Unprotect(data, Entropy(purpose), DataProtectionScope.CurrentUser); }
        catch (CryptographicException error)
        {
            throw new SecretStoreException("Klíč nejde rozšifrovat. Soubor je poškozený, nebo vznikl pod jiným účtem Windows či v jiném počítači.", error);
        }
    }

    private static SecretStoreException Damaged(string path) =>
        new($"Soubor {Path.GetFileName(path)} s klíčem je poškozený, nebo ho uložila novější verze aplikace.");

    /// <summary>Volá se z rozhraní i z vlákna připojení.</summary>
    private T Guard<T>(string what, Func<T> work)
    {
        try { lock (_gate) return work(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new SecretStoreException($"Nepodařilo se {what}. {error.Message}", error);
        }
    }
}
