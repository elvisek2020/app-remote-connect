using System.Text.Json;
using System.Text.Json.Nodes;
using static RemoteApps.Kit.JsonFile;

namespace RemoteApps.Kit;

/// <summary>Podoba profilu v JSON, shodná s výstupem `JSONEncoder` ve Swiftu.</summary>
internal static class ProfileFile
{
    /// <exception cref="NewerProfileException">Soubor patří novější verzi: má vyšší formát, nebo neznámý druh a zbytek v pořádku.</exception>
    /// <exception cref="InvalidDataException">Soubor není platný profil.</exception>
    public static ConnectionProfile Decode(ReadOnlyMemory<byte> data) => Read("Připojení", () =>
    {
        using var document = JsonDocument.Parse(data, Strict);
        var profile = Decode(document.RootElement);
        return profile.Kind != ProfileKind.Web || profile.IsComplete ? profile : throw new InvalidDataException("Odkaz nemá platnou adresu.");
    });

    /// <summary>Platnost adresy odkazu nechává na volajícím.</summary>
    internal static ConnectionProfile Decode(JsonElement root)
    {
        RequireKnownSchema(root, "Připojení", ConnectionProfile.CurrentSchema);
        var kindName = String(root, "kind");
        var known = Kind(kindName);
        var kind = known ?? ProfileKind.MacScreenSharing;
        var profile = new ConnectionProfile
        {
            Id = Required(root, "id").GetGuid(),
            Kind = kind,
            Name = String(root, "name"),
            Host = String(root, "host"),
            Port = Required(root, "port").GetUInt16(),
            Username = String(root, "username"),
            PictureMode = Required(root, "pictureMode").GetString() switch
            {
                "standard" => PictureMode.Standard,
                "highPerformance" => PictureMode.HighPerformance,
                _ => throw new InvalidDataException("Neznámý režim obrazu."),
            },
            Tunnel = Optional(root, "tunnel") is { } tunnel
                ? new(String(tunnel, "host"), Required(tunnel, "port").GetUInt16(), String(tunnel, "username"))
                : null,
            SharesClipboard = Required(root, "sharesClipboard").GetBoolean(),
            SshTunnel = Optional(root, "sshTunnel")?.GetGuid(),
            Login = Optional(root, "login")?.GetGuid(),
            Folder = Optional(root, "folder")?.GetGuid(),
            Order = Order(root),
            IsFavorite = Optional(root, "favorite") is { ValueKind: JsonValueKind.True },
            Icon = Name(root, "icon"),
            Color = Name(root, "color"),
            SkipsServerCheck = kind is ProfileKind.Ssh or ProfileKind.Windows && Optional(root, "skipsServerCheck") is { ValueKind: JsonValueKind.True },
            // Neznámá hodnota nestojí za to, aby se připojení neotevřelo.
            Keyboard = Optional(root, "windowsKeyboard") is { ValueKind: JsonValueKind.String } keyboard && keyboard.GetString() == "swapped" ? KeyMapping.Swapped : KeyMapping.Shortcuts,
            UsesFullResolution = Optional(root, "usesFullResolution")?.GetBoolean(),
            UsesDeviceKey = Optional(root, "usesDeviceKey")?.GetBoolean(),
            ImportedKey = Optional(root, "importedKey")?.GetGuid(),
            Tmux = kind == ProfileKind.Ssh && Optional(root, "tmux") is { ValueKind: JsonValueKind.String } tmux && TmuxSession.IsValid(tmux.GetString()) ? tmux.GetString() : null,
            Url = kind == ProfileKind.Web ? String(root, "url") : null,
        };
        if (known is not null) return profile.Normalized();
        // Až nakonec: poškozená položka se za novější vydávat nesmí.
        throw kindName.Length is > 0 and <= 64 && kindName.All(char.IsAsciiLetterOrDigit) ? new NewerProfileException(profile.Id) : new InvalidDataException("Neznámý druh připojení.");
    }

    /// <summary>Jméno ikony nebo barvy; co není text, jako by chybělo.</summary>
    private static string? Name(JsonElement root, string name) => Optional(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    /// <summary>Null znamená druh, který tahle verze nezná.</summary>
    public static ProfileKind? Kind(string name) => name switch
    {
        "macScreenSharing" => ProfileKind.MacScreenSharing,
        "windows" => ProfileKind.Windows,
        "ssh" => ProfileKind.Ssh,
        "web" => ProfileKind.Web,
        _ => null,
    };

    /// <inheritdoc cref="JsonFile.Encode"/>
    public static byte[] Encode(ConnectionProfile profile, ReadOnlyMemory<byte>? existing) => JsonFile.Encode(old => With(profile, new()
    {
        ["schema"] = profile.Schema,
        ["id"] = Text(profile.Id),
        ["kind"] = profile.Kind switch
        {
            ProfileKind.MacScreenSharing => "macScreenSharing",
            ProfileKind.Windows => "windows",
            ProfileKind.Ssh => "ssh",
            ProfileKind.Web => "web",
            _ => throw new ArgumentOutOfRangeException(nameof(profile)),
        },
        ["name"] = profile.Name,
        ["host"] = profile.Host,
        ["port"] = profile.Port,
        ["username"] = profile.Username,
        ["pictureMode"] = profile.PictureMode == PictureMode.HighPerformance ? "highPerformance" : "standard",
        ["tunnel"] = profile.Tunnel is { } tunnel
            ? Merge(old?["tunnel"] as JsonObject, new()
            {
                ["host"] = tunnel.Host, ["port"] = tunnel.Port, ["username"] = tunnel.Username,
            })
            : null,
        ["sharesClipboard"] = profile.SharesClipboard,
        ["sshTunnel"] = profile.SshTunnel is { } sshTunnel ? Text(sshTunnel) : null,
        ["login"] = profile.Login is { } login ? Text(login) : null,
        ["order"] = profile.Order,
        ["favorite"] = profile.IsFavorite ? true : null,
        ["icon"] = profile.Icon,
        ["color"] = profile.Color,
        ["folder"] = profile.Folder is { } folder ? Text(folder) : null,
        ["windowsKeyboard"] = profile.Keyboard == KeyMapping.Swapped ? "swapped" : null,
        ["usesFullResolution"] = profile.UsesFullResolution,
        ["usesDeviceKey"] = profile.UsesDeviceKey,
        ["importedKey"] = profile.ImportedKey is { } key ? Text(key) : null,
    }), existing, "Připojení", ConnectionProfile.CurrentSchema);

    /// <summary>Pole jednoho druhu. U ostatních s nimi zachází jako s neznámými: nechá je být.</summary>
    private static Dictionary<string, JsonNode?> With(ConnectionProfile profile, Dictionary<string, JsonNode?> fields)
    {
        if (profile.Kind == ProfileKind.Ssh) fields["tmux"] = TmuxSession.IsValid(profile.Tmux) ? profile.Tmux : null;
        if (profile.Kind == ProfileKind.Web) fields["url"] = profile.Url;
        if (profile.Kind is ProfileKind.Ssh or ProfileKind.Windows) fields["skipsServerCheck"] = profile.SkipsServerCheck ? true : null;
        return fields;
    }
}
