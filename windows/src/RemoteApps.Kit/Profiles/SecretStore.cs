using System.Collections.Concurrent;

namespace RemoteApps.Kit;

/// <param name="Server">Server, který heslo přijal (<see cref="ConnectionProfile.Server"/>). Jinému se nikdy samo
/// nepošle, ani když se profil mezitím změnil.</param>
public sealed record SavedCredentials(string Username, string Password, string Server)
{
    public override string ToString() => "SavedCredentials(…)";
}

/// <summary>Úložiště hesel odmítlo. Text je pro uživatele a nikdy neobsahuje heslo.</summary>
public sealed class SecretStoreException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Hesla k profilům. Chyby hlásí jako <see cref="SecretStoreException"/>.</summary>
public interface ISecretStore
{
    SavedCredentials? Load(Guid profile);
    void Save(Guid profile, SavedCredentials credentials);
    /// <summary>Smazat heslo, které neexistuje, není chyba.</summary>
    void Delete(Guid profile);
}

/// <summary>Jen v paměti; pro testy a ukázku.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<Guid, SavedCredentials> _items = new();

    public SavedCredentials? Load(Guid profile) => _items.GetValueOrDefault(profile);
    public void Save(Guid profile, SavedCredentials credentials) => _items[profile] = credentials;
    public void Delete(Guid profile) => _items.TryRemove(profile, out _);
}
