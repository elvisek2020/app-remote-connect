using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

// Rozhraní mezi připojením (RDP, SSH, Mac) a zbytkem aplikace.

// Totožnost serveru

/// <summary>Klíč SSH serveru nebo otisk certifikátu RDP, který uživatel schválil.</summary>
/// <param name="Algorithm">Například „ssh-ed25519“ nebo <see cref="RdpCertificate"/>.</param>
/// <param name="KeyData">Veřejný klíč ve tvaru SSH, u certifikátu jeho SHA-256.</param>
/// <param name="Fingerprint">Otisk k zobrazení: u SSH jako `ssh-keygen -lf`, u RDP šestnáctkově po bajtech.</param>
public sealed record KnownServer(string Algorithm, byte[] KeyData, string Fingerprint)
{
    public const string RdpCertificate = "rdp-certificate-sha256";
}

/// <summary>Schválené servery. Volá se z libovolného vlákna.</summary>
public interface IKnownServers
{
    KnownServer? Find(Endpoint server);
    void Remember(Endpoint server, KnownServer key);
    void Forget(Endpoint server);
}

/// <param name="PreviousFingerprint">Jiný otisk, který uživatel schválil dřív. Změna se nedá odkliknout: starý se musí
/// nejdřív vědomě zapomenout v úpravě připojení.</param>
public sealed record TrustRequest(Endpoint Server, string Algorithm, string Fingerprint, string? PreviousFingerprint);

public enum TrustAnswer { Refuse, Once, Remember }

/// <param name="KeyName">Jméno importovaného klíče.</param>
/// <param name="Attempt">1 při prvním dotazu, po špatném hesle o jedna víc.</param>
public sealed record PassphraseRequest(string KeyName, int Attempt);

/// <summary>Otázky při připojování. Odpovídá na ně <see cref="LoginBroker"/>: co ví, doplní sám, na zbytek se zeptá
/// uživatele, a při automatickém obnovení se neptá nikdy. Volá se z libovolného vlákna.</summary>
public interface ISessionPrompts
{
    /// <summary>Null znamená zrušení.</summary>
    ValueTask<Credentials?> CredentialsAsync(CredentialRequest request, CancellationToken cancellation);

    /// <summary>Jen pro server, kterému zatím nevěří systém ani <see cref="IKnownServers"/>. Heslo smí odejít až po
    /// kladné odpovědi. Uložení po <see cref="TrustAnswer.Remember"/> je na volajícím.</summary>
    ValueTask<TrustAnswer> TrustAsync(TrustRequest request, CancellationToken cancellation);

    /// <summary>Heslo k zašifrovanému klíči. Null znamená, že uživatel celé připojení zrušil.</summary>
    ValueTask<string?> PassphraseAsync(PassphraseRequest request, CancellationToken cancellation);
}

// Plocha

/// <param name="Pixels">Velikost okna s obrazem v pixelech monitoru.</param>
/// <param name="ScalePercent">Zvětšení textu ve Windows, 100 až 500.</param>
public readonly record struct DisplayRequest(PixelSize Pixels, int ScalePercent);

/// <summary>Plocha, která se přizpůsobí oknu (Windows přes RDP). Mac ji neumí.</summary>
public interface IResizableDesktop
{
    /// <summary>Neblokuje; časté změny si relace sloučí sama.</summary>
    void Resize(DisplayRequest display);
}

public enum FolderSharing
{
    /// <summary>Nesdílí se, nebo o ní vzdálený počítač ještě nerozhodl.</summary>
    None,
    Shared,
    /// <summary>Složka nejde otevřít, nebo ji vzdálený počítač odmítl. Relace běží bez ní.</summary>
    Failed,
}

/// <summary>Vzdálený počítač, který vidí složku odsud jako disk (Windows přes RDP).</summary>
public interface IFolderSharing
{
    FolderSharing SharedFolder { get; }
}

