namespace RemoteApps.Kit;

/// <summary>Uložená připojení. Heslo k nim je v <see cref="ISecretStore"/>.</summary>
public sealed class ProfileStore(string directory, ISecretStore secrets) : RecordStore<ConnectionProfile>(directory)
{
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "Profiles");

    /// <summary>Seřazené podle zobrazeného jména.</summary>
    public IReadOnlyList<ConnectionProfile> Profiles => Items;

    private protected override ConnectionProfile Decode(ReadOnlyMemory<byte> data) => ProfileFile.Decode(data);
    private protected override byte[] Encode(ConnectionProfile profile, ReadOnlyMemory<byte>? existing) => ProfileFile.Encode(profile, existing);
    private protected override Guid IdOf(ConnectionProfile profile) => profile.Id;
    private protected override string TitleOf(ConnectionProfile profile) => profile.DisplayName;

    /// <summary>Uloží profil. Když se změnil server, účet nebo terminál za plochu, zahodí nejdřív heslo, které k němu patřilo.</summary>
    /// <exception cref="NewerProfileException">Soubor mezitím přepsala novější verze aplikace.</exception>
    public void Save(ConnectionProfile profile) => Write(profile, () =>
    {
        if (Find(profile.Id) is { } old && profile.InvalidatesPassword(old)) secrets.Delete(profile.Id);
    });

    /// <summary>Smaže profil i s heslem.</summary>
    public void Delete(Guid id)
    {
        secrets.Delete(id);
        Remove(id);
    }
}

/// <summary>Složky, do kterých jsou připojení roztříděná.</summary>
public sealed class FolderStore(string directory) : RecordStore<Folder>(directory)
{
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "Folders");

    /// <summary>Seřazené podle názvu.</summary>
    public IReadOnlyList<Folder> Folders => Items;

    private protected override Folder Decode(ReadOnlyMemory<byte> data) => FolderFile.Decode(data);
    private protected override byte[] Encode(Folder folder, ReadOnlyMemory<byte>? existing) => FolderFile.Encode(folder, existing);
    private protected override Guid IdOf(Folder folder) => folder.Id;
    private protected override string TitleOf(Folder folder) => folder.Name;

    /// <exception cref="NewerProfileException">Soubor mezitím přepsala novější verze aplikace.</exception>
    public void Save(Folder folder) => Write(folder);

    /// <summary>Smaže jen složku. Připojení, která v ní byla, uvolní volající; do té doby platí, že jsou bez složky.</summary>
    public void Delete(Guid id) => Remove(id);
}
