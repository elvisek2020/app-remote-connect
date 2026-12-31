using System.Security.Cryptography;
using RemoteApps.Kit;
using Renci.SshNet.Security;

namespace RemoteApps.Ssh;

public enum SshKeyProblem { NotAKey, TooLarge, PublicKey, Putty, HardwareKey, Unsupported, Damaged, TooSlow, Passphrase, Duplicate }

/// <summary>Proč klíč nejde importovat. Text je pro uživatele a nikdy neobsahuje nic z klíče.</summary>
public sealed class SshKeyImportException : Exception
{
    /// <param name="name">Název klíče, který už v aplikaci je.</param>
    internal SshKeyImportException(SshKeyProblem problem, string? name = null) : base(Explain(problem, name)) => Problem = problem;

    public SshKeyProblem Problem { get; }

    private static string Explain(SshKeyProblem problem, string? name) => problem switch
    {
        SshKeyProblem.PublicKey =>
            "Tohle je veřejný klíč. Potřebuješ soukromý, bývá vedle něj ve stejně pojmenovaném souboru bez přípony .pub.",
        SshKeyProblem.Putty =>
            "Klíče PuTTY aplikace neumí. Otevři ho v PuTTYgen, zvol Conversions › Export OpenSSH key a importuj výsledný soubor.",
        SshKeyProblem.HardwareKey => "Tento klíč potřebuje bezpečnostní klíč, třeba YubiKey. Ty aplikace zatím neumí.",
        SshKeyProblem.Unsupported => "Tento druh klíče aplikace neumí. Podporuje Ed25519, RSA a ECDSA.",
        SshKeyProblem.Damaged => "Soubor s klíčem je poškozený. Zkus ho zkopírovat znovu.",
        SshKeyProblem.TooSlow =>
            "Heslo ke klíči je chráněné tak náročně, že by přihlášení trvalo moc dlouho. Na počítači, kde klíč máš, spusť ssh-keygen -p -a 100 -f a cestu ke klíči, a pak ho importuj znovu.",
        SshKeyProblem.Passphrase => "Heslo ke klíči nesouhlasí, nebo je klíč zašifrovaný způsobem, který aplikace neumí.",
        SshKeyProblem.Duplicate => $"Tento klíč už v aplikaci je pod názvem {name}.",
        _ => "Tohle není soukromý SSH klíč. Hledej soubor, který začíná řádkem BEGIN a slovy PRIVATE KEY, třeba id_ed25519 nebo id_rsa.",
    };
}

/// <summary>Import klíčů a klíč tohoto počítače.</summary>
public static class SshKeyFiles
{
    /// <summary>Větší soubor klíč není.</summary>
    public const int Largest = 64 * 1024;

    private static readonly Lock DeviceKeyLock = new();

    /// <summary>Pozná soubor s klíčem. Heslo zatím není potřeba.</summary>
    /// <exception cref="SshKeyImportException"/>
    public static SshKeyFile Parse(ReadOnlySpan<byte> file) => SshKeyFile.Parse(file);

    /// <exception cref="SshKeyImportException"/>
    /// <exception cref="IOException"/>
    /// <exception cref="UnauthorizedAccessException"/>
    public static SshKeyFile ReadFile(string path)
    {
        using var file = File.OpenRead(path);
        var data = new byte[Largest + 1];
        try { return Parse(data.AsSpan(0, file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false))); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    /// <summary>Otevře klíč, a když se povede, uloží ho. Otevření hesla je schválně pomalé, proto běží mimo volající vlákno.</summary>
    /// <param name="savePassphrase">False: heslo se neuloží a aplikace se na něj při přihlášení zeptá.</param>
    /// <exception cref="SshKeyImportException"/>
    /// <exception cref="SecretStoreException"/>
    public static Task<SshKeyInfo> ImportAsync(ISshKeyStore keys, SshKeyFile file, string name, string? passphrase, bool savePassphrase) => Task.Run(() =>
    {
        var key = file.Unlock(name, passphrase, savePassphrase);
        if (keys.List().FirstOrDefault(known => known.PublicKey.AsSpan().SequenceEqual(key.Info.PublicKey)) is { } same)
            throw new SshKeyImportException(SshKeyProblem.Duplicate, same.Name);
        keys.Save(key);
        return key.Info;
    });

    /// <summary>Ověří klíč z exportu stejně jako při ručním importu. Veřejný klíč se počítá ze souboru; co z něj nejde
    /// přečíst bez hesla, které v exportu chybí, se aspoň porovná samo se sebou.</summary>
    /// <returns>Klíč připravený k uložení, nebo null, když neprojde.</returns>
    public static StoredSshKey? Check(ExportedKey exported)
    {
        try
        {
            var file = Parse(exported.File);
            var key = file.IsEncrypted && string.IsNullOrEmpty(exported.Passphrase)
                ? file.Locked(exported.Name, exported.PublicKey)
                : file.Unlock(exported.Name, exported.Passphrase, savePassphrase: true);
            // Druh říká už veřejný klíč, takže na údaji o něm nezáleží.
            return key.Info.PublicKey.AsSpan().SequenceEqual(exported.PublicKey)
                ? key with { Info = key.Info with { Id = exported.Id } }
                : null;
        }
        catch (SshKeyImportException) { return null; }
    }

    /// <summary>Řádek s klíčem tohoto počítače do souboru `~/.ssh/authorized_keys`; poprvé klíč vytvoří.</summary>
    /// <param name="comment">Podle čeho se klíč na serveru pozná, třeba název počítače.</param>
    /// <exception cref="SecretStoreException"/>
    public static string DeviceKeyLine(ISshKeyStore keys, string comment)
    {
        var key = LoadDeviceKey(keys);
        try { return SshKeys.AuthorizedKeysLine(key.ToString(), new KeyHostAlgorithm(key.ToString(), key).Data, comment); }
        finally { Clear(key); }
    }

    internal static ED25519Key LoadDeviceKey(ISshKeyStore keys)
    {
        lock (DeviceKeyLock)
        {
            var seed = keys.LoadDeviceKey();
            if (seed is null)
            {
                // Soukromou částí Ed25519 je 32 náhodných bajtů, zbytek se z nich dopočítá.
                seed = RandomNumberGenerator.GetBytes(32);
                keys.SaveDeviceKey(seed);
            }
            try { return seed.Length == 32 ? new(seed) : throw new SecretStoreException("Uložený klíč je poškozený."); }
            finally { CryptographicOperations.ZeroMemory(seed); }
        }
    }

    /// <summary>Uklidí klíč a u Ed25519 smaže z paměti soukromou část; o ostatní se stará systém.</summary>
    internal static void Clear(Key key)
    {
        if (key is ED25519Key { PrivateKey: var secret }) CryptographicOperations.ZeroMemory(secret);
        (key as IDisposable)?.Dispose();
    }
}