/// <summary>Vzdálený systém, kterému se posílají zámky klávesnice.</summary>
public interface ILockKeys
{
    void SynchronizeLocks(bool capsLock, bool numLock, bool scrollLock);
}

/// <param name="Profile">Připojení, ve kterém už platí účet a klíč z přístupových údajů, pokud je používá.</param>
/// <param name="Display">Jak velkou plochu má vzdálený systém vytvořit; Mac ukazuje svoje displeje a hodnotu ignoruje.</param>
/// <param name="KeyboardLayout">Rozložení ve Windows (KLID, např. 0x405), aby vzdálené Windows psaly totéž.</param>
public sealed record ConnectRequest(ConnectionProfile Profile, ISessionPrompts Prompts, DisplayRequest? Display = null, uint KeyboardLayout = 0);

// Terminál

public readonly record struct TerminalSize(int Columns, int Rows);

/// <summary>Běžící vzdálený shell.</summary>
public interface ITerminalSession : IAsyncDisposable
{
    /// <summary>Přečte další výstup. Kdo nečte, brzdí server, ne paměť. 0 znamená řádný konec; ztracené spojení
    /// vyhodí <see cref="IOException"/>, ale až po všem, co před ním dorazilo.</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default);

    /// <summary>Neblokuje, pořadí zůstane zachované i vůči <see cref="Resize"/>. Po konci relace se zahodí.</summary>
    void Send(ReadOnlyMemory<byte> data);
    void Resize(TerminalSize size);

    /// <summary>Heslo, které při přihlášení otevřelo klíč; pro obnovení spojení.</summary>
    string? UnlockedPassphrase { get; }

    /// <summary>Sdělení k přihlášení, třeba že klíč nešel použít a stačilo heslo.</summary>
    string? Notice { get; }

    /// <summary>Server přijal příkaz pro `tmux`, takže programy v něm výpadek přežijí.</summary>
    bool IsInTmux { get; }
}

/// <summary>Otevře terminál. Chybu hlásí jako <see cref="ConnectionFailedException"/>.</summary>
/// <param name="size">Dotaz na velikost až ve chvíli, kdy se shell spouští; okno se mezitím mohlo změnit.</param>
public delegate Task<ITerminalSession> TerminalConnector(
    ConnectRequest request, Func<TerminalSize> size, IProgress<ConnectionPhase> progress, CancellationToken cancellation);

// Klíče SSH

/// <summary>Co se o klíči smí ukázat. Tajná část tu není.</summary>
/// <param name="PublicKey">Veřejný klíč ve tvaru, jaký používá SSH.</param>
/// <param name="AsksForPassphrase">Klíč je chráněný heslem, které uživatel nechtěl uložit.</param>
public sealed record SshKeyInfo(Guid Id, string Name, string Algorithm, byte[] PublicKey, bool AsksForPassphrase);

/// <param name="File">Soubor s klíčem; chráněný heslem zůstává zašifrovaný.</param>
public sealed record StoredSshKey(SshKeyInfo Info, byte[] File, string? Passphrase)
{
    public override string ToString() => $"StoredSshKey({Info.Name})";
}

/// <summary>Soukromé klíče na tomhle počítači, zašifrované pro přihlášeného uživatele Windows. Chyby hlásí jako
/// <see cref="SecretStoreException"/>.</summary>
public interface ISshKeyStore
{
    IReadOnlyList<SshKeyInfo> List();

    /// <summary>Soubory, které při posledním <see cref="List"/> nešly přečíst.</summary>
    IReadOnlyList<string> UnreadableFiles => [];

    StoredSshKey? Load(Guid id);
    void Save(StoredSshKey key);
    void Delete(Guid id);

    /// <summary>Klíč tohoto počítače: 32 bajtů soukromé části Ed25519. Null, dokud nevznikl.</summary>
    byte[]? LoadDeviceKey();
    void SaveDeviceKey(byte[] seed);
}
