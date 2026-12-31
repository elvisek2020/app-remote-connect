using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>
/// Schválené servery v souboru, který má stejný formát jako v aplikaci pro Apple. Nejsou tajné, ale nesmí se tiše změnit:
/// když soubor existuje a nejde přečíst, chová se úložiště, jako by server znalo pod jiným klíčem.
/// </summary>
public sealed class KnownServersFile(string path) : IKnownServers
{
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        WriteIndented = true,
        NewLine = "\n",
        // Bez toho by se v Base64 a otiscích zapisovalo + jako \u002B; do HTML se soubor nedostane.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock _gate = new();

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "known-hosts.json");

    public KnownServer? Find(Endpoint server)
    {
        lock (_gate)
        {
            return Read() is { } servers
                ? servers.GetValueOrDefault(Name(server))
                : new("?", [], "soubor se známými servery je poškozený");
        }
    }

    /// <summary>Když zápis selže, aplikace se jen příště zeptá znovu.</summary>
    public void Remember(Endpoint server, KnownServer key)
    {
        lock (_gate)
        {
            if (Read() is not { } servers) return;
            servers[Name(server)] = key;
            try { Write(servers); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Poškozený soubor odloží stranou a začne s prázdným.</summary>
    /// <exception cref="IOException">Soubor nejde změnit; server zůstal zapamatovaný.</exception>
    /// <exception cref="UnauthorizedAccessException">Totéž kvůli oprávněním.</exception>
    public void Forget(Endpoint server)
    {
        lock (_gate)
        {
            if (Read() is not { } servers)
            {
                File.Move(path, Path.ChangeExtension(path, $"damaged-{Guid.NewGuid():D}.json"));
                servers = [];
            }
            servers.Remove(Name(server));
            Write(servers);
        }
    }

    internal static string Name(Endpoint server) => server.ToString().ToLowerInvariant();

    /// <summary>Čte pokaždé znovu, aby se dvě spuštěné aplikace nepřepisovaly. Null znamená poškozený soubor.</summary>
    private SortedDictionary<string, KnownServer>? Read()
    {
        try
        {
            var servers = JsonSerializer.Deserialize<Dictionary<string, KnownServer>>(File.ReadAllBytes(path), Format);
            return servers is null || servers.ContainsValue(null!) ? null : new(servers, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return new(StringComparer.Ordinal); }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private void Write(SortedDictionary<string, KnownServer> servers)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        AtomicFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(servers, Format));
    }
}

/// <summary>Jen v paměti; pro testy a nástroje.</summary>
public sealed class InMemoryKnownServers : IKnownServers
{
    private readonly ConcurrentDictionary<string, KnownServer> _servers = new();

    public KnownServer? Find(Endpoint server) => _servers.GetValueOrDefault(KnownServersFile.Name(server));
    public void Remember(Endpoint server, KnownServer key) => _servers[KnownServersFile.Name(server)] = key;
    public void Forget(Endpoint server) => _servers.TryRemove(KnownServersFile.Name(server), out _);
}
