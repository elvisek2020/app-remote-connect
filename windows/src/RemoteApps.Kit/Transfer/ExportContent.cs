using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RemoteApps.Kit.JsonFile;

namespace RemoteApps.Kit;

/// <summary>Druh hesla v exportu: k SSH, k ploše Macu nebo Windows, a k přístupovým údajům.</summary>
public enum ExportedPasswordKind { Ssh, ScreenSharing, Login }

/// <param name="Owner">Číslo připojení, tunelu nebo přístupových údajů.</param>
/// <param name="Kind">Null je druh, který tahle verze nezná.</param>
/// <param name="Server">Server, kterému heslo patří, ve tvaru <see cref="ConnectionProfile.Server"/>. U přístupových údajů je prázdný.</param>
public sealed record ExportedPassword(Guid Owner, ExportedPasswordKind? Kind, string Username, string Password, string Server)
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
    /// <summary>Stejná položka tu je v souboru, který nejde přečíst, a ten se nesmí přepsat.</summary>
    UnreadableHere,
    Key, ForeignPassword, LongPassword,
    /// <summary>Aplikace pro Windows tunel neumí a má u připojení jen jedno heslo.</summary>
    TunnelPassword,
}

/// <summary>Rozšifrovaný obsah exportu. I se správným heslem je cizí, takže se tu kontroluje všechno, co jde bez úložišť.</summary>
public sealed class ExportContent
{
    /// <summary>Víc položek nikdo nemá a jejich ukládání by aplikaci zastavilo.</summary>
    internal const int MostItems = 2_000, MostLogins = 500, MostKeys = 200;

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<ImportSkip, int> _skipped = [];

    private ExportContent() { }

    public IReadOnlyList<Folder> Folders { get; private set; } = [];
    public IReadOnlyList<ConnectionProfile> Profiles { get; private set; } = [];
    public IReadOnlyList<SharedLogin> Logins { get; private set; } = [];
    public IReadOnlyList<SshTunnel> Tunnels { get; private set; } = [];
    public IReadOnlyList<ExportedPassword> Passwords { get; private set; } = [];
    public IReadOnlyList<ExportedKey> Keys { get; private set; } = [];
    public IReadOnlyDictionary<ImportSkip, int> Skipped => _skipped;

    /// <summary>Připojení v souboru i s těmi, která se přeskočila.</summary>
    internal HashSet<Guid> ProfileIds { get; } = [];
    /// <summary>Přístupové údaje a tunely v souboru i s těmi, které se přeskočily.</summary>
    internal HashSet<Guid> LoginIds { get; } = [];
    internal HashSet<Guid> TunnelIds { get; private set; } = [];
    /// <summary>Složky, na které v souboru nějaké připojení ukazuje, i kdyby se přeskočilo.</summary>
    internal HashSet<Guid> UsedFolders { get; } = [];
    /// <summary>Veřejné klíče, jak je soubor uvádí, i u klíčů, které neprošly.</summary>
    internal Dictionary<Guid, byte[]> StatedKeys { get; } = [];

