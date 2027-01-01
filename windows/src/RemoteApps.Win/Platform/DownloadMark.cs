using System.IO;

namespace RemoteApps.Win.Platform;

/// <summary>Značka, podle které Windows poznají soubor z internetu a před spuštěním se zeptají.</summary>
internal static class DownloadMark
{
    /// <summary>`URLZONE_INTERNET`. Odkud soubor je, se nezapisuje: adresu serveru by viděl každý, komu ho uživatel pošle.</summary>
    private const string Content = "[ZoneTransfer]\r\nZoneId=3\r\n";

    public static void Write(string path)
    {
        try { File.WriteAllText($"{path}:Zone.Identifier", Content); }
        // Třeba flash disk s FAT skryté proudy neumí. Kvůli tomu se soubor nezahodí.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }
}
