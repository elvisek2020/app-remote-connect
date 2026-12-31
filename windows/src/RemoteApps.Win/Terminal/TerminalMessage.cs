using System.Text;
using System.Text.Json;
using RemoteApps.Kit;

namespace RemoteApps.Win.Terminal;

/// <summary>Zpráva od stránky terminálu. Stránka zpracovává nedůvěryhodný výstup serveru, takže projde jen to, co má
/// očekávaný tvar a velikost.</summary>
internal abstract record TerminalMessage
{
    public const double SmallestFont = 8, LargestFont = 28;
    /// <summary>Víc textu by nepřijala ani schránka aplikace.</summary>
    public const int LargestText = 4 * 1024 * 1024;
    private const int LargestInput = 2 * 1024 * 1024, LargestLink = 8192, LargestDimension = 5000, LongestTitle = 120;

    public sealed record Ready : TerminalMessage;
    public sealed record Size(TerminalSize Value) : TerminalMessage;
    public sealed record Consumed(int Bytes) : TerminalMessage;
    public sealed record Input(byte[] Data) : TerminalMessage;
    public sealed record Title(string Text) : TerminalMessage;
    public sealed record Bell : TerminalMessage;
    public sealed record Copy(string Text) : TerminalMessage;
    public sealed record Paste : TerminalMessage;
    public sealed record ConfirmPaste(string Text) : TerminalMessage;
    public sealed record Link(Uri Target) : TerminalMessage;
    public sealed record FontSize(double Value) : TerminalMessage;
    public sealed record Leave : TerminalMessage;
    public sealed record Close : TerminalMessage;

    /// <summary>Obsah může být heslo, do výpisů nepatří.</summary>
    public sealed override string ToString() => GetType().Name;

    public static TerminalMessage? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var value = document.RootElement.GetProperty("value");
            return document.RootElement.GetProperty("type").GetString() switch
            {
                "ready" => new Ready(),
                "size" when value.GetArrayLength() == 2 && value[0].GetInt32() is > 0 and <= LargestDimension and var columns
                    && value[1].GetInt32() is > 0 and <= LargestDimension and var rows => new Size(new(columns, rows)),
                "consumed" when value.GetInt32() is > 0 and var bytes => new Consumed(bytes),
                "input" when Bounded(value, LargestInput) is { } data => new Input(Convert.FromBase64String(data)),
                "title" => new Title(CleanTitle(value.GetString() ?? "")),
                "bell" => new Bell(),
                "copy" when Bounded(value, LargestText) is { } text => new Copy(text),
                "paste" => new Paste(),
                "confirm-paste" when Bounded(value, LargestText) is { } text => new ConfirmPaste(text),
                "link" when Bounded(value, LargestLink) is { } text && WebLink(text) is { } target => new Link(target),
                "font-size" when value.GetDouble() is >= SmallestFont and <= LargestFont and var size => new FontSize(size),
                "leave" => new Leave(),
                "close" => new Close(),
                _ => null,
            };
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static string? Bounded(JsonElement value, int longest) =>
        value.GetString() is { Length: > 0 } text && text.Length <= longest ? text : null;

    /// <summary>Odkaz pochází z výstupu serveru: otevírá se jen web, nikdy místní soubor nebo jiná aplikace.</summary>
    internal static Uri? WebLink(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var link) && (link.Scheme == Uri.UriSchemeHttp || link.Scheme == Uri.UriSchemeHttps) && link.Host.Length > 0 ? link : null;

    /// <summary>Název posílá program na serveru, proto jen jeden krátký řádek bez znaků, které obracejí směr textu.</summary>
    internal static string CleanTitle(string title) =>
        string.Concat(title.EnumerateRunes()
            .Where(rune => !Rune.IsControl(rune) && rune.Value is not (0x200E or 0x200F or 0x2028 or 0x2029 or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069)))
            .Take(LongestTitle)).Trim();
}
