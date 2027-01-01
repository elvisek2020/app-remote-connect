using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

// Rozhraní mezi spojením SFTP a zbytkem aplikace.

/// <param name="Name">Jméno přesně tak, jak ho poslal server. Je nedůvěryhodné; viz <see cref="RemoteName"/>.</param>
/// <param name="Kind">Co je to samo, bez následování odkazu.</param>
/// <param name="Permissions">Devět bitů práv.</param>
public sealed record RemoteEntry(string Name, RemoteKind Kind, long Size, DateTimeOffset? Modified, int Permissions);

public enum RemoteKind
{
    File, Folder, Link,
    /// <summary>Roura, zařízení a podobně; číst z něj by mohlo viset navždy.</summary>
    Other,
}

public enum RemoteFileProblem
{
    NotFound, Denied, Exists, NotEmpty, BadName, NotAFile, TooDeep, Unsupported, TimedOut, Lost, Failed,
    /// <summary>Nový soubor by na rozdíl od původního mohly číst i ostatní účty.</summary>
    Exposed,
}

/// <summary>Kam se při výměně odložil původní soubor.</summary>
/// <param name="Target">Kde původně byl.</param>
public sealed record RemoteBackup(string Path, string Target);

/// <summary>Práce se soubory na serveru se nepovedla. Text je pro uživatele.</summary>
/// <param name="detail">Co k tomu řekl server, už bez řídicích znaků.</param>
public sealed class RemoteFileException(RemoteFileProblem problem, string? detail = null, Exception? inner = null)
    : Exception(string.IsNullOrEmpty(detail) ? problem.Text() : $"{problem.Text()} {detail}", inner)
{
    public RemoteFileProblem Problem { get; } = problem;
    /// <summary>Výměna se přerušila uprostřed a původní soubor mohl zůstat odložený.</summary>
    internal RemoteBackup? Backup { get; init; }
}

/// <summary>
/// Soubory na serveru, jak je umí SFTP. Cesty mají lomítka a posílají se beze změny. Chyby serveru hlásí jako
/// <see cref="RemoteFileException"/>, chyby místního souboru nechává být. Volá se z libovolného vlákna, i víckrát najednou.
/// </summary>
public interface IRemoteFileSystem : IAsyncDisposable
{
    /// <summary>Složka, ve které účet po přihlášení je.</summary>
    string Home { get; }
    /// <inheritdoc cref="ITerminalSession.UnlockedPassphrase"/>
    string? UnlockedPassphrase { get; }
    /// <inheritdoc cref="ITerminalSession.Notice"/>
    string? Notice { get; }
    /// <summary>Skončí, až spojení zanikne.</summary>
    Task<SessionEnd> Completion { get; }

    /// <summary>Výpis složky tak, jak chodí ze sítě, i s „.“ a „..“.</summary>
    IAsyncEnumerable<RemoteEntry> ListAsync(string path, CancellationToken cancellation);

    /// <summary>Null, když na cestě nic není.</summary>
    Task<RemoteEntry?> FindAsync(string path, bool followsLinks, CancellationToken cancellation);

    /// <summary>Skutečná cesta bez odkazů a teček.</summary>
    Task<string> ResolveAsync(string path, CancellationToken cancellation);

    Task CreateFolderAsync(string path, CancellationToken cancellation);
    /// <summary>Smaže soubor nebo samotný odkaz.</summary>
    Task RemoveFileAsync(string path, CancellationToken cancellation);
    /// <summary>Smaže prázdnou složku.</summary>
    Task RemoveFolderAsync(string path, CancellationToken cancellation);

    /// <param name="replaces">Nahradí stávající cíl najednou. Server, který to neumí, odpoví <see cref="RemoteFileProblem.Unsupported"/>.</param>
    Task RenameAsync(string from, string to, bool replaces, CancellationToken cancellation);
    Task SetPermissionsAsync(string path, int permissions, CancellationToken cancellation);

    /// <param name="progress">Kolik bajtů už je hotových. Volá se z libovolného vlákna.</param>
    Task ReadAsync(string path, Stream output, Action<long> progress, CancellationToken cancellation);
    /// <summary>Zapíše nový soubor. Stávající nechá být a skončí chybou.</summary>
    /// <param name="progress">Kolik bajtů už server potvrdil. Volá se z libovolného vlákna.</param>
    Task WriteNewAsync(string path, Stream input, Action<long> progress, CancellationToken cancellation);
    /// <summary>Přepíše obsah souboru, který už tam je. Práva mu nechá.</summary>
    /// <inheritdoc cref="WriteNewAsync"/>
    Task OverwriteAsync(string path, Stream input, Action<long> progress, CancellationToken cancellation);
}

/// <summary>Otevře soubory na serveru. Chybu hlásí jako <see cref="ConnectionFailedException"/>.</summary>
public delegate Task<IRemoteFileSystem> FileConnector(ConnectRequest request, IProgress<ConnectionPhase> progress, CancellationToken cancellation);
