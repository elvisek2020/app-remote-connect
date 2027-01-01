using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Knihovna se hledá u aplikace a tam, kam ji rozbalí aplikace v jednom souboru. Bez toho by se zkusila i pracovní složka
// a PATH, kam by ji mohl podstrčit někdo jiný.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace RemoteApps.Rdp;

/// <summary>Proč relace skončila. Stejné hodnoty jsou v rdp/core/include/remote_rdp.h.</summary>
internal enum RdpEnd
{
    ClosedLocally, ClosedByServer, ConnectionLost, WrongCredentials, AccountRefused, NlaUnavailable, CertificateRefused,
    TimedOut, Unreachable, Failed,
}

/// <summary>Popis položek je v rdp/core/include/remote_rdp.h. Typ bool je v C jeden bajt.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RdpOptions
{
    public byte* Host;
    public ushort Port;
    public byte* Username, Domain, Password;
    public ushort Width, Height;
    public uint ScalePercent, KeyboardLayout;
    public byte Clipboard;
    public uint Graphics;
    public byte* SharedFolder;
}

/// <summary>Měření od začátku relace.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RdpStatistics
{
    public ulong ReceivedBytes, Frames;
    public uint Encoding, Folder;
}

/// <summary>Popis volání je v rdp/core/include/remote_rdp.h. Typ bool je v C jeden bajt.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RdpCallbacks
{
    public nint Context;
    public delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte> Certificate;
    public delegate* unmanaged[Cdecl]<nint, byte, void> Connected;
    public delegate* unmanaged[Cdecl]<nint, ushort, ushort, void> DesktopSize;
    public delegate* unmanaged[Cdecl]<nint, uint*, ushort, ushort, ushort, ushort, ushort, ushort, void> Update;
    public delegate* unmanaged[Cdecl]<nint, byte> Present;
    public delegate* unmanaged[Cdecl]<nint, byte*, nuint, ushort, ushort, ushort, ushort, void> PointerImage;
    public delegate* unmanaged[Cdecl]<nint, byte, void> PointerVisible;
    public delegate* unmanaged[Cdecl]<nint, ushort, ushort, void> PointerPosition;
    public delegate* unmanaged[Cdecl]<nint, byte, void> ClipboardOffer;
    public delegate* unmanaged[Cdecl]<nint, byte*, nuint, void> ClipboardText;
    public delegate* unmanaged[Cdecl]<nint, int, byte*, nuint, void> Closed;
}

/// <summary>Relace v knihovně. Dokud běží nějaké volání s ní, <c>rdp_close</c> počká; po něm už se nepoužije.</summary>
internal sealed class RdpHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle()
    {
        Native.Close(handle);
        return true;
    }
}

/// <summary>Knihovna rdp/core. Volání relace jen vloží příkaz do fronty, takže neblokují.</summary>
internal static unsafe partial class Native
{
    private const string Library = "remote_rdp";

    [LibraryImport(Library, EntryPoint = "rdp_start"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial RdpHandle Start(RdpOptions* options, RdpCallbacks callbacks);

    [LibraryImport(Library, EntryPoint = "rdp_close"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Close(nint session);

    [LibraryImport(Library, EntryPoint = "rdp_key"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Key(RdpHandle session, byte scancode, [MarshalAs(UnmanagedType.U1)] bool extended, [MarshalAs(UnmanagedType.U1)] bool down);

    [LibraryImport(Library, EntryPoint = "rdp_pause"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Pause(RdpHandle session);

    [LibraryImport(Library, EntryPoint = "rdp_unicode"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Unicode(RdpHandle session, ushort unit, [MarshalAs(UnmanagedType.U1)] bool down);

    [LibraryImport(Library, EntryPoint = "rdp_sync_locks"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void SynchronizeLocks(
        RdpHandle session, [MarshalAs(UnmanagedType.U1)] bool scroll, [MarshalAs(UnmanagedType.U1)] bool num, [MarshalAs(UnmanagedType.U1)] bool caps);

    [LibraryImport(Library, EntryPoint = "rdp_mouse"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Mouse(RdpHandle session, ushort flags, short wheel, ushort x, ushort y);

    [LibraryImport(Library, EntryPoint = "rdp_resize"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Resize(RdpHandle session, ushort width, ushort height, uint scalePercent);

    [LibraryImport(Library, EntryPoint = "rdp_offer_clipboard"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void OfferClipboard(RdpHandle session, ReadOnlySpan<byte> utf8, nuint length);

    [LibraryImport(Library, EntryPoint = "rdp_request_clipboard"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void RequestClipboard(RdpHandle session);

    [LibraryImport(Library, EntryPoint = "rdp_statistics"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Statistics(RdpHandle session, out RdpStatistics statistics);

    /// <summary>Poprvé to může trvat i sekundy.</summary>
    [LibraryImport(Library, EntryPoint = "rdp_h264_available"), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool IsH264Available();
}
