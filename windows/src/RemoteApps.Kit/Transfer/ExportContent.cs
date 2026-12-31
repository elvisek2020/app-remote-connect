using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RemoteApps.Kit.JsonFile;

namespace RemoteApps.Kit;

/// <param name="IsSsh">Heslo k SSH, ne k ploše. Null je druh, který tahle verze nezná.</param>
/// <param name="Server">Server, kterému heslo patří, ve tvaru <see cref="ConnectionProfile.Server"/>.</param>
public sealed record ExportedPassword(Guid Profile, bool? IsSsh, string Username, string Password, string Server)
{
    public override string ToString() => "ExportedPassword(…)";
}

/// <summary>SSH klíč z exportu, dokud ho nikdo neověřil.</summary>
public sealed record ExportedKey(Guid Id, string Name, string Algorithm, byte[] PublicKey, byte[] File, string? Passphrase)
{
    public override string ToString() => "ExportedKey(…)";
}

/// <summary>Proč se něco ze souboru neuloží, i když je zbytek v pořádku.</summary>
public enum ImportSkip
{
    NewerVersion, UnknownKind, Invalid,
    /// <summary>Stejné připojení nebo složka tu je v souboru, který nejde přečíst, a ten se nesmí přepsat.</summary>
    UnreadableHere,
    Key, ForeignPassword, LongPassword,
    /// <summary>Aplikace pro Windows tunel neumí a má u připojení jen jedno heslo.</summary>
    TunnelPassword,
}

/// <summary>Rozšifrovaný obsah exportu. I se správným heslem je cizí, takže se tu kontroluje všechno, co jde bez úložišť.</summary>
public sealed class ExportContent
{
    /// <summary>Víc položek nikdo nemá a jejich ukládání by aplikaci zastavilo.</summary>
    internal const int MostItems = 2_000, MostKeys = 200;
    /// <summary>Delší údaje jsou poškozené nebo zákeřné; adresa má v DNS nejvýš 253 znaků. Počítají se znaky, jak je vidí
    /// uživatel, stejně jako v aplikaci pro Apple.</summary>
    internal const int LongestHost = 255, LongestAccount = 256, LongestTitle = 500, LongestChoice = 64;
    /// <summary>Hesla i hesla ke klíči, v bajtech UTF-8.</summary>
    internal const int LongestPassword = 4096;

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<ImportSkip, int> _skipped = [];

    private ExportContent() { }

    public IReadOnlyList<Folder> Folders { get; private set; } = [];
    public IReadOnlyList<ConnectionProfile> Profiles { get; private set; } = [];
    public IReadOnlyList<ExportedPassword> Passwords { get; private set; } = [];
    public IReadOnlyList<ExportedKey> Keys { get; private set; } = [];
    public IReadOnlyDictionary<ImportSkip, int> Skipped => _skipped;

    /// <summary>Připojení v souboru i s těmi, která se přeskočila.</summary>
    internal HashSet<Guid> ProfileIds { get; } = [];
    /// <summary>Složky, na které v souboru nějaké připojení ukazuje, i kdyby se přeskočilo.</summary>
    internal HashSet<Guid> UsedFolders { get; } = [];
    /// <summary>Veřejné klíče, jak je soubor uvádí, i u klíčů, které neprošly.</summary>
    internal Dictionary<Guid, byte[]> StatedKeys { get; } = [];

    // Čtení

    /// <summary>Text si řetězce zkopíruje, takže volající může <paramref name="data"/> hned smazat.</summary>
    /// <exception cref="ExportException"/>
    internal static ExportContent Read(ReadOnlyMemory<byte> data)
    {
        try
        {
            using var document = JsonDocument.Parse(data, Strict);
            var root = document.RootElement;
            if (IsNewer(root)) throw new ExportException(ExportProblem.Newer);
            var content = new ExportContent();
            content.Folders = [.. Items(root, "folders", MostItems, []).Select(content.ReadFolder).OfType<Folder>()];
            content.Profiles = [.. Items(root, "profiles", MostItems, content.ProfileIds).Select(content.ReadProfile).OfType<ConnectionProfile>()];
            content.Passwords = [.. Required(root, "credentials").EnumerateArray().Select(ReadPassword)];
            content.Keys = [.. Items(root, "keys", MostKeys, []).Select(content.ReadKey).OfType<ExportedKey>()];
            if (content.Passwords.Count > 2 * MostItems || content.Passwords.Where(password => password.IsSsh is not null).CountBy(password => (password.Profile, password.IsSsh)).Any(group => group.Value > 1))
                throw new InvalidDataException("Dvě hesla k jednomu připojení.");
            return content;
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or InvalidDataException)
        {
            // Bez příčiny: její text by mohl nést kus obsahu.
            throw new ExportException(ExportProblem.Unreadable);
        }
    }

