namespace RemoteApps.Kit;

/// <summary>Uložená připojení. Vlastní heslo k nim je v <see cref="ISecretStore"/>.</summary>
/// <param name="logins">Přístupové údaje, podle kterých se při uložení opisuje jméno účtu.</param>
public sealed class ProfileStore(string directory, ISecretStore secrets, LoginStore? logins = null) : RecordStore<ConnectionProfile>(directory)
{
    /// <summary>Seřazené podle zobrazeného jména. Pořadí v seznamu určuje <see cref="LibraryTree"/>.</summary>
    public IReadOnlyList<ConnectionProfile> Profiles => Items;

    private protected override ConnectionProfile Decode(ReadOnlyMemory<byte> data) => ProfileFile.Decode(data);
    private protected override byte[] Encode(ConnectionProfile profile, ReadOnlyMemory<byte>? existing) => ProfileFile.Encode(profile, existing);
    private protected override Guid IdOf(ConnectionProfile profile) => profile.Id;
    private protected override string TitleOf(ConnectionProfile profile) => profile.DisplayName;

    /// <summary>Uloží profil. Když se změnil server, účet nebo terminál za plochu, zahodí nejdřív vlastní heslo, které k němu
    /// patřilo. Účet se bere z přístupových údajů, pokud je připojení má.</summary>
    /// <exception cref="NewerProfileException">Soubor mezitím přepsala novější verze aplikace.</exception>
    public void Save(ConnectionProfile profile)
    {
        profile = profile.Normalized();
        // Kdyby údaje jednou zmizely, připojení musí vědět, ke kterému účtu se hlásilo.
        if (logins?.Of(profile) is { } login) profile = profile with { Username = login.Username };
        Write(profile, () =>
        {
            if (Find(profile.Id) is { } old && profile.InvalidatesPassword(old)) secrets.Delete(profile.Id);
        });
    }

    /// <summary>Smaže profil i s heslem.</summary>
    public void Delete(Guid id)
    {
        secrets.Delete(id);
        Remove(id);
    }
}

/// <summary>Složka by vznikla v cyklu nebo hlouběji než na <see cref="LibraryTree.DeepestLevel"/>. úrovni.</summary>
public sealed class FolderPlacementException() : Exception($"Složky jdou vložit do sebe nejvýš v {LibraryTree.DeepestLevel} úrovních a složka nemůže být sama v sobě.");

/// <summary>Složky, do kterých jsou připojení roztříděná.</summary>
public sealed class FolderStore(string directory) : RecordStore<Folder>(directory)
{
    /// <summary>Seřazené podle názvu. Pořadí v seznamu určuje <see cref="LibraryTree"/>.</summary>
    public IReadOnlyList<Folder> Folders => Items;

    private protected override Folder Decode(ReadOnlyMemory<byte> data) => FolderFile.Decode(data);
    private protected override byte[] Encode(Folder folder, ReadOnlyMemory<byte>? existing) => FolderFile.Encode(folder, existing);
    private protected override Guid IdOf(Folder folder) => folder.Id;
    private protected override string TitleOf(Folder folder) => folder.Name;

    /// <exception cref="NewerProfileException">Soubor mezitím přepsala novější verze aplikace.</exception>
    /// <exception cref="FolderPlacementException">Nová nadřazená složka nejde použít. Dosavadní nevadí, ani kdyby byla špatně.
    /// Přesuny stávajících složek patří do <see cref="Library"/>.</exception>
    public void Save(Folder folder)
    {
        if (folder.Parent != Find(folder.Id)?.Parent && !new LibraryTree(Folders, []).CanMove(folder.Id, folder.Parent)) throw new FolderPlacementException();
        Write(folder);
    }

    /// <summary>Import ukládá i to, co by uživatel uložit nemohl; <see cref="LibraryTree"/> si s tím poradí.</summary>
    internal void Restore(Folder folder) => Write(folder);

    /// <summary>Smaže jen složku. Její obsah přesouvá <see cref="Library.Delete(Folder)"/>.</summary>
    internal void Delete(Guid id) => Remove(id);
}

/// <summary>Přístupové údaje. Heslo k nim je v <see cref="ISecretStore"/>.</summary>
public sealed class LoginStore(string directory, ISecretStore secrets) : RecordStore<SharedLogin>(directory)
{
    /// <summary>Seřazené podle názvu.</summary>
    public IReadOnlyList<SharedLogin> Logins => Items;

    private protected override SharedLogin Decode(ReadOnlyMemory<byte> data) => SharedLoginFile.Decode(data);
    private protected override byte[] Encode(SharedLogin login, ReadOnlyMemory<byte>? existing) => SharedLoginFile.Encode(login, existing);
    private protected override Guid IdOf(SharedLogin login) => login.Id;
    private protected override string TitleOf(SharedLogin login) => login.Name;

    /// <summary>Údaje, kterými se připojení přihlašuje. Null znamená vlastní, i když ukazuje na údaje, které tu nejsou.</summary>
    public SharedLogin? Of(ConnectionProfile profile) => profile.Login is { } id ? Find(id) : null;

