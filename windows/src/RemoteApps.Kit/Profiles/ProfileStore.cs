using System.Globalization;

namespace RemoteApps.Kit;

/// <summary>
/// Profily na disku, jeden soubor JSON na profil. Poškozený nebo novější soubor zůstane beze změny a ostatní
/// se načtou. Volá se z jednoho vlákna.
/// </summary>
public sealed class ProfileStore
{
    private readonly string _directory;
    private readonly ISecretStore _secrets;

    public ProfileStore(string directory, ISecretStore secrets)
    {
        _directory = directory;
        _secrets = secrets;
        Reload();
    }

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "Profiles");

    /// <summary>Seřazené podle zobrazeného jména.</summary>
    public IReadOnlyList<ConnectionProfile> Profiles { get; private set; } = [];

    /// <summary>Názvy souborů, které se nepodařilo přečíst.</summary>
    public IReadOnlyList<string> UnreadableFiles { get; private set; } = [];

    public event Action? Changed;

    public ConnectionProfile? Find(Guid id) => Profiles.FirstOrDefault(profile => profile.Id == id);

    public void Reload()
    {
        List<ConnectionProfile> loaded = [];
        List<string> unreadable = [];
        var files = Directory.Exists(_directory) ? Directory.GetFiles(_directory) : [];
        foreach (var file in files.Where(file => Path.GetExtension(file) == ".json"))
        {
            var name = Path.GetFileName(file);
            try
            {
                var profile = ProfileFile.Decode(File.ReadAllBytes(file));
                // Jméno souboru je klíč: kopie pod jiným jménem by přepisovala originál.
                if (name == ProfileFile.Name(profile.Id)) loaded.Add(profile); else unreadable.Add(name);
            }
            catch (Exception error) when (error is InvalidDataException or NewerProfileException or IOException or UnauthorizedAccessException)
            {
                unreadable.Add(name);
            }
        }
        unreadable.Sort(StringComparer.Ordinal);
        UnreadableFiles = unreadable;
        Publish(loaded);
    }

    /// <summary>Uloží profil. Když se změnil server nebo účet, zahodí nejdřív heslo, které k němu patřilo.</summary>
    /// <exception cref="NewerProfileException">Soubor mezitím přepsala novější verze aplikace.</exception>
    public void Save(ConnectionProfile profile)
    {
        Directory.CreateDirectory(_directory);
        var path = PathOf(profile.Id);
        var data = ProfileFile.Encode(profile, File.Exists(path) ? File.ReadAllBytes(path) : null);
        if (Find(profile.Id) is { } old && profile.InvalidatesPassword(old)) _secrets.Delete(profile.Id);
        WriteAtomically(path, data);
        Publish([.. Profiles.Where(known => known.Id != profile.Id), profile]);
    }

    /// <summary>Smaže profil i s heslem.</summary>
    public void Delete(Guid id)
    {
        _secrets.Delete(id);
        File.Delete(PathOf(id));
        Publish([.. Profiles.Where(profile => profile.Id != id)]);
    }

    private string PathOf(Guid id) => Path.Combine(_directory, ProfileFile.Name(id));

    private void Publish(List<ConnectionProfile> profiles)
    {
        var names = CultureInfo.CurrentCulture.CompareInfo;
        profiles.Sort((left, right) =>
        {
            // Jako Finder a Průzkumník: „Mac 2“ patří před „Mac 10“.
            var order = names.Compare(left.DisplayName, right.DisplayName, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
            return order != 0 ? order : string.CompareOrdinal(ProfileFile.Name(left.Id), ProfileFile.Name(right.Id));
        });
        Profiles = profiles;
        Changed?.Invoke();
    }

    private static void WriteAtomically(string path, byte[] data)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(data);
                // Bez zápisu až na disk by po výpadku proudu mohl zůstat prázdný soubor.
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