    /// <summary>Tentýž obsah, ve kterém mají některé tunely jiné číslo.</summary>
    internal ExportContent Renumbered(IReadOnlyDictionary<Guid, Guid> tunnels)
    {
        var copy = (ExportContent)MemberwiseClone();
        Guid New(Guid id) => tunnels.GetValueOrDefault(id, id);
        copy.Tunnels = [.. Tunnels.Select(tunnel => tunnel with { Id = New(tunnel.Id) })];
        copy.Profiles = [.. Profiles.Select(profile => profile.SshTunnel is { } tunnel ? profile with { SshTunnel = New(tunnel) } : profile)];
        copy.Passwords = [.. Passwords.Select(password => password with { Owner = New(password.Owner) })];
        copy.TunnelIds = [.. TunnelIds.Select(New)];
        return copy;
    }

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
            // Starší soubory je nemají.
            content.Logins = [.. Items(root, "logins", MostLogins, content.LoginIds, isRequired: false).Select(content.ReadLogin).OfType<SharedLogin>()];
            content.Tunnels = [.. Items(root, "tunnels", MostLogins, content.TunnelIds, isRequired: false).Select(content.ReadTunnel).OfType<SshTunnel>()];
            content.Profiles = [.. Items(root, "profiles", MostItems, content.ProfileIds, newest: ConnectionProfile.CurrentSchema).Select(content.ReadProfile).OfType<ConnectionProfile>()];
            // Podle čísla se pozná, komu patří heslo, takže se nesmí opakovat ani mezi druhy.
            if (content.ProfileIds.Overlaps(content.LoginIds) || content.ProfileIds.Overlaps(content.TunnelIds) || content.LoginIds.Overlaps(content.TunnelIds))
                throw new InvalidDataException("Dvě položky se stejným číslem.");
            content.Passwords = [.. Required(root, "credentials").EnumerateArray().Select(ReadPassword)];
            content.Keys = [.. Items(root, "keys", MostKeys, []).Select(content.ReadKey).OfType<ExportedKey>()];
            if (content.Passwords.Count > 2 * (MostItems + MostLogins) || content.Passwords.Where(password => password.Kind is not null).CountBy(password => (password.Owner, password.Kind)).Any(group => group.Value > 1))
                throw new InvalidDataException("Dvě hesla k jedné položce.");
            return content;
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or InvalidDataException)
        {
            // Bez příčiny: její text by mohl nést kus obsahu.
            throw new ExportException(ExportProblem.Unreadable);
        }
    }

    /// <summary>Položky seznamu; dvě se stejným číslem znamenají, že se souboru nedá věřit.</summary>
    private static List<JsonElement> Items(JsonElement root, string name, int most, HashSet<Guid> ids, int newest = 1, bool isRequired = true)
    {
        if ((isRequired ? Required(root, name) : Optional(root, name)) is not { } list) return [];
        if (list.GetArrayLength() > most) throw new InvalidDataException("Moc položek.");
        List<JsonElement> items = [.. list.EnumerateArray()];
        foreach (var item in items)
        {
            // Položka z novější verze může mít číslo v jakémkoli tvaru, ale pořád ho mít musí.
            if (!item.TryGetProperty("id", out var id)) throw new InvalidDataException("Chybí číslo položky.");
            if (id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var known) ? !ids.Add(known) : !IsNewer(item, newest)) throw new InvalidDataException("Špatné číslo položky.");
        }
        return items;
    }

    /// <summary>Verze nižší než 1 nikdy nebyla.</summary>
    private static bool IsNewer(JsonElement item, int newest = 1) => Required(item, "schema").GetInt32() is var schema and >= 1
        ? schema > newest : throw new InvalidDataException("Neplatná verze.");

    private Folder? ReadFolder(JsonElement item)
    {
        if (IsNewer(item)) return Skip<Folder>(ImportSkip.NewerVersion);
        var folder = FolderFile.Decode(item);
        folder = folder with { Name = TextRules.Plain(folder.Name) };
        var isValid = TextRules.IsName(folder.Name) && TextRules.IsPlain(folder.Name, TextRules.LongestName) && TextRules.IsPlain(folder.Icon, TextRules.LongestChoice) && TextRules.IsPlain(folder.Color, TextRules.LongestChoice);
        return isValid ? folder : Skip<Folder>(ImportSkip.Invalid);
    }

    private SharedLogin? ReadLogin(JsonElement item)
    {
        if (IsNewer(item)) return Skip<SharedLogin>(ImportSkip.NewerVersion);
        var login = SharedLoginFile.Decode(item).Trimmed();
        login = login with { Name = TextRules.Plain(login.Name) };
        return login.IsComplete ? login : Skip<SharedLogin>(ImportSkip.Invalid);
    }

    private SshTunnel? ReadTunnel(JsonElement item)
    {
        if (IsNewer(item)) return Skip<SshTunnel>(ImportSkip.NewerVersion);
        var tunnel = SshTunnelFile.Decode(item).Trimmed();
        tunnel = tunnel with { Name = TextRules.Plain(tunnel.Name), Username = AccountOf(tunnel.Username, tunnel.Login) };
        return tunnel.IsComplete && tunnel.Username.Length > 0 ? tunnel : Skip<SshTunnel>(ImportSkip.Invalid);
    }

    /// <summary>Prázdný účet doplní z přístupových údajů v souboru. Kdyby se od nich import musel odpojit, zbyde aspoň jméno.</summary>
    private string AccountOf(string username, Guid? login) => username.Length > 0 ? username : Logins.FirstOrDefault(known => known.Id == login)?.Username ?? "";

    private ConnectionProfile? ReadProfile(JsonElement item)
    {
        if (Optional(item, "folder") is { ValueKind: JsonValueKind.String } folder && folder.TryGetGuid(out var used)) UsedFolders.Add(used);
        if (IsNewer(item, ConnectionProfile.CurrentSchema)) return Skip<ConnectionProfile>(ImportSkip.NewerVersion);
        if (ProfileFile.Kind(String(item, "kind")) is null) return Skip<ConnectionProfile>(ImportSkip.UnknownKind);
        var profile = ProfileFile.Decode(item).Trimmed().Normalized();
        profile = profile with { Name = TextRules.Plain(profile.Name), Username = AccountOf(profile.Username, profile.Login) };
        // Neznámou volbu klávesnice aplikace bere jako výchozí, ale musí to být text v mezích jako u ikony složky.
        var isValid = (profile with { Login = null }).IsComplete && TextRules.IsPlain(Optional(item, "windowsKeyboard")?.GetString() ?? "", TextRules.LongestChoice)
            && TextRules.IsPlain(profile.Icon ?? "", TextRules.LongestChoice) && TextRules.IsPlain(profile.Color ?? "", TextRules.LongestChoice)
            && TextRules.IsPlain(profile.Name, TextRules.LongestTitle) && TextRules.IsHost(profile.Host) && TextRules.IsAccount(profile.Username)
            && (profile.Tunnel is not { } tunnel || TextRules.IsHost(tunnel.Host) && TextRules.IsAccount(tunnel.Username));
        return isValid ? profile : Skip<ConnectionProfile>(ImportSkip.Invalid);
    }

    private static ExportedPassword ReadPassword(JsonElement item) => new(
        Required(item, "profile").GetGuid(),
        String(item, "kind") switch { "ssh" => ExportedPasswordKind.Ssh, "screenSharing" => ExportedPasswordKind.ScreenSharing, "login" => ExportedPasswordKind.Login, _ => null },
        String(item, "username"), String(item, "password"), String(item, "server"));

    private ExportedKey? ReadKey(JsonElement item)
    {
        // Pole se musí dát přečíst, ale jestli se na heslo ptát, pozná aplikace z klíče samotného.
        Required(item, "asksForPassphrase").GetBoolean();
        var key = new ExportedKey(
            Required(item, "id").GetGuid(), TextRules.Plain(String(item, "name")), String(item, "algorithm"), Required(item, "publicKey").GetBytesFromBase64(),
            Required(item, "file").GetBytesFromBase64(), Optional(item, "passphrase")?.GetString());
        StatedKeys[key.Id] = key.PublicKey;
        return TextRules.IsPlain(key.Name, TextRules.LongestTitle) && !TextRules.IsTooLong(key.Passphrase ?? "") ? key : Skip<ExportedKey>(ImportSkip.Key);
    }

    private T? Skip<T>(ImportSkip reason) where T : class
    {
        _skipped[reason] = _skipped.GetValueOrDefault(reason) + 1;
        return null;
    }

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
        Library library, bool includesSecrets, string password)
    {
        // Úložiště patří vláknu rozhraní, šifrování ne.
        var (content, missing) = Write(library, includesSecrets);
        try { return (await Task.Run(() => ExportFile.Encrypt(content, password)), missing); }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    internal static (byte[] Content, List<string> Missing) Write(Library library, bool includesSecrets)
    {
        var (folders, profiles, logins, tunnels, secrets, keys) = (library.Folders, library.Profiles, library.Logins, library.Tunnels, library.Secrets, library.Keys);
        List<string> missing = [.. library.UnreadableFiles];
        JsonArray folderList = [], profileList = [], loginList = [], tunnelList = [], passwordList = [], keyList = [];
        void Add(JsonArray list, string title, Func<JsonNode?> read)
        {
            try { if (read() is { } item) list.Add(item); }
            catch (Exception error) when (error is SecretStoreException or NewerProfileException) { missing.Add($"{title}: {error.Message}"); }
        }

        foreach (var folder in folders.Folders) Add(folderList, folder.Name, () => JsonNode.Parse(folders.Export(folder)));
        if (folderList.Count > MostItems) throw new ExportException(ExportProblem.TooManyFolders);
        foreach (var profile in profiles.Profiles) Add(profileList, profile.DisplayName, () => JsonNode.Parse(profiles.Export(profile)));
        if (profileList.Count > MostItems) throw new ExportException(ExportProblem.TooManyProfiles);
        foreach (var login in logins.Logins) Add(loginList, login.Name, () => JsonNode.Parse(logins.Export(login)));
        if (loginList.Count > MostLogins) throw new ExportException(ExportProblem.TooManyLogins);
        foreach (var tunnel in tunnels.Tunnels) Add(tunnelList, tunnel.Name, () => JsonNode.Parse(tunnels.Export(tunnel)));
        if (tunnelList.Count > MostLogins) throw new ExportException(ExportProblem.TooManyTunnels);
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
            foreach (var login in logins.Logins)
            {
                Add(passwordList, $"Heslo k {login.Name}", () => logins.Password(login) is { Length: > 0 } saved
                    ? new JsonObject { ["profile"] = Text(login.Id), ["kind"] = "login", ["username"] = login.Username, ["password"] = saved, ["server"] = "" }
                    : null);
            }
            foreach (var info in keys.List()) Add(keyList, $"Klíč {info.Name}", () => keys.Load(info.Id) is { } key ? Write(key) : null);
            missing.AddRange(keys.UnreadableFiles);
            if (keyList.Count > MostKeys) throw new ExportException(ExportProblem.TooManyKeys);
        }
        var content = new JsonObject
        {
            ["schema"] = 1, ["folders"] = folderList, ["profiles"] = profileList, ["credentials"] = passwordList, ["logins"] = loginList, ["tunnels"] = tunnelList, ["keys"] = keyList,
        };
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
