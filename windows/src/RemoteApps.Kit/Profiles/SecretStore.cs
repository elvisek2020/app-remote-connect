using System.Collections.Concurrent;

namespace RemoteApps.Kit;

/// <param name="Server">Server, který heslo přijal (<see cref="ConnectionProfile.Server"/>). Jinému se nikdy samo
/// nepošle, ani když se profil mezitím změnil. U přístupových údajů je prázdný.</param>
public sealed record SavedCredentials(string Username, string Password, string Server)
{
    public override string ToString() => "SavedCredentials(…)";
}

/// <summary>Komu heslo patří. Číslo si u importu vybírá cizí soubor, takže připojení a přístupové údaje se stejným číslem
/// nesmí sdílet jedno místo.</summary>
public enum SecretKind { Connection, Login }

/// <summary>Úložiště hesel odmítlo. Text je pro uživatele a nikdy neobsahuje heslo.</summary>
public sealed class SecretStoreException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Hesla k připojením a přístupovým údajům. Chyby hlásí jako <see cref="SecretStoreException"/>.</summary>
public interface ISecretStore
{
    SavedCredentials? Load(Guid id, SecretKind kind = SecretKind.Connection);
    void Save(Guid id, SavedCredentials credentials, SecretKind kind = SecretKind.Connection);
    /// <summary>Smazat heslo, které neexistuje, není chyba.</summary>
    void Delete(Guid id, SecretKind kind = SecretKind.Connection);
}

/// <summary>Jen v paměti; pro testy.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<(Guid, SecretKind), SavedCredentials> _items = new();

    public SavedCredentials? Load(Guid id, SecretKind kind = SecretKind.Connection) => _items.GetValueOrDefault((id, kind));
    public void Save(Guid id, SavedCredentials credentials, SecretKind kind = SecretKind.Connection) => _items[(id, kind)] = credentials;
    public void Delete(Guid id, SecretKind kind = SecretKind.Connection) => _items.TryRemove((id, kind), out _);
}
