using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace RemoteApps.Win.Platform;

/// <summary>Zástupci `.lnk`. Volá se z vlákna rozhraní, součást Windows to tak chce.</summary>
internal static class Shortcut
{
    /// <summary>Založí zástupce, nebo přepíše toho, který tam je.</summary>
    /// <exception cref="IOException"/>
    /// <exception cref="UnauthorizedAccessException"/>
    public static void Write(string path, string program, string description) => Use(link =>
    {
        link.SetPath(program);
        link.SetWorkingDirectory(Path.GetDirectoryName(program)!);
        link.SetDescription(description);
        link.SetIconLocation(program, 0);
        ((IPersistFile)link).Save(path, true);
        return true;
    });

    /// <summary>Kam zástupce vede.</summary>
    /// <returns>Null, když to není cesta k souboru.</returns>
    /// <inheritdoc cref="Write"/>
    public static string? Target(string path) => Use(link =>
    {
        ((IPersistFile)link).Load(path, 0);
        var target = new StringBuilder(1024);
        link.GetPath(target, target.Capacity, 0, 0);
        return target.Length == 0 ? null : target.ToString();
    });

    private static T Use<T>(Func<IShellLink, T> work)
    {
        object? link = null;
        try
        {
            link = new ShellLink();
            return work((IShellLink)link);
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { throw new IOException(error.Message, error); }
        finally { if (link is not null) Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    /// <summary>`IShellLinkW`. Na pořadí metod záleží, i těch, které se tu nepoužívají.</summary>
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int length, nint data, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
