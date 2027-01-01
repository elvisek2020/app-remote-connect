using System.Text.Json;
using static RemoteApps.Kit.JsonFile;

namespace RemoteApps.Kit;

/// <param name="Name">Jméno v souboru.</param>
/// <param name="Title">Jak se jmenuje česky.</param>
public sealed record FolderIcon(string Name, string Title);

/// <param name="Light">Barva ve světlém režimu, RGB.</param>
/// <param name="Dark">Barva v tmavém režimu, RGB.</param>
public sealed record FolderColor(string Name, string Title, int Light, int Dark);

/// <summary>Pojmenovaná skupina připojení ve stejném formátu jako v aplikaci pro Apple.</summary>
public sealed record Folder
{
    /// <summary>Nejdelší název, počítáno ve znacích, jak je vidí uživatel.</summary>
    public const int LongestName = TextRules.LongestName;

    /// <summary>První je náhrada za ikonu, kterou tahle verze nezná.</summary>
    public static readonly IReadOnlyList<FolderIcon> Icons =
    [
        new("folder", "Složka"), new("home", "Domov"), new("work", "Práce"), new("server", "Server"), new("desktop", "Stolní počítač"), new("laptop", "Notebook"),
        new("phone", "Telefon"), new("tv", "Televize"), new("cloud", "Cloud"), new("globe", "Zeměkoule"), new("network", "Síť"), new("terminal", "Terminál"),
        new("code", "Kód"), new("storage", "Úložiště"), new("camera", "Kamera"), new("lightbulb", "Žárovka"), new("wrench", "Nářadí"), new("gear", "Ozubené kolo"),
        new("lock", "Zámek"), new("key", "Klíč"), new("star", "Hvězda"), new("heart", "Srdce"), new("people", "Lidé"), new("game", "Hry"),
    ];

    /// <summary>První je náhrada za barvu, kterou tahle verze nezná.</summary>
    public static readonly IReadOnlyList<FolderColor> Colors =
    [
        new("blue", "Modrá", 0x0A66D8, 0x4C9BFF), new("teal", "Tyrkysová", 0x0B7A8A, 0x3CC0D2), new("green", "Zelená", 0x23803A, 0x4CC76A),
        new("yellow", "Žlutá", 0x946200, 0xF2C230), new("orange", "Oranžová", 0xB8500A, 0xFF9A45), new("red", "Červená", 0xC22F2F, 0xFF6B63),
        new("pink", "Růžová", 0xBF2F72, 0xFF77AE), new("purple", "Fialová", 0x7A3FC4, 0xB98AFF), new("brown", "Hnědá", 0x80573A, 0xC89B78),
        new("gray", "Šedá", 0x5F6773, 0xA3ABB8),
    ];

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    /// <summary>Jméno, jak je v souboru; může být i z novější verze.</summary>
    public string Icon { get; init; } = Icons[0].Name;
    /// <inheritdoc cref="Icon"/>
    public string Color { get; init; } = Colors[0].Name;

    /// <summary>Nadřazená složka, jak je v souboru. Kde se složka ukáže, říká <see cref="LibraryTree"/>.</summary>
    public Guid? Parent { get; init; }
    /// <summary>Ruční pořadí mezi sourozenci. Bez něj je složka za nimi podle názvu.</summary>
    public long? Order { get; init; }

    public FolderIcon KnownIcon => Icons.FirstOrDefault(icon => icon.Name == Icon) ?? Icons[0];
    public FolderColor KnownColor => Colors.FirstOrDefault(color => color.Name == Color) ?? Colors[0];

    public Folder Trimmed() => this with { Name = Name.Trimmed() };
    public static bool IsNameValid(string name) => TextRules.IsName(name);
}

/// <summary>Podoba složky v JSON.</summary>
internal static class FolderFile
{
    /// <inheritdoc cref="ProfileFile.Decode(ReadOnlyMemory{byte})"/>
    public static Folder Decode(ReadOnlyMemory<byte> data) => Read("Složku", () =>
    {
        using var document = JsonDocument.Parse(data, Strict);
        var folder = Decode(document.RootElement);
        return Folder.IsNameValid(folder.Name) ? folder : throw new InvalidDataException("Složka nemá platný název.");
    });

    /// <summary>Platnost názvu nechává na volajícím.</summary>
    internal static Folder Decode(JsonElement root)
    {
        RequireKnownSchema(root, "Složku");
        return new()
        {
            Id = Required(root, "id").GetGuid(), Name = String(root, "name"), Icon = String(root, "icon"), Color = String(root, "color"),
            Parent = Optional(root, "parent")?.GetGuid(), Order = Order(root),
        };
    }

    /// <inheritdoc cref="JsonFile.Encode"/>
    public static byte[] Encode(Folder folder, ReadOnlyMemory<byte>? existing) => JsonFile.Encode(_ => new()
    {
        ["schema"] = 1,
        ["id"] = Text(folder.Id),
        ["name"] = folder.Name,
        ["icon"] = folder.Icon,
        ["color"] = folder.Color,
        ["parent"] = folder.Parent is { } parent ? Text(parent) : null,
        ["order"] = folder.Order,
    }, existing, "Složku");
}
