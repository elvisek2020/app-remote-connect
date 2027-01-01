using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

/// <summary>Server se soubory v paměti. Přežije i přerušené spojení.</summary>
internal sealed class FakeServer
{
    public sealed record Node(RemoteKind Kind, byte[] Content, string? Target = null, int Permissions = 0b110_100_100);

    public const string Home = "/home/jana";
    public readonly ConcurrentDictionary<string, Node> Nodes = new(StringComparer.Ordinal);
    /// <summary>Jména, která si server ve výpisu složky vymyslí navíc.</summary>
    public readonly ConcurrentDictionary<string, RemoteEntry[]> Invented = new();
    /// <summary>Co server dostal, v pořadí: „sloveso cesta“.</summary>
    public readonly ConcurrentQueue<string> Log = [];
    /// <summary>Zavolá se před každou prací; tady jde počkat nebo vyhodit chybu.</summary>
    public Func<string, CancellationToken, Task> Before = (_, _) => Task.CompletedTask;
    public bool ReplacesAtOnce = true;
    /// <summary>Obyčejné přejmenování přepíše, co najde.</summary>
    public bool RenameOverwrites;
    /// <summary>Jména, pod kterými server ukáže jinou položku, třeba protože nerozlišuje velikost písmen. Ve výpisu nejsou.</summary>
    public readonly Dictionary<string, string> Aliases = [];

    public FakeServer() { foreach (var path in new[] { "/", "/home", Home }) Folder(path); }

    public FakeServer Folder(string path) { Nodes[path] = new(RemoteKind.Folder, [], Permissions: 0b111_101_101); return this; }
    public FakeServer File(string path, string content = "obsah", int permissions = 0b110_100_100) { Nodes[path] = new(RemoteKind.File, Encoding.UTF8.GetBytes(content), Permissions: permissions); return this; }
    public FakeServer Link(string path, string target) { Nodes[path] = new(RemoteKind.Link, [], target); return this; }
    public string? Text(string path) => Nodes.TryGetValue(path, out var node) ? Encoding.UTF8.GetString(node.Content) : null;
    public IEnumerable<string> Under(string folder) => Nodes.Keys.Where(path => path != folder && RemotePath.Parent(path) == folder).Order(StringComparer.Ordinal);

    /// <summary>Cesta bez teček a odkazů.</summary>
    public string Resolve(string path, bool followsLast = true)
    {
        var real = "/";
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < parts.Length; index++)
        {
            if (parts[index] == ".") continue;
            real = parts[index] == ".." ? RemotePath.Parent(real) ?? "/" : RemotePath.Combine(real, parts[index]);
            if (Aliases.TryGetValue(real, out var same)) real = same;
            if ((index < parts.Length - 1 || followsLast) && Nodes.TryGetValue(real, out var node) && node.Target is { } target) real = Resolve(target);
        }
        return real;
    }
}

internal sealed class FakeFiles(FakeServer server) : IRemoteFileSystem
{
    private readonly TaskCompletionSource<SessionEnd> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _isLost;

    public string Home => FakeServer.Home;
    public string? UnlockedPassphrase => null;
    public string? Notice { get; init; }
    public Task<SessionEnd> Completion => _completion.Task;
    public volatile bool IsDisposed;

