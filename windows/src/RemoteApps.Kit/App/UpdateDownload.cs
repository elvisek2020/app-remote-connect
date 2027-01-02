using System.Net;
using System.Security.Cryptography;

namespace RemoteApps.Kit;

/// <summary>
/// Stáhne novou verzi vedle programu a ověří, že je od autora aplikace. Nic nespouští ani nevyměňuje, to dělá <see cref="ProgramSwap"/>.
/// Z internetu se nevěří ničemu kromě podpisu: verze, velikost i otisk se berou z něj.
/// </summary>
/// <param name="release">Vydání s podpisem (<see cref="Release.IsSigned"/>).</param>
/// <param name="current">Verze téhle aplikace. Kromě ní a názvu se z požadavků nesmí poznat nic.</param>
/// <param name="swap">Výměna, pro kterou se stahuje. Soubor bude v její složce.</param>
public sealed class UpdateDownload(Release release, ReleaseVersion current, ProgramSwap swap)
{
    private const int MostRedirects = 5;

    /// <summary>Jen pro testy.</summary>
    internal HttpMessageHandler? Handler { get; init; }
    /// <summary>Jen pro testy, v aplikaci platí vždycky klíč, který je v ní.</summary>
    internal byte[]? PublicKey { get; init; }
    /// <summary>Jak dlouho smí spojení mlčet. Celkový čas omezený není, pomalá linka je v pořádku.</summary>
    internal TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(30);

    /// <param name="progress">Celá procenta, každé nejvýš jednou.</param>
    /// <returns>Ověřený soubor pro <see cref="ProgramSwap.ReplaceAsync"/>.</returns>
    /// <exception cref="UpdateException">Nic po sobě nenechá.</exception>
    /// <exception cref="OperationCanceledException">Uživatel stahování zrušil. Také nic nezůstane.</exception>
    public async Task<PreparedProgram> RunAsync(IProgress<int>? progress = null, CancellationToken cancellation = default)
    {
        using var client = Client();
        var signature = await FetchSignatureAsync(client, cancellation).ConfigureAwait(false);
        swap.RequireSpace(signature.Size);

        var path = swap.NewTemporaryPath();
        try
        {
            await FetchProgramAsync(client, signature, path, progress, cancellation).ConfigureAwait(false);
            return new(path, signature.Size, signature.Sha256);
        }
        catch
        {
            ProgramSwap.TryDelete(path);
            throw;
        }
    }

    /// <summary>Ověří jen podpis vydání. Pro program, který si uživatel musí stáhnout v prohlížeči sám.</summary>
    /// <exception cref="UpdateException">Podpis chybí, neplatí, nebo je pro jinou verzi.</exception>
    public async Task CheckSignatureAsync(CancellationToken cancellation = default)
    {
        using var client = Client();
        await FetchSignatureAsync(client, cancellation).ConfigureAwait(false);
    }

