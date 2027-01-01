using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace RemoteApps.Win.Platform;

internal static class Browser
{
    /// <summary>Otevře odkaz ve výchozím prohlížeči. Bere jen http a https: jiná adresa by tudy mohla spustit program.</summary>
    /// <returns>False, když se to nepovedlo.</returns>
    public static bool Open(Uri link)
    {
        if (link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps) return false;
        try
        {
            Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception error) when (error is Win32Exception or FileNotFoundException) { return false; }
    }
}
