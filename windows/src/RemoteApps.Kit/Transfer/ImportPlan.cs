using System.Security.Cryptography;

namespace RemoteApps.Kit;

/// <param name="WithoutKey">Připojení, která se přepnou na heslo, protože jejich klíč v souboru ani v počítači není.</param>
public sealed record ImportPreview(int Folders, int Keys, int Passwords, int WithoutKey, IReadOnlyDictionary<ImportSkip, int> Skipped);

/// <param name="Kept">Stávající připojení, která zůstala beze změny.</param>
/// <param name="Failures">Co se nepodařilo uložit a proč.</param>
public sealed record ImportResult(int Added, int Overwritten, int Kept, int Folders, int Keys, int Passwords, int WithoutKey, IReadOnlyList<string> Failures);

/// <summary>Přečtený a ověřený export a co by se z něj uložilo. Dokud se nezavolá <see cref="Apply"/>, nic se nemění.
/// Patří vláknu rozhraní stejně jako úložiště.</summary>
public sealed class ImportPlan
{
    private readonly ExportContent _content;
    /// <summary>Číslo klíče v souboru a klíč, který prošel kontrolou.</summary>
    private readonly IReadOnlyList<(Guid Id, StoredSshKey Key)> _keys;
    private readonly ProfileStore _profileStore;
    private readonly FolderStore _folderStore;
    private readonly ISecretStore _secretStore;
    private readonly ISshKeyStore _keyStore;

    internal ImportPlan(ExportContent content, IReadOnlyList<(Guid, StoredSshKey)> keys, ProfileStore profiles, FolderStore folders, ISecretStore secrets, ISshKeyStore keyStore)
    {
        (_content, _keys) = (content, keys);
        (_profileStore, _folderStore, _secretStore, _keyStore) = (profiles, folders, secrets, keyStore);
        New = [.. content.Profiles.Where(profile => profiles.Find(profile.Id) is null && !profiles.IsUnreadable(profile.Id))];
        Existing = [.. content.Profiles.Where(profile => profiles.Find(profile.Id) is not null)];
    }

    /// <param name="check">Stejná kontrola jako při ručním importu klíče; null klíč odmítne. Volá se mimo vlákno rozhraní.</param>
    /// <exception cref="ExportException"/>
    /// <exception cref="OperationCanceledException"/>
    public static async Task<ImportPlan> OpenAsync(ExportFile file, string password, Func<ExportedKey, StoredSshKey?> check,
        ProfileStore profiles, FolderStore folders, ISecretStore secrets, ISshKeyStore keyStore, CancellationToken cancellation = default)
    {
        var (content, keys) = await Task.Run(() =>
        {
            var data = file.Decrypt(password);
            ExportContent content;
            try { content = ExportContent.Read(data); }
            finally { CryptographicOperations.ZeroMemory(data); }
            List<(Guid, StoredSshKey)> keys = [];
            foreach (var key in content.Keys)
            {
                cancellation.ThrowIfCancellationRequested();
                if (check(key) is { } checkedKey) keys.Add((key.Id, checkedKey));
                CryptographicOperations.ZeroMemory(key.File);
            }
            return (content, keys);
        }, cancellation);
        return new(content, keys, profiles, folders, secrets, keyStore);
    }

    /// <summary>Připojení, která tu ještě nejsou.</summary>
    public IReadOnlyList<ConnectionProfile> New { get; }
    /// <summary>Připojení se stejným číslem, jaké už tu je; v podobě ze souboru.</summary>
    public IReadOnlyList<ConnectionProfile> Existing { get; }

    /// <param name="overwrite">Přepsat stávající připojení a jejich složky.</param>
    /// <exception cref="SecretStoreException">Klíče v tomto počítači nejdou přečíst.</exception>
    public ImportPreview Preview(bool overwrite)
    {
        var known = _keyStore.List();
        var profiles = Profiles(overwrite);
        HashSet<Guid> usable = [.. Usable(known), .. _keys.Select(key => key.Id)];
        var publicKeys = known.Select(key => Convert.ToBase64String(key.PublicKey)).ToHashSet();
        var skipped = new Dictionary<ImportSkip, int>(_content.Skipped);
        void Skip(ImportSkip reason, int count) { if (count > 0) skipped[reason] = skipped.GetValueOrDefault(reason) + count; }

        Skip(ImportSkip.UnreadableHere, _content.Profiles.Count(profile => _profileStore.IsUnreadable(profile.Id)) + Folders(profiles, overwrite).Count(folder => _folderStore.IsUnreadable(folder.Id)));
        Skip(ImportSkip.Key, _content.Keys.Count - _keys.Count);
        var importing = profiles.ToDictionary(profile => profile.Id);
        foreach (var password in _content.Passwords)
        {
            // K připojení, které se neukládá, je důvod už jinde, nebo ho uživatel sám nechal být.
            if (importing.TryGetValue(password.Profile, out var profile) ? Fits(password, profile) : _content.ProfileIds.Contains(password.Profile)) continue;
            Skip(password.IsSsh switch
            {
                null => ImportSkip.UnknownKind,
                true when profile is { Kind: ProfileKind.MacScreenSharing, Tunnel: not null } => ImportSkip.TunnelPassword,
                _ when ExportContent.IsTooLong(password.Password) => ImportSkip.LongPassword,
                _ => ImportSkip.ForeignPassword,
            }, 1);
        }
        return new(
            Folders(profiles, overwrite).Count(folder => !_folderStore.IsUnreadable(folder.Id)),
            _keys.Count(key => publicKeys.Add(Convert.ToBase64String(key.Key.Info.PublicKey))),
            _content.Passwords.Count(password => importing.TryGetValue(password.Profile, out var profile) && Fits(password, profile)),
            profiles.Count(profile => profile.ImportedKey is { } key && !usable.Contains(key)),
            skipped);
    }