    /// <summary>Spojení spadne: nic už nejde a běžící práce skončí chybou.</summary>
    public void Lose()
    {
        _isLost = true;
        _completion.TrySetResult(new(EndKind.ConnectionLost, "výpadek"));
    }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        _completion.TrySetResult(new(EndKind.UserInitiated));
        return ValueTask.CompletedTask;
    }

    private async Task DoAsync(string what, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_isLost) throw new RemoteFileException(RemoteFileProblem.Lost);
        server.Log.Enqueue(what);
        await server.Before(what, cancellation);
        if (_isLost) throw new RemoteFileException(RemoteFileProblem.Lost);
        await Task.Yield();
    }

    private static RemoteFileException Missing => new(RemoteFileProblem.NotFound);
    private string Existing(string path) => server.Resolve(path, followsLast: false) is var real && server.Nodes.ContainsKey(real) ? real : throw Missing;
    private static RemoteEntry Entry(string path, FakeServer.Node node) =>
        new(path[(path.LastIndexOf('/') + 1)..], node.Kind, node.Content.Length, DateTimeOffset.UnixEpoch.AddDays(1), node.Permissions);

    public async IAsyncEnumerable<RemoteEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken cancellation)
    {
        await DoAsync($"list {path}", cancellation);
        var real = server.Resolve(path);
        if (!server.Nodes.TryGetValue(real, out var folder)) throw Missing;
        if (folder.Kind != RemoteKind.Folder) throw new RemoteFileException(RemoteFileProblem.Failed);
        yield return new(".", RemoteKind.Folder, 0, null, 0);
        yield return new("..", RemoteKind.Folder, 0, null, 0);
        foreach (var child in server.Under(real).ToList()) yield return Entry(child, server.Nodes[child]);
        foreach (var entry in server.Invented.GetValueOrDefault(real) ?? []) yield return entry;
    }

    public async Task<RemoteEntry?> FindAsync(string path, bool followsLinks, CancellationToken cancellation)
    {
        await DoAsync($"find {path}", cancellation);
        return server.Nodes.TryGetValue(server.Resolve(path, followsLinks), out var node) ? Entry(path, node) : null;
    }

    public async Task<string> ResolveAsync(string path, CancellationToken cancellation)
    {
        await DoAsync($"resolve {path}", cancellation);
        return server.Resolve(path);
    }

    public async Task CreateFolderAsync(string path, CancellationToken cancellation)
    {
        await DoAsync($"mkdir {path}", cancellation);
        server.Folder(path);
    }

    public async Task RemoveFileAsync(string path, CancellationToken cancellation)
    {
        await DoAsync($"rm {path}", cancellation);
        var real = Existing(path);
        if (server.Nodes[real].Kind == RemoteKind.Folder) throw new RemoteFileException(RemoteFileProblem.Failed);
        server.Nodes.TryRemove(real, out _);
    }

    public async Task RemoveFolderAsync(string path, CancellationToken cancellation)
    {
        await DoAsync($"rmdir {path}", cancellation);
        var real = Existing(path);
        if (server.Nodes[real].Kind != RemoteKind.Folder || server.Under(real).Any()) throw new RemoteFileException(RemoteFileProblem.Failed);
        server.Nodes.TryRemove(real, out _);
    }

    public async Task RenameAsync(string from, string to, bool replaces, CancellationToken cancellation)
    {
        await DoAsync($"{(replaces ? "replace" : "mv")} {from} {to}", cancellation);
        if (replaces && !server.ReplacesAtOnce) throw new RemoteFileException(RemoteFileProblem.Unsupported);
        var (source, target) = (Existing(from), server.Resolve(to, followsLast: false));
        if (!replaces && !server.RenameOverwrites && server.Nodes.ContainsKey(target)) throw new RemoteFileException(RemoteFileProblem.Failed);
        server.Nodes.TryRemove(source, out var node);
        server.Nodes[target] = node!;
    }

    public async Task SetPermissionsAsync(string path, int permissions, CancellationToken cancellation)
    {
        await DoAsync($"chmod {path}", cancellation);
        var real = Existing(path);
        server.Nodes[real] = server.Nodes[real] with { Permissions = permissions };
    }

    public async Task ReadAsync(string path, Stream output, Action<long> progress, CancellationToken cancellation)
    {
        var content = server.Nodes.TryGetValue(server.Resolve(path), out var node) ? node.Content : throw Missing;
        // Kus dorazí, než se stane, co chce test.
        var half = content.Length / 2;
        await output.WriteAsync(content.AsMemory(0, half), cancellation);
        progress(half);
        await DoAsync($"read {path}", cancellation);
        await output.WriteAsync(content.AsMemory(half), cancellation);
        progress(content.Length);
    }

    public Task WriteNewAsync(string path, Stream input, Action<long> progress, CancellationToken cancellation) =>
        server.Nodes.TryAdd(server.Resolve(path), new(RemoteKind.File, [])) ? WriteAsync("write", path, input, progress, cancellation) : throw new RemoteFileException(RemoteFileProblem.Failed);

    public Task OverwriteAsync(string path, Stream input, Action<long> progress, CancellationToken cancellation) => WriteAsync("overwrite", Existing(path), input, progress, cancellation);

    private async Task WriteAsync(string what, string path, Stream input, Action<long> progress, CancellationToken cancellation)
    {
        var real = server.Resolve(path);
        await DoAsync($"{what} {path}", cancellation);
        using var content = new MemoryStream();
        await input.CopyToAsync(content, cancellation);
        server.Nodes[real] = server.Nodes[real] with { Content = content.ToArray() };
        progress(content.Length);
    }
}