    /// <summary>Položky seznamu; dvě se stejným číslem znamenají, že se souboru nedá věřit.</summary>
    private static List<JsonElement> Items(JsonElement root, string name, int most, HashSet<Guid> ids)
    {
        var list = Required(root, name);
        if (list.GetArrayLength() > most) throw new InvalidDataException("Moc položek.");
        List<JsonElement> items = [.. list.EnumerateArray()];
        foreach (var item in items)
        {
            // Položka z novější verze může mít číslo v jakémkoli tvaru, ale pořád ho mít musí.
            if (!item.TryGetProperty("id", out var id)) throw new InvalidDataException("Chybí číslo položky.");
            if (id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var known) ? !ids.Add(known) : !IsNewer(item)) throw new InvalidDataException("Špatné číslo položky.");
        }
        return items;
    }

    /// <summary>Obsah, připojení i složky mají zatím stejnou verzi formátu. Nižší než 1 nikdy nebyla.</summary>
    private static bool IsNewer(JsonElement item) => Required(item, "schema").GetInt32() is var schema and >= 1
        ? schema > ConnectionProfile.CurrentSchema : throw new InvalidDataException("Neplatná verze.");

    private Folder? ReadFolder(JsonElement item)
    {
        if (IsNewer(item)) return Skip<Folder>(ImportSkip.NewerVersion);
        var folder = FolderFile.Decode(item);
        folder = folder with { Name = Plain(folder.Name) };
        var isValid = Folder.IsNameValid(folder.Name) && IsPlain(folder.Name, Folder.LongestName) && IsPlain(folder.Icon, LongestChoice) && IsPlain(folder.Color, LongestChoice);
        return isValid ? folder : Skip<Folder>(ImportSkip.Invalid);
    }

    private ConnectionProfile? ReadProfile(JsonElement item)
    {
        if (Optional(item, "folder") is { ValueKind: JsonValueKind.String } folder && folder.TryGetGuid(out var used)) UsedFolders.Add(used);
        if (IsNewer(item)) return Skip<ConnectionProfile>(ImportSkip.NewerVersion);
        if (ProfileFile.Kind(String(item, "kind")) is null) return Skip<ConnectionProfile>(ImportSkip.UnknownKind);
        var profile = ProfileFile.Decode(item).Trimmed();
        profile = profile with { Name = Plain(profile.Name) };
        // Neznámou volbu klávesnice aplikace bere jako výchozí, ale musí to být text v mezích jako u ikony složky.
        var isValid = profile.IsComplete && IsPlain(Optional(item, "windowsKeyboard")?.GetString() ?? "", LongestChoice)
            && IsPlain(profile.Name, LongestTitle) && IsHost(profile.Host) && IsAccount(profile.Username)
            && (profile.Tunnel is not { } tunnel || IsHost(tunnel.Host) && IsAccount(tunnel.Username));
        return isValid ? profile : Skip<ConnectionProfile>(ImportSkip.Invalid);
    }

    private static ExportedPassword ReadPassword(JsonElement item) => new(
        Required(item, "profile").GetGuid(),
        String(item, "kind") switch { "ssh" => true, "screenSharing" => false, _ => null },
        String(item, "username"), String(item, "password"), String(item, "server"));

    private ExportedKey? ReadKey(JsonElement item)
    {
        // Pole se musí dát přečíst, ale jestli se na heslo ptát, pozná aplikace z klíče samotného.
        Required(item, "asksForPassphrase").GetBoolean();
        var key = new ExportedKey(
            Required(item, "id").GetGuid(), Plain(String(item, "name")), String(item, "algorithm"), Required(item, "publicKey").GetBytesFromBase64(),
            Required(item, "file").GetBytesFromBase64(), Optional(item, "passphrase")?.GetString());
        StatedKeys[key.Id] = key.PublicKey;
        return IsPlain(key.Name, LongestTitle) && !IsTooLong(key.Passphrase ?? "") ? key : Skip<ExportedKey>(ImportSkip.Key);
    }

    private T? Skip<T>(ImportSkip reason) where T : class
    {
        _skipped[reason] = _skipped.GetValueOrDefault(reason) + 1;
        return null;
    }

    /// <summary>Název se jen ukazuje, takže stačí, aby nerozhodil řádky ani otázky v dialogu.</summary>
    private static string Plain(string text) => string.Concat(text.EnumerateRunes().Select(rune => IsInvisible(rune) ? " " : rune.ToString())).Trimmed();

    private static bool IsHost(string host) =>
        IsPlain(host, LongestHost) && !host.EnumerateRunes().Any(rune => Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format);

    internal static bool IsAccount(string name) => IsPlain(name, LongestAccount);

    internal static bool IsTooLong(string password) => Encoding.UTF8.GetByteCount(password) > LongestPassword;

    /// <summary>Jeden viditelný znak může mít libovolně mnoho bajtů, proto se hlídá obojí.</summary>
    private static bool IsPlain(string text, int longest) =>
        Encoding.UTF8.GetByteCount(text) <= longest * 32 && new StringInfo(text).LengthInTextElements <= longest && !text.EnumerateRunes().Any(IsInvisible);

    /// <summary>Řídicí znaky, konce řádků a přepínání směru písma, které by ukázalo jinou adresu nebo účet.</summary>
    private static bool IsInvisible(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        || rune.Value is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069 or 0x200E or 0x200F;

    // Zápis

    /// <summary>Zašifrovaný soubor se vším, co jde přenést do jiného zařízení. Klíč tohoto počítače, schválené servery
    /// a certifikáty v něm nejsou nikdy.</summary>
    /// <param name="includesSecrets">False: bez hesel a SSH klíčů.</param>
    /// <returns>Soubor a to, co se do něj nedostalo.</returns>
    /// <exception cref="ExportException">Výsledek by žádná aplikace nepřečetla, protože je moc velký nebo je v něm moc položek.</exception>
    /// <exception cref="SecretStoreException">Seznam klíčů nejde přečíst.</exception>
    /// <exception cref="IOException"/>
    /// <exception cref="UnauthorizedAccessException"/>
    public static async Task<(byte[] File, IReadOnlyList<string> Missing)> ExportAsync(
        ProfileStore profiles, FolderStore folders, ISecretStore secrets, ISshKeyStore keys, bool includesSecrets, string password)
    {
        // Úložiště patří vláknu rozhraní, šifrování ne.
        var (content, missing) = Write(profiles, folders, secrets, keys, includesSecrets);
        try { return (await Task.Run(() => ExportFile.Encrypt(content, password)), missing); }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    internal static (byte[] Content, List<string> Missing) Write(ProfileStore profiles, FolderStore folders, ISecretStore secrets, ISshKeyStore keys, bool includesSecrets)
    {
        List<string> missing = [.. folders.UnreadableFiles, .. profiles.UnreadableFiles];
        JsonArray folderList = [], profileList = [], passwordList = [], keyList = [];
        void Add(JsonArray list, string title, Func<JsonNode?> read)
        {
            try { if (read() is { } item) list.Add(item); }
            catch (Exception error) when (error is SecretStoreException or NewerProfileException) { missing.Add($"{title}: {error.Message}"); }
        }

        foreach (var folder in folders.Folders) Add(folderList, folder.Name, () => JsonNode.Parse(folders.Export(folder)));
        if (folderList.Count > MostItems) throw new ExportException(ExportProblem.TooManyFolders);
        foreach (var profile in profiles.Profiles) Add(profileList, profile.DisplayName, () => JsonNode.Parse(profiles.Export(profile)));
        if (profileList.Count > MostItems) throw new ExportException(ExportProblem.TooManyProfiles);
        if (includesSecrets)
        {
            foreach (var profile in profiles.Profiles)
            {
                Add(passwordList, $"Heslo k {profile.DisplayName}", () => secrets.Load(profile.Id) is { } saved && profile.Accepts(saved.Server, saved.Username)
                    ? new JsonObject
                    {
                        ["profile"] = Text(profile.Id), ["kind"] = profile.Kind == ProfileKind.Ssh ? "ssh" : "screenSharing",
                        ["username"] = saved.Username, ["password"] = saved.Password, ["server"] = saved.Server,
                    }
                    : null);
            }
            foreach (var info in keys.List()) Add(keyList, $"Klíč {info.Name}", () => keys.Load(info.Id) is { } key ? Write(key) : null);
            missing.AddRange(keys.UnreadableFiles);
            if (keyList.Count > MostKeys) throw new ExportException(ExportProblem.TooManyKeys);
        }
        var content = new JsonObject { ["schema"] = 1, ["folders"] = folderList, ["profiles"] = profileList, ["credentials"] = passwordList, ["keys"] = keyList };
        return (JsonSerializer.SerializeToUtf8Bytes(content, Compact), missing);
    }

    private static JsonObject Write(StoredSshKey key)
    {
        var item = new JsonObject
        {
            ["id"] = Text(key.Info.Id), ["name"] = key.Info.Name, ["algorithm"] = key.Info.Algorithm, ["publicKey"] = Convert.ToBase64String(key.Info.PublicKey),
            ["asksForPassphrase"] = key.Info.AsksForPassphrase, ["file"] = Convert.ToBase64String(SshKeys.Rewrapped(key.File)),
        };
        if (key.Passphrase is not null) item["passphrase"] = key.Passphrase;
        return item;
    }
}
