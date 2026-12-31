using System.IO;

namespace RemoteApps.Win;

/// <summary>Neočekávané chyby v souboru vedle profilů. Text výjimky se nezapisuje, protože by mohl nést cokoli
/// z relace; druh chyby a místo v kódu stačí.</summary>
internal static class ErrorLog
{
    private const long MaximumSize = 512 * 1024;
    private static readonly Lock Gate = new();

    public static string Path { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "chyby.log");

    public static void Write(Exception error)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                if (new FileInfo(Path) is { Exists: true, Length: > MaximumSize }) File.Delete(Path);
                File.AppendAllText(Path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\n{Describe(error)}\n");
            }
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { /* Záznam nesmí přidat další chybu. */ }
    }

    private static string Describe(Exception error) =>
        $"{error.GetType().FullName} (0x{error.HResult:X8})\n{error.StackTrace}\n{(error.InnerException is { } inner ? "Příčina: " + Describe(inner) : "")}";
}