    /// <summary>Připojení s účtem a klíčem, které pro něj opravdu platí.</summary>
    public ConnectionProfile Resolve(ConnectionProfile profile) =>
        Of(profile) is { } login ? profile with { Username = login.Username, SshLogin = login.SshLogin } : profile;

    /// <summary>Jestli je k údajům uložené heslo, které platí pro jejich účet.</summary>
    /// <exception cref="SecretStoreException"/>
    public bool HasPassword(SharedLogin login) => Password(login) is not null;

    /// <exception cref="SecretStoreException"/>
    internal string? Password(SharedLogin login) => secrets.Load(login.Id, SecretKind.Login) is { Server: "" } saved && TextRules.IsSameAccount(saved.Username, login.Username) ? saved.Password : null;

    /// <summary>Uloží údaje odjinud než z okna, kde je vidět i heslo. Heslo patří účtu, takže s jiným jménem přestane platit.</summary>
    /// <exception cref="NewerProfileException">Soubor mezitím přepsala novější verze aplikace.</exception>
    public void Save(SharedLogin login) => Write(login, () =>
    {
        // Heslo po údajích, které tu už nejsou, se nesmí připojit k novým se stejným číslem.
        if (Find(login.Id) is not { } old || !TextRules.IsSameAccount(old.Username, login.Username)) secrets.Delete(login.Id, SecretKind.Login);
    });

    /// <summary>Uloží údaje z okna, ve kterém uživatel vidí i heslo.</summary>
    /// <param name="password">Null nechá uložené heslo, i když se změnilo jméno. Prázdné ho smaže.</param>
    /// <inheritdoc cref="Save(SharedLogin)"/>
    public void Save(SharedLogin login, string? password)
    {
        SavedCredentials? previous = null;
        var isChanged = false;
        void Store(SavedCredentials? credentials)
        {
            if (credentials is null) secrets.Delete(login.Id, SecretKind.Login); else secrets.Save(login.Id, credentials, SecretKind.Login);
        }
        try
        {
            Write(login, () =>
            {
                var old = Find(login.Id);
                if (password is null && old?.Username == login.Username) return;
                previous = secrets.Load(login.Id, SecretKind.Login);
                var kept = password ?? (old is null ? null : Password(old));
                isChanged = true;
                Store(string.IsNullOrEmpty(kept) ? null : new(login.Username, kept, ""));
            });
        }
        catch (Exception error) when (isChanged && error is IOException or UnauthorizedAccessException)
        {
            // Údaje zůstaly staré, takže k nim patří i staré heslo.
            Store(previous);
            throw;
        }
    }

    /// <summary>Uloží údaje z importu. Heslo ze souboru přijde až nakonec, ale to dosavadní musí pryč hned: připojení ze stejného
    /// souboru by se k němu jinak dostala, kdyby se nové uložit nepodařilo.</summary>
    /// <param name="password">Heslo, které soubor nese; null, když žádné.</param>
    internal void Restore(SharedLogin login, string? password) => Write(login, () =>
    {
        if (Find(login.Id) is not { } old || !TextRules.IsSameAccount(old.Username, login.Username) || password is not null && password != Password(old))
            secrets.Delete(login.Id, SecretKind.Login);
    });

    /// <summary>Heslo zadané při připojování. False: údaje mezitím někdo smazal nebo jim změnil účet.</summary>
    internal bool Remember(SharedLogin login, string password)
    {
        if (Find(login.Id) is not { } current || !TextRules.IsSameAccount(current.Username, login.Username)) return false;
        secrets.Save(login.Id, new(current.Username, password, ""), SecretKind.Login);
        return true;
    }

    /// <summary>Smaže údaje i s heslem. Připojení a tunely, které je používají, od nich odpojí <see cref="Library.Delete(SharedLogin)"/>.</summary>
    internal void Delete(Guid id)
    {
        secrets.Delete(id, SecretKind.Login);
        Remove(id);
    }
}

/// <summary>SSH tunely. Aplikace pro Windows je zatím jen uchovává.</summary>
public sealed class TunnelStore(string directory) : RecordStore<SshTunnel>(directory)
{
    /// <summary>Seřazené podle názvu.</summary>
    public IReadOnlyList<SshTunnel> Tunnels => Items;

    private protected override SshTunnel Decode(ReadOnlyMemory<byte> data) => SshTunnelFile.Decode(data);
    private protected override byte[] Encode(SshTunnel tunnel, ReadOnlyMemory<byte>? existing) => SshTunnelFile.Encode(tunnel, existing);
    private protected override Guid IdOf(SshTunnel tunnel) => tunnel.Id;
    private protected override string TitleOf(SshTunnel tunnel) => tunnel.Name;

    /// <exception cref="NewerProfileException">Soubor mezitím přepsala novější verze aplikace.</exception>
    public void Save(SshTunnel tunnel) => Write(tunnel);

    /// <summary>Připojení, která přes tunel vedou, se bez něj nepřipojí.</summary>
    public void Delete(Guid id) => Remove(id);
}
