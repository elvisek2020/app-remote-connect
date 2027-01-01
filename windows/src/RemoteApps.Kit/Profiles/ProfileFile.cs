using System.Text.Json;
using System.Text.Json.Nodes;
using static RemoteApps.Kit.JsonFile;

namespace RemoteApps.Kit;

/// <summary>Podoba profilu v JSON, shodná s výstupem `JSONEncoder` ve Swiftu.</summary>
internal static class ProfileFile
{
    /// <exception cref="NewerProfileException">Soubor patří novější verzi.</exception>
    /// <exception cref="InvalidDataException">Soubor není platný profil.</exception>
    public static ConnectionProfile Decode(ReadOnlyMemory<byte> data) => Read("Připojení", () =>
    {
        using var document = JsonDocument.Parse(data, Strict);
        return Decode(document.RootElement);
    });

    internal static ConnectionProfile Decode(JsonElement root)
    {
        RequireKnownSchema(root, "Připojení", ConnectionProfile.CurrentSchema);
        return new()
        {
            Id = Required(root, "id").GetGuid(),
            Kind = Kind(String(root, "kind")) ?? throw new InvalidDataException("Neznámý druh připojení."),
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
            // Neznámá hodnota nestojí za to, aby se připojení neotevřelo.
            Keyboard = Optional(root, "windowsKeyboard") is { ValueKind: JsonValueKind.String } keyboard && keyboard.GetString() == "swapped" ? KeyMapping.Swapped : KeyMapping.Shortcuts,
            UsesFullResolution = Optional(root, "usesFullResolution")?.GetBoolean(),
            UsesDeviceKey = Optional(root, "usesDeviceKey")?.GetBoolean(),
            ImportedKey = Optional(root, "importedKey")?.GetGuid(),
        };
    }

    /// <summary>Null znamená druh, který tahle verze nezná.</summary>
    public static ProfileKind? Kind(string name) => name switch
    {
        "macScreenSharing" => ProfileKind.MacScreenSharing,
        "windows" => ProfileKind.Windows,
        "ssh" => ProfileKind.Ssh,
        _ => null,
    };

    /// <inheritdoc cref="JsonFile.Encode"/>
    public static byte[] Encode(ConnectionProfile profile, ReadOnlyMemory<byte>? existing) => JsonFile.Encode(old => new()
    {
        ["schema"] = profile.Schema,
        ["id"] = Text(profile.Id),
        ["kind"] = profile.Kind switch
        {
            ProfileKind.MacScreenSharing => "macScreenSharing",
            ProfileKind.Windows => "windows",
            ProfileKind.Ssh => "ssh",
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
        ["folder"] = profile.Folder is { } folder ? Text(folder) : null,
        ["windowsKeyboard"] = profile.Keyboard == KeyMapping.Swapped ? "swapped" : null,
        ["usesFullResolution"] = profile.UsesFullResolution,
        ["usesDeviceKey"] = profile.UsesDeviceKey,
        ["importedKey"] = profile.ImportedKey is { } key ? Text(key) : null,
    }, existing, "Připojení", ConnectionProfile.CurrentSchema);
}
