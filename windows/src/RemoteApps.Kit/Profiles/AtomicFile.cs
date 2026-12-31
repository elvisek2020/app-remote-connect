namespace RemoteApps.Kit;

/// <summary>Zápis, po kterém je v souboru buď celý starý, nebo celý nový obsah.</summary>
internal static class AtomicFile
{
    public static void Write(string path, byte[] data)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(data);
                // Bez zápisu až na disk by po výpadku proudu mohl zůstat prázdný soubor.
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
