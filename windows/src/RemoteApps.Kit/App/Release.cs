using System.Globalization;
using System.Net;
using System.Text.Json;

namespace RemoteApps.Kit;

/// <summary>Verze aplikace RRRRMMDD.HHMM (čas sestavení); porovnává se po číselných složkách.</summary>
public sealed class ReleaseVersion : IComparable<ReleaseVersion>
{
    private readonly int[] _parts;
    private readonly string _text;

    private ReleaseVersion(int[] parts, string text) => (_parts, _text) = (parts, text);

    /// <summary>Přijme `20261231.2350` i značku `v20261231.2350`.</summary>
    /// <returns>Null, když má text jiný tvar.</returns>
    public static ReleaseVersion? Parse(string? text)
    {
        var digits = text?.StartsWith('v') == true ? text[1..] : text;
        // Značka vydání je i v adrese, ze které se stahuje. TryParse by na konci pustil i znak NUL.
        if (digits is null || digits.Length > 32 || digits.Any(character => !char.IsAsciiDigit(character) && character != '.')) return null;
        List<int> parts = [];
        foreach (var part in digits.Split('.'))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return null;
            parts.Add(number);
        }
        return new([.. parts], digits);
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        for (var index = 0; index < Math.Max(_parts.Length, other._parts.Length); index++)
        {
            var order = _parts.ElementAtOrDefault(index).CompareTo(other._parts.ElementAtOrDefault(index));
            if (order != 0) return order;
        }
        return 0;
    }

    public override string ToString() => _text;
}

/// <summary>Proč nejde zjistit, stáhnout nebo nasadit nová verze. Text je pro uživatele.</summary>
/// <param name="isAnswer">GitHub odpověděl, jen nemá co nabídnout. Kontrola tedy proběhla a ptát se znovu hned nemá smysl.</param>
public sealed class UpdateException(string message, bool isAnswer = false) : Exception(message)
{
    /// <inheritdoc cref="UpdateException" path="/param[@name='isAnswer']"/>
    public bool IsAnswer { get; } = isAnswer;
}

/// <summary>Poslední vydání na GitHubu. Aplikace z odpovědi bere jen čísla verzí, adresy si složí sama.</summary>
/// <param name="Version">Verze programu pro Windows. Od verze vydání se může lišit: přikládá se i dřív sestavený.</param>
/// <param name="Tag">Značka vydání, třeba `v20261231.2350`. Jen číslice a tečky, takže patří do adresy tak, jak je.</param>
/// <param name="IsSigned">Je u něj podpis, takže ho aplikace umí stáhnout a nasadit sama (<see cref="UpdateDownload"/>). Vydání bez něj
/// se nesmí nabízet vůbec: autor je podepisuje všechna. Jestli podpis platí, se pozná až při stahování.</param>
public sealed record Release(ReleaseVersion Version, string Tag, bool IsSigned = false)
{
    /// <summary>Stejný název v každém vydání, dává ho apple/publish.sh.</summary>
    public const string ProgramName = "RemoteApps-Windows.exe";
    public const string SignatureName = ProgramName + ".sig";
    private const string Repository = "elvisek2020/app-remote-connect";
    private const int LargestAnswer = 1024 * 1024;

    public static Uri Latest { get; } = new($"https://api.github.com/repos/{Repository}/releases/latest");

    /// <summary>Stránka vydání, kterou otevře prohlížeč.</summary>
    public Uri Page => new($"https://github.com/{Repository}/releases/tag/{Tag}");
    internal Uri Program => File(ProgramName);
    internal Uri Signature => File(SignatureName);
    private Uri File(string name) => new($"https://github.com/{Repository}/releases/download/{Tag}/{name}");

    /// <summary>Automaticky nejvýš jednou denně.</summary>
    /// <param name="last">Poslední kontrola, na kterou GitHub odpověděl. Datum v budoucnosti zbylo po změně hodin.</param>
    public static bool IsCheckDue(DateTimeOffset? last, DateTimeOffset now) => last is not { } time || time > now || now - time >= TimeSpan.FromDays(1);

    /// <param name="version">Verze téhle aplikace. Kromě ní a názvu se z požadavku nesmí poznat nic.</param>
    /// <param name="handler">Jen pro testy.</param>
    /// <exception cref="UpdateException"/>
    public static async Task<Release> FetchLatestAsync(ReleaseVersion version, HttpMessageHandler? handler = null, CancellationToken cancellation = default)
    {
        using var client = new HttpClient(handler ?? new SocketsHttpHandler { UseCookies = false, ActivityHeadersPropagator = null, MaxAutomaticRedirections = 3 })
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = LargestAnswer,
        };
        client.DefaultRequestHeaders.Add("User-Agent", $"RemoteApps/{version}");
        client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        try
        {
            using var answer = await client.GetAsync(Latest, cancellation).ConfigureAwait(false);
            if (answer.StatusCode == HttpStatusCode.NotFound) throw new UpdateException("Na GitHubu zatím není žádné vydání.", isAnswer: true);
            if (answer.StatusCode != HttpStatusCode.OK) throw new UpdateException($"GitHub odpověděl chybou {(int)answer.StatusCode}. Zkus to později.");
            return Parse(await answer.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false));
        }
        catch (Exception error) when (error is HttpRequestException or IOException || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            throw new UpdateException("GitHub neodpovídá. Zkontroluj připojení k internetu a zkus to znovu.");
        }
    }

    /// <exception cref="UpdateException"/>
    public static Release Parse(ReadOnlyMemory<byte> answer)
    {
        try
        {
            using var document = JsonDocument.Parse(answer);
            var tag = document.RootElement.GetProperty("tag_name").GetString();
            if (tag is null || ReleaseVersion.Parse(tag) is not { } released) throw Unreadable();
            var assets = document.RootElement.GetProperty("assets").EnumerateArray().ToList();
            foreach (var asset in assets)
            {
                if (asset.GetProperty("name").GetString() != ProgramName) continue;
                // Popisek souboru má tvar „RemoteApps-Windows.exe 20261231.2350“.
                var label = asset.TryGetProperty("label", out var value) ? value.GetString() : null;
                return new(ReleaseVersion.Parse(label?.Split(' ')[^1]) ?? released, tag, assets.Any(other => other.GetProperty("name").GetString() == SignatureName));
            }
            throw new UpdateException($"Ve vydání {released} chybí aplikace pro Windows.", isAnswer: true);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) { throw Unreadable(); }
    }

    private static UpdateException Unreadable() => new("Odpověď z GitHubu nejde přečíst. Zkus to později.");
}
