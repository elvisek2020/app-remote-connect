namespace RemoteApps.Kit;

/// <summary>Adresa webového odkazu podle docs/FORMAT.md. Otevírá ji prohlížeč, takže smí být jen http a https.</summary>
public static class WebLink
{
    private const int Longest = 2048;

    /// <summary>Doplní https://, když ho uživatel nenapsal.</summary>
    public static string Complete(string text)
    {
        var link = text.Trimmed();
        // Dvojtečka a lomítka až za cestou patří odkazu uvnitř odkazu, ne schématu.
        var scheme = link.IndexOf("://", StringComparison.Ordinal);
        return link.Length == 0 || scheme >= 0 && link.IndexOfAny(['/', '?', '#']) > scheme ? link : "https://" + link;
    }

    /// <returns>Null, když adresa odkazem být nesmí.</returns>
    public static Uri? Parse(string? text)
    {
        if (text is null || !TextRules.IsPlain(text, Longest)) return null;
        var start = text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8 : text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (start == 0) return null;
        var end = text.AsSpan(start).IndexOfAny("/?#\\");
        var server = end < 0 ? text[start..] : text.Substring(start, end);
        // Jméno a heslo se před zavináčem odmítnou i prázdné.
        if (server.Length == 0 || server.Contains('@') || server.Any(char.IsWhiteSpace)) return null;
        return Uri.TryCreate(text, UriKind.Absolute, out var link) && (link.Scheme == Uri.UriSchemeHttp || link.Scheme == Uri.UriSchemeHttps) && link.UserInfo.Length == 0
            && link.Port is > 0 and <= ushort.MaxValue && link.DnsSafeHost.Length > 0 && TextRules.IsHost(link.DnsSafeHost) ? link : null;
    }
}
