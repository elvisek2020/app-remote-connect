using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RemoteApps.Kit;

/// <summary>Adresa z rychlého připojení: `[účet@]server[:port]`, nebo `ssh://`, `rdp://` a `vnc://`.</summary>
/// <param name="Kind">Odhad; null, když ho z adresy nejde poznat.</param>
/// <param name="Port">Null je obvyklý port vybraného druhu.</param>
public sealed record QuickAddress(ProfileKind? Kind, string Username, string Host, ushort? Port)
{
    private const string NotAnAddress = "Tohle není adresa počítače.";

    /// <summary>Dočasné připojení. V seznamu není, dokud ho uživatel neuloží.</summary>
    public ConnectionProfile Profile(ProfileKind kind) => ConnectionProfile.Create(kind) with { Host = Host, Port = Port ?? kind.DefaultPort(), Username = Username };

    /// <summary>Jestli text z hledání vypadá spíš jako adresa než jako název.</summary>
    public static bool IsLikely(string text) =>
        Parse(text).Address is { } address && (address.Kind is not null || address.Username.Length > 0 || address.Port is not null || address.Host.AsSpan().ContainsAny('.', ':') || address.Host == "localhost");

    /// <returns>Adresa, nebo co je na ní špatně. Obojí null znamená, že ještě není dopsaná.</returns>
    public static (QuickAddress? Address, string? Problem) Parse(string text)
    {
        var rest = text.Trimmed();
        ProfileKind? kind = null;
        var colon = rest.IndexOf("://", StringComparison.Ordinal);
        var hasScheme = colon >= 0;
        if (hasScheme)
        {
            kind = rest[..colon].ToLowerInvariant() switch { "ssh" => ProfileKind.Ssh, "rdp" => ProfileKind.Windows, "vnc" => ProfileKind.MacScreenSharing, _ => null };
            if (kind is null) return (null, "Takovou adresu aplikace neotevře. Použij ssh://, rdp:// nebo vnc://.");
            rest = rest[(colon + 3)..];
            if (rest.EndsWith('/')) rest = rest[..^1];
        }

        // Účet může být e-mail, takže server začíná až za posledním zavináčem.
        var at = rest.LastIndexOf('@');
        var (username, server) = at < 0 ? ("", rest) : (rest[..at].Trimmed(), rest[(at + 1)..]);
        if (username.Contains(':')) return (null, "Heslo do adresy nepatří. Aplikace se na něj zeptá při připojování.");
        if (hasScheme) username = Uri.UnescapeDataString(username);
        if (!TextRules.IsAccount(username)) return (null, "Jméno účtu nejde použít.");
        if (server.Length == 0) return (null, null);

        string host, port;
        if (server[0] == '[')
        {
            var end = server.IndexOf(']');
            if (end < 0) return (null, null);
            (host, port) = (server[1..end], server[(end + 1)..]);
            if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6 || port.Length > 0 && port[0] != ':') return (null, NotAnAddress);
        }
        else
        {
            var separator = server.IndexOf(':');
            if (separator != server.LastIndexOf(':')) return (null, "Adresu IPv6 napiš do hranatých závorek, třeba [2001:db8::1]:22.");
            (host, port) = separator < 0 ? (server, "") : (server[..separator], server[separator..]);
            if (host.Length == 0 || host.AsSpan().ContainsAny("/\\?#[]%<>\"'")) return (null, NotAnAddress);
        }
        if (!TextRules.IsHost(host)) return (null, NotAnAddress);

        ushort? number = null;
        if (port.Length > 0)
        {
            if (port.Length == 1) return (null, null);
            if (!ushort.TryParse(port.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed == 0) return (null, "Port musí být číslo od 1 do 65535.");
            number = parsed;
        }
        kind ??= number switch
        {
            22 => ProfileKind.Ssh,
            3389 => ProfileKind.Windows,
            5900 => ProfileKind.MacScreenSharing,
            _ => username.Length > 0 ? ProfileKind.Ssh : null,
        };
        return (new(kind, username, host, number), null);
    }
}
