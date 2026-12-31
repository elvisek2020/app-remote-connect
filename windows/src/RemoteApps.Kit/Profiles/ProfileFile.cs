using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit;

/// <summary>Soubor zapsala novější verze aplikace.</summary>
public sealed class NewerProfileException(int schema) : Exception($"Připojení uložila novější verze aplikace (formát {schema}).");

/// <summary>Podoba profilu v JSON, shodná s výstupem `JSONEncoder` ve Swiftu.</summary>
internal static class ProfileFile
{
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        // Čeština a emoji mají být v souboru čitelné; do HTML se nedostane.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Name(Guid id) => $"{Text(id)}.json";

    /// <exception cref="NewerProfileException">Soubor patří novější verzi.</exception>
    /// <exception cref="InvalidDataException">Soubor není platný profil.</exception>
    public static ConnectionProfile Decode(ReadOnlyMemory<byte> data)
    {
        try
        {
            using var document = JsonDocument.Parse(data, Strict);
            var root = document.RootElement;
            RequireKnownSchema(root);
            return new()
            {
                Id = Id(Required(root, "id")),
                Kind = Required(root, "kind").GetString() switch
                {
                    "macScreenSharing" => ProfileKind.MacScreenSharing,
                    "windows" => ProfileKind.Windows,
                    "ssh" => ProfileKind.Ssh,
                    "demo" => ProfileKind.Demo,
                    _ => throw new InvalidDataException("Neznámý druh připojení."),
                },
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
                // Neznámá hodnota nestojí za to, aby se připojení neotevřelo.
                Keyboard = Optional(root, "windowsKeyboard") is { ValueKind: JsonValueKind.String } keyboard && keyboard.GetString() == "swapped" ? KeyMapping.Swapped : KeyMapping.Shortcuts,
                UsesFullResolution = Optional(root, "usesFullResolution")?.GetBoolean(),
                UsesDeviceKey = Optional(root, "usesDeviceKey")?.GetBoolean(),
                ImportedKey = Optional(root, "importedKey") is { } key ? Id(key) : null,
            };
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            throw new InvalidDataException("Soubor není platné připojení.", error);
        }
    }

    /// <param name="existing">Dosavadní obsah souboru; pole, která tahle verze nezná, se z něj převezmou.</param>
    /// <exception cref="NewerProfileException">Dosavadní soubor patří novější verzi.</exception>
    public static byte[] Encode(ConnectionProfile profile, ReadOnlyMemory<byte>? existing)
    {
        var old = existing is { } data ? Existing(data) : null;
        var fields = new Dictionary<string, JsonNode?>
        {
            ["schema"] = ConnectionProfile.CurrentSchema,
            ["id"] = Text(profile.Id),
            ["kind"] = profile.Kind switch
            {
                ProfileKind.MacScreenSharing => "macScreenSharing",
                ProfileKind.Windows => "windows",
                ProfileKind.Ssh => "ssh",
                ProfileKind.Demo => "demo",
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
            ["windowsKeyboard"] = profile.Keyboard == KeyMapping.Swapped ? "swapped" : null,
            ["usesFullResolution"] = profile.UsesFullResolution,
            ["usesDeviceKey"] = profile.UsesDeviceKey,
            ["importedKey"] = profile.ImportedKey is { } key ? Text(key) : null,
        };
        return JsonSerializer.SerializeToUtf8Bytes(Merge(old, fields), Readable);
    }

    private static JsonObject Merge(JsonObject? old, Dictionary<string, JsonNode?> known)
    {
        var merged = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (name, value) in old ?? []) merged[name] = value?.DeepClone();
        foreach (var (name, value) in known)
        {
            if (value is null) merged.Remove(name); else merged[name] = value;
        }
        return new(merged);
    }

    private static JsonObject? Existing(ReadOnlyMemory<byte> data)
    {
        try
        {
            using var document = JsonDocument.Parse(data, Strict);
            RequireKnownSchema(document.RootElement);
            return JsonObject.Create(document.RootElement.Clone());
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    private static void RequireKnownSchema(JsonElement root)
    {
        var schema = Required(root, "schema").GetInt32();
        if (schema > ConnectionProfile.CurrentSchema) throw new NewerProfileException(schema);
    }

    private static JsonElement Required(JsonElement parent, string name) =>
        Optional(parent, name) ?? throw new InvalidDataException($"Chybí pole {name}.");

    private static JsonElement? Optional(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static string String(JsonElement parent, string name) => Required(parent, name).GetString()!;

    private static Guid Id(JsonElement value) => value.GetGuid();

    /// <summary>Swift píše UUID velkými písmeny a podle nich hledá i jméno souboru.</summary>
    private static string Text(Guid id) => id.ToString("D").ToUpperInvariant();
}
