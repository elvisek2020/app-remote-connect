using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit;

/// <summary>Soubor zapsala novější verze aplikace.</summary>
public sealed class NewerProfileException : Exception
{
    /// <param name="what">Co je v souboru, ve čtvrtém pádě s velkým písmenem.</param>
    public NewerProfileException(int schema, string what = "Připojení") : base($"{what} uložila novější verze aplikace (formát {schema}).") { }

    /// <summary>Připojení v pořádku, jen má druh, který tahle verze nezná.</summary>
    internal NewerProfileException(Guid id) : base("Připojení uložila novější verze aplikace, tahle jeho druh nezná.") => Id = id;

    /// <summary>Číslo položky, pokud ho šlo přečíst.</summary>
    internal Guid? Id { get; }
}

/// <summary>Co mají společné soubory všech položek a obsah exportu.</summary>
internal static class JsonFile
{
    public static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        // Čeština a emoji mají být v souboru čitelné; do HTML se nedostane.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Name(Guid id) => $"{Text(id)}.json";

    /// <summary>Swift píše UUID velkými písmeny a podle nich hledá i jméno souboru.</summary>
    public static string Text(Guid id) => id.ToString("D").ToUpperInvariant();

    /// <summary>Chyby čtení sjednotí na <see cref="InvalidDataException"/>.</summary>
    public static T Read<T>(string what, Func<T> read)
    {
        try { return read(); }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            throw new InvalidDataException($"{what} nejde přečíst.", error);
        }
    }

    /// <param name="known">Pole, která aplikace zná; null pole odstraní.</param>
    /// <param name="existing">Dosavadní obsah souboru; pole, která tahle verze nezná, se z něj převezmou.</param>
    /// <param name="newest">Nejnovější verze formátu, které aplikace rozumí.</param>
    /// <exception cref="NewerProfileException">Dosavadní soubor patří novější verzi.</exception>
    public static byte[] Encode(Func<JsonObject?, Dictionary<string, JsonNode?>> known, ReadOnlyMemory<byte>? existing, string what, int newest = 1)
    {
        var old = existing is { } data ? Existing(data, what, newest) : null;
        return JsonSerializer.SerializeToUtf8Bytes(Merge(old, known(old)), Readable);
    }

    public static JsonObject Merge(JsonObject? old, Dictionary<string, JsonNode?> known)
    {
        var merged = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (name, value) in old ?? []) merged[name] = value?.DeepClone();
        foreach (var (name, value) in known)
        {
            if (value is null) merged.Remove(name); else merged[name] = value;
        }
        return new(merged);
    }

    private static JsonObject? Existing(ReadOnlyMemory<byte> data, string what, int newest)
    {
        try
        {
            using var document = JsonDocument.Parse(data, Strict);
            RequireKnownSchema(document.RootElement, what, newest);
            return JsonObject.Create(document.RootElement.Clone());
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Verzi 2 mají zatím jen připojení.</summary>
    public static void RequireKnownSchema(JsonElement root, string what, int newest = 1)
    {
        var schema = Required(root, "schema").GetInt32();
        if (schema > newest) throw new NewerProfileException(schema, what);
    }

    public static JsonElement Required(JsonElement parent, string name) =>
        Optional(parent, name) ?? throw new InvalidDataException($"Chybí pole {name}.");

    public static JsonElement? Optional(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    /// <summary>Ruční pořadí. Nesmyslná hodnota znamená, že položka žádné nemá; kvůli ní nemá cenu soubor odmítnout.</summary>
    public static long? Order(JsonElement parent) =>
        Optional(parent, "order") is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out var order)
        && order == decimal.Truncate(order) && order is >= 0 and <= Ordering.Largest ? (long)order : null;

    public static string String(JsonElement parent, string name) => Required(parent, name).GetString()!;
}