    /// <summary>Uloží klíče, složky, připojení a nakonec hesla. Co nejde uložit, zapíše do výsledku a pokračuje.</summary>
    /// <inheritdoc cref="Preview"/>
    public ImportResult Apply(bool overwrite)
    {
        List<string> failures = [];
        bool Try(string what, Action save)
        {
            try { save(); return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecretStoreException or NewerProfileException)
            {
                failures.Add($"{what}: {error.Message}");
                return false;
            }
        }

        List<SshKeyInfo> known = [.. _keyStore.List()];
        // Klíč ze souboru a klíč v počítači, který ho zastoupí.
        var keyIds = Usable(known).ToDictionary(id => id);
        var savedKeys = 0;
        foreach (var (id, key) in _keys)
        {
            if (known.Find(other => other.PublicKey.AsSpan().SequenceEqual(key.Info.PublicKey)) is { } same)
            {
                keyIds[id] = same.Id;
                continue;
            }
            // Jiný klíč se stejným číslem se nesmí přepsat, ani když ten zdejší nejde přečíst.
            var isTaken = IsTaken(id);
            // Kdyby se uložení nepovedlo, připojení by jinak dostalo ten zdejší.
            if (isTaken) keyIds.Remove(id);
            var saved = key with { Info = key.Info with { Id = isTaken ? Guid.NewGuid() : id } };
            if (!Try($"Klíč {key.Info.Name}", () => _keyStore.Save(saved))) continue;
            known.Add(saved.Info);
            keyIds[id] = saved.Info.Id;
            savedKeys++;
        }

        var profiles = Profiles(overwrite);
        int savedFolders = 0, added = 0, overwritten = 0, withoutKey = 0, savedPasswords = 0;
        _folderStore.Together(() =>
        {
            foreach (var folder in Folders(profiles, overwrite).Where(folder => !_folderStore.IsUnreadable(folder.Id)))
                if (Try($"Složka {folder.Name}", () => _folderStore.Save(folder))) savedFolders++;
        });

        Dictionary<Guid, ConnectionProfile> imported = [];
        _profileStore.Together(() =>
        {
            foreach (var original in profiles)
            {
                var profile = original;
                if (profile.ImportedKey is { } key)
                    profile = keyIds.TryGetValue(key, out var usable) ? profile with { ImportedKey = usable } : profile with { SshLogin = new SshLoginMethod.Password() };
                var isNew = _profileStore.Find(profile.Id) is null;
                if (!Try($"Připojení {profile.DisplayName}", () => _profileStore.Save(profile))) continue;
                imported[profile.Id] = profile;
                if (isNew) added++; else overwritten++;
                if (original.ImportedKey is not null && profile.ImportedKey is null) withoutKey++;
            }
            foreach (var password in _content.Passwords)
            {
                if (!imported.TryGetValue(password.Profile, out var profile) || !Fits(password, profile)) continue;
                if (Try($"Heslo k {profile.DisplayName}", () => _secretStore.Save(profile.Id, new(profile.Username.Length == 0 ? password.Username : profile.Username, password.Password, password.Server)))) savedPasswords++;
            }
        });
        return new(added, overwritten, overwrite ? 0 : Existing.Count, savedFolders, savedKeys, savedPasswords, withoutKey, failures);
    }

    /// <summary>Klíče v počítači, na které smí připojení ze souboru ukazovat svým číslem. Když soubor pod tím číslem uvádí jiný
    /// klíč a ten neprošel kontrolou, nesmí ho zdejší zastoupit.</summary>
    private IEnumerable<Guid> Usable(IEnumerable<SshKeyInfo> known)
    {
        var accepted = _keys.Select(key => key.Id).ToHashSet();
        return known.Where(key => accepted.Contains(key.Id) || !_content.StatedKeys.TryGetValue(key.Id, out var stated) || key.PublicKey.AsSpan().SequenceEqual(stated))
            .Select(key => key.Id);
    }

    private IReadOnlyList<ConnectionProfile> Profiles(bool overwrite) => overwrite ? [.. New, .. Existing] : New;

    /// <summary>Složky, které používá některé z ukládaných připojení, a nové, které jsou prázdné už v souboru.</summary>
    private List<Folder> Folders(IReadOnlyList<ConnectionProfile> profiles, bool overwrite)
    {
        var used = profiles.Select(profile => profile.Folder).ToHashSet();
        return [.. _content.Folders.Where(folder => _folderStore.Find(folder.Id) is null
            ? used.Contains(folder.Id) || !_content.UsedFolders.Contains(folder.Id)
            : overwrite && used.Contains(folder.Id))];
    }

    /// <summary>Správce přihlašovacích údajů má u každého připojení jedno heslo, a to k serveru, ne k tunelu.</summary>
    private static bool Fits(ExportedPassword password, ConnectionProfile profile) =>
        password.IsSsh == (profile.Kind == ProfileKind.Ssh) && password.Password.Length > 0 && !ExportContent.IsTooLong(password.Password)
        && password.Username.Length > 0 && ExportContent.IsAccount(password.Username)
        && profile.Accepts(password.Server, password.Username);

    private bool IsTaken(Guid id)
    {
        try { return _keyStore.Load(id) is not null; }
        catch (SecretStoreException) { return true; }
    }
}
