using System.Globalization;
using System.Text;

namespace RemoteApps.Kit;

/// <summary>Meze údajů podle docs/FORMAT.md, společné pro úpravy, soubory a import. Počítají se znaky, jak je vidí uživatel,
/// stejně jako v aplikaci pro Apple.</summary>
internal static class TextRules
{
    /// <summary>Delší údaje jsou poškozené nebo zákeřné; adresa má v DNS nejvýš 253 znaků.</summary>
    public const int LongestHost = 255, LongestAccount = 256, LongestTitle = 500, LongestName = 60, LongestChoice = 64;
    /// <summary>Hesla i hesla ke klíči, v bajtech UTF-8.</summary>
    public const int LongestPassword = 4096;

    /// <summary>Název se jen ukazuje, takže stačí, aby nerozhodil řádky ani otázky v dialogu.</summary>
    public static string Plain(string text) => string.Concat(text.EnumerateRunes().Select(rune => IsInvisible(rune) ? " " : rune.ToString())).Trimmed();

    /// <summary>Název složky, přístupových údajů nebo tunelu.</summary>
    public static bool IsName(string name) => name.Length > 0 && name.Trimmed() == name && new StringInfo(name).LengthInTextElements <= LongestName;

    public static bool IsHost(string host) =>
        IsPlain(host, LongestHost) && !host.EnumerateRunes().Any(rune => Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format);

    public static bool IsAccount(string name) => IsPlain(name, LongestAccount);

    public static bool IsTooLong(string password) => Encoding.UTF8.GetByteCount(password) > LongestPassword;

    /// <summary>Jeden viditelný znak může mít libovolně mnoho bajtů, proto se hlídá obojí.</summary>
    public static bool IsPlain(string text, int longest) =>
        Encoding.UTF8.GetByteCount(text) <= longest * 32 && new StringInfo(text).LengthInTextElements <= longest && !text.EnumerateRunes().Any(IsInvisible);

    /// <summary>Písmeno s háčkem může být jeden znak, nebo dva. Pro aplikaci pro Apple je to tentýž účet, takže i tady.</summary>
    public static bool IsSameAccount(string left, string right) => left == right || Canonical(left) == Canonical(right);

    /// <summary>Text s půlkou znaku mimo základní rovinu převést nejde a zůstane, jak je.</summary>
    public static string Canonical(string text) { try { return text.Normalize(); } catch (ArgumentException) { return text; } }

    /// <summary>Text pro hledání: bez diakritiky a velkých písmen.</summary>
    public static string Searchable(string text)
    {
        string split;
        try { split = text.Normalize(NormalizationForm.FormD); } catch (ArgumentException) { split = text; }
        return string.Concat(split.Where(unit => CharUnicodeInfo.GetUnicodeCategory(unit) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant();
    }

    /// <summary>Řídicí znaky, konce řádků a přepínání směru písma, které by ukázalo jinou adresu nebo účet.</summary>
    public static bool IsInvisible(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        || rune.Value is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069 or 0x200E or 0x200F;
}