    private HttpClient Client()
    {
        var client = new HttpClient(Handler ?? new SocketsHttpHandler { UseCookies = false, ActivityHeadersPropagator = null, AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.Add("User-Agent", $"RemoteApps/{current}");
        return client;
    }

    private async Task<ReleaseSignature> FetchSignatureAsync(HttpClient client, CancellationToken cancellation)
    {
        var file = new MemoryStream();
        await FetchAsync(client, release.Signature, ReleaseSignature.LargestFile, data =>
        {
            file.Write(data.Span);
            return ValueTask.CompletedTask;
        }, cancellation).ConfigureAwait(false);
        var signature = PublicKey is null ? ReleaseSignature.Verify(file.ToArray()) : ReleaseSignature.Verify(file.ToArray(), PublicKey);
        if (signature.Version.CompareTo(release.Version) != 0)
            throw new UpdateException($"Vydání ohlásilo verzi {release.Version}, ale podepsaná je {signature.Version}. Zkus to později.");
        // Starší verze má podpis platný, ale může mít chyby, které už jsou opravené.
        if (signature.Version.CompareTo(current) <= 0) throw new UpdateException($"Verze {signature.Version} není novější než {current}, kterou máš.");
        return signature;
    }

    private async Task FetchProgramAsync(HttpClient client, ReleaseSignature signature, string path, IProgress<int>? progress, CancellationToken cancellation)
    {
        try
        {
            await using var file = ProgramSwap.Create(path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var (written, percent) = (0L, -1);
            await FetchAsync(client, release.Program, signature.Size, async data =>
            {
                hash.AppendData(data.Span);
                await file.WriteAsync(data, cancellation).ConfigureAwait(false);
                written += data.Length;
                if ((int)(written * 100.0 / signature.Size) is var now && now != percent) progress?.Report(percent = now);
            }, cancellation).ConfigureAwait(false);
            if (written != signature.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != signature.Sha256) throw Different();
            file.Flush(flushToDisk: true);
        }
        // Chyby spojení už jsou přeložené, tohle je disk.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw swap.Unwritable(error); }
    }

    /// <param name="most">Víc bajtů se nepřijme a <paramref name="write"/> je nedostane.</param>
    private async Task FetchAsync(HttpClient client, Uri address, long most, Func<ReadOnlyMemory<byte>, ValueTask> write, CancellationToken cancellation)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Hlídá jen čekání na server, ne zápis na disk.
        async Task<T> Patiently<T>(Func<CancellationToken, Task<T>> ask)
        {
            waiting.CancelAfter(Silence);
            try { return await ask(waiting.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is HttpRequestException or IOException || error is OperationCanceledException && !cancellation.IsCancellationRequested)
            {
                throw new UpdateException("Stahování se přerušilo. Zkontroluj připojení k internetu a zkus to znovu.");
            }
            finally { waiting.CancelAfter(Timeout.InfiniteTimeSpan); }
        }

        using var answer = await Patiently(token => OpenAsync(client, address, token)).ConfigureAwait(false);
        if (answer.Content.Headers.ContentLength > most) throw Different();
        await using var content = await Patiently(answer.Content.ReadAsStreamAsync).ConfigureAwait(false);
        var buffer = new byte[128 * 1024];
        while (true)
        {
            // O bajt víc, aby se poznalo, že soubor pokračuje.
            var room = (int)Math.Min(buffer.Length, most + 1);
            var count = await Patiently(token => content.ReadAsync(buffer, 0, room, token)).ConfigureAwait(false);
            if (count == 0) return;
            if (count > most) throw Different();
            most -= count;
            await write(buffer.AsMemory(0, count)).ConfigureAwait(false);
        }
    }

    /// <summary>Přesměrování hlídá sama: GitHub posílá na svoje úložiště, jinam aplikace nejde.</summary>
    private static async Task<HttpResponseMessage> OpenAsync(HttpClient client, Uri address, CancellationToken cancellation)
    {
        for (var redirects = 0; ; redirects++)
        {
            if (!IsAllowed(address)) throw new UpdateException("GitHub poslal stahování na neznámou adresu, proto se zastavilo.");
            var answer = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if (answer.StatusCode == HttpStatusCode.OK) return answer;
            using (answer)
            {
                if (answer.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) || !Uri.TryCreate(address, answer.Headers.Location, out var next))
                    throw new UpdateException($"GitHub odpověděl chybou {(int)answer.StatusCode}. Zkus to později.");
                if (redirects == MostRedirects) throw new UpdateException("GitHub stahování pořád přesměrovává jinam. Zkus to později.");
                address = next;
            }
        }
    }

    private static bool IsAllowed(Uri address) => address is { Scheme: "https", IsDefaultPort: true, UserInfo: "" }
        && (address.IdnHost == "github.com" || address.IdnHost.EndsWith(".githubusercontent.com", StringComparison.Ordinal));

    private static UpdateException Different() => new("Stažený soubor nesouhlasí s podpisem autora, proto se smazal. Zkus to znovu.");
}
