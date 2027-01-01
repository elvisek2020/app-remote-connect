using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Messages;
using Renci.SshNet.Sftp;

namespace RemoteApps.Ssh;

/// <summary>Jediná místa, kde nestačí veřejné rozhraní SSH.NET. Že v připnuté verzi existují, hlídá test.</summary>
internal static class SshInternals
{
    /// <summary>Pošle zprávu. Volá se z libovolného vlákna a blokuje, dokud ji nepřevezme síť.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SendMessage")]
    public static extern void SendMessage(Session session, Message message);

    /// <summary>Spojení hotového klienta. Při přihlášení ho předává metoda, ale server se může spokojit i bez ní.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
    [return: UnsafeAccessorType("Renci.SshNet.ISession, Renci.SshNet")]
    public static extern object? Session(BaseClient client);

    /// <summary>Zavřít samotný socket je jediný způsob, jak hned přerušit čekání na server, který přestal odpovídat.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_socket")]
    public static extern ref Socket? Socket(Session session);

    // Přenos souborů. Veřejné metody SftpClient cestu napřed přeloží na skutečnou, takže by smazání nebo přejmenování odkazu
    // postihlo soubor, na který vede, a výpis ukazuje z podvrženého názvu s lomítkem jen konec. Tyhle posílají, co dostanou.

    private const string FilesType = "Renci.SshNet.Sftp.ISftpSession, Renci.SshNet";

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_SftpSession")]
    [return: UnsafeAccessorType(FilesType)]
    public static extern object? Files(SftpClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestOpenDirAsync")]
    public static extern Task<byte[]> OpenDirectory([UnsafeAccessorType(FilesType)] object files, string path, CancellationToken cancellation);

    /// <summary>Další část výpisu; null je konec.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestReadDirAsync")]
    public static extern Task<KeyValuePair<string, SftpFileAttributes>[]?> ReadDirectory([UnsafeAccessorType(FilesType)] object files, byte[] handle, CancellationToken cancellation);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestCloseAsync")]
    public static extern Task Close([UnsafeAccessorType(FilesType)] object files, byte[] handle, CancellationToken cancellation);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestLStatAsync")]
    public static extern Task<SftpFileAttributes> Attributes([UnsafeAccessorType(FilesType)] object files, string path, CancellationToken cancellation);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestMkDirAsync")]
    public static extern Task CreateDirectory([UnsafeAccessorType(FilesType)] object files, string path, CancellationToken cancellation);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestRemoveAsync")]
    public static extern Task RemoveFile([UnsafeAccessorType(FilesType)] object files, string path, CancellationToken cancellation);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestRmDirAsync")]
    public static extern Task RemoveDirectory([UnsafeAccessorType(FilesType)] object files, string path, CancellationToken cancellation);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestRenameAsync")]
    public static extern Task Rename([UnsafeAccessorType(FilesType)] object files, string from, string to, CancellationToken cancellation);

    /// <summary>Přejmenování, které stávající soubor rovnou nahradí. Blokuje. <see cref="NotSupportedException"/>: server ho neumí.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RequestPosixRename")]
    public static extern void Replace([UnsafeAccessorType(FilesType)] object files, string from, string to);

    /// <summary>Skutečná cesta bez odkazů a teček.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetCanonicalPathAsync")]
    public static extern Task<string> Resolve([UnsafeAccessorType(FilesType)] object files, string path, CancellationToken cancellation);
}
