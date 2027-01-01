using System.IO;
using System.Security;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>Otevírání souborů `.remoteapps` dvojklikem. Zapisuje se jen do registru uživatele a jen na jeho přání.</summary>
internal static class FileAssociation
{
    private const string Classes = @"Software\Classes", Kind = "RemoteApps.Connections", OpenWith = "OpenWithProgids";
    private const string ExtensionKey = $@"{Classes}\{ExportFile.Extension}", KindKey = $@"{Classes}\{Kind}", CommandKey = $@"{KindKey}\shell\open\command";

    public enum State
    {
        Off,
        On,
        /// <summary>Soubory otevírá jiná kopie programu, třeba starší verze nebo ta, která už tu není.</summary>
        OtherCopy,
    }

    private static string Command => $"\"{Environment.ProcessPath}\" \"%1\"";

    /// <exception cref="IOException"/>
    /// <exception cref="UnauthorizedAccessException"/>
    public static State Current => Guarded(() =>
    {
        using var extension = Registry.CurrentUser.OpenSubKey(ExtensionKey);
        if (extension?.GetValue(null) as string != Kind) return State.Off;
        using var command = Registry.CurrentUser.OpenSubKey(CommandKey);
        return command?.GetValue(null) as string is not { } text ? State.Off : string.Equals(text, Command, StringComparison.OrdinalIgnoreCase) ? State.On : State.OtherCopy;
    });

    /// <inheritdoc cref="Current"/>
    public static void Register() => Guarded(() =>
    {
        Write(KindKey, null, "Připojení RemoteApps");
        Write($@"{KindKey}\DefaultIcon", null, $"\"{Environment.ProcessPath}\",0");
        Write(CommandKey, null, Command);
        Write($@"{ExtensionKey}\{OpenWith}", Kind, "");
        // Až nakonec, aby přípona nikdy neukazovala na nedopsaný zápis.
        Write(ExtensionKey, null, Kind);
        Announce();
        return true;
    });

    /// <summary>Smaže jen to, co zapsal <see cref="Register"/>; příponu, kterou si mezitím vzal jiný program, nechá.</summary>
    /// <inheritdoc cref="Current"/>
    public static void Remove() => Guarded(() =>
    {
        using (var extension = Registry.CurrentUser.OpenSubKey(ExtensionKey, writable: true))
        {
            if (extension?.GetValue(null) as string == Kind) extension.DeleteValue("", throwOnMissingValue: false);
            using var programs = extension?.OpenSubKey(OpenWith, writable: true);
            programs?.DeleteValue(Kind, throwOnMissingValue: false);
        }
        Registry.CurrentUser.DeleteSubKeyTree(KindKey, throwOnMissingSubKey: false);
        Announce();
        return true;
    });

    private static void Write(string path, string? name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path);
        key.SetValue(name, value);
    }

    private static void Announce() => Native.SHChangeNotify(Native.AssociationsChanged, 0, 0, 0);

    private static T Guarded<T>(Func<T> work)
    {
        try { return work(); }
        catch (SecurityException error) { throw new UnauthorizedAccessException(error.Message, error); }
    }
}
