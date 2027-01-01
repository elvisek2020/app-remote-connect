using System.Text;

namespace RemoteApps.Kit;

/// <summary>Pravidla pro jména a cesty na serveru. Jméno ze serveru může být cokoli, co si vymyslí.</summary>
public static class RemoteName
{
    /// <summary>Znaky, které ve jménu souboru nejdou ve Windows použít. Dvojtečka by navíc zapsala do skrytého proudu jiného souboru.</summary>
    private const string Forbidden = "<>:\"/\\|?*";
    private const char Replacement = '_';

    /// <summary>Jestli jméno označuje položku přímo ve své složce. Zpětné lomítko je oddělovač na serverech s Windows.</summary>
    public static bool IsInside(string name) => name.Length > 0 && name is not ("." or "..") && name.AsSpan().IndexOfAny('/', '\\', '\0') < 0;

    /// <summary>Jestli jde takhle něco pojmenovat z aplikace.</summary>
    public static bool IsValid(string name) => IsInside(name) && !name.EnumerateRunes().Any(TextRules.IsInvisible);

    /// <summary>Jméno k zobrazení: řídicí znaky a znaky měnící směr textu v něm jsou vidět jako �.</summary>
    public static string Shown(string name) => string.Concat(name.EnumerateRunes().Select(rune => TextRules.IsInvisible(rune) ? "\uFFFD" : rune.ToString()));

    /// <summary>Jméno, pod kterým se soubor uloží ve Windows. Vždycky jde použít a nikdy nevede jinam.</summary>
    public static string ForWindows(string name)
    {
        var safe = string.Concat(name.EnumerateRunes().Select(rune =>
            TextRules.IsInvisible(rune) || rune.Value < 0x80 && Forbidden.Contains((char)rune.Value) ? Replacement.ToString() : rune.ToString()));
        // Tečku a mezeru na konci Windows potichu zahodí, takže by vzniklo jiné jméno, než se kontrolovalo.
        if (safe.Length == 0 || safe[^1] is '.' or ' ') safe = (safe.Length == 0 ? "" : safe[..^1]) + Replacement;
        return IsReserved(safe) ? Replacement + safe : safe;
    }

    /// <summary>Jména zařízení platí s jakoukoli příponou a i s mezerami před ní.</summary>
    private static bool IsReserved(string name)
    {
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]);
    }

    /// <summary>Kam se má soubor ve vybrané složce uložit.</summary>
    /// <exception cref="RemoteFileException">Cesta by vedla mimo složku.</exception>
    public static string LocalPath(string folder, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var path = Path.GetFullPath(Path.Combine(root, ForWindows(name)));
        return Path.GetDirectoryName(path) is { } parent && Path.TrimEndingDirectorySeparator(parent) == root ? path : throw new RemoteFileException(RemoteFileProblem.BadName);
    }

    /// <summary>„zpráva.pdf“ na „zpráva (2).pdf“.</summary>
    public static string Numbered(string name, int number)
    {
        // Tečka na začátku je skrytý soubor, ne přípona.
        var dot = name.LastIndexOf('.');
        return dot > 0 ? $"{name[..dot]} ({number}){name[dot..]}" : $"{name} ({number})";
    }

    /// <summary>Jméno pro soubor, který ještě není celý.</summary>
    internal static string Temporary() => $".remoteapps-{Guid.NewGuid():N}.tmp";
}

/// <summary>Cesty na serveru: vždy s lomítky, od kořene.</summary>
public static class RemotePath
{
    public const string Root = "/";

    public static string Combine(string folder, string name) => folder.EndsWith('/') ? folder + name : $"{folder}/{name}";

    /// <summary>Nadřazená složka, nebo null u kořene.</summary>
    public static string? Parent(string path)
    {
        var trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0) return null;
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 ? null : slash == 0 ? Root : trimmed[..slash];
    }

    /// <summary>Cesta, kterou napsal uživatel: od kořene, od domovské složky (~), nebo od té, ve které je.</summary>
    internal static string Typed(string text, string current, string home)
    {
        var path = text.Trimmed();
        if (path.Length == 0) return current;
        if (path == "~") return home;
        if (path.StartsWith("~/", StringComparison.Ordinal)) return Combine(home, path[2..]);
        return path[0] == '/' ? path : Combine(current, path);
    }
}
