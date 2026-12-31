using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace RemoteApps.Win.Platform;

/// <summary>Volání Windows. Struktury odpovídají 64bitovým Windows (x64 i ARM64).</summary>
internal static unsafe partial class Native
{
    // Správce přihlašovacích údajů

    public const uint CredentialTypeGeneric = 1, CredentialPersistLocalMachine = 2;
    /// <summary>`CRED_MAX_CREDENTIAL_BLOB_SIZE`</summary>
    public const int CredentialMaximumSize = 5 * 512;
    public const int ErrorNotFound = 1168;

    /// <summary>`CREDENTIALW`, 80 bajtů</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Credential
    {
        public uint Flags;
        public uint Type;
        public char* TargetName;
        public char* Comment;
        public FILETIME LastWritten;
        public uint BlobSize;
        public byte* Blob;
        public uint Persist;
        public uint AttributeCount;
        public void* Attributes;
        public char* TargetAlias;
        public char* UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredWrite(Credential* credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredRead(string targetName, uint type, uint flags, Credential** credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredDelete(string targetName, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    public static partial void CredFree(void* buffer);

    // Klávesnice

    public const int LowLevelKeyboardHook = 13;
    public const uint KeyFlagExtended = 0x01, KeyFlagInjected = 0x10, KeyFlagUp = 0x80;
    /// <summary>`MAPVK_VK_TO_VSC_EX`: rozšířené klávesy mají ve vyšším bajtu 0xE0 nebo 0xE1.</summary>
    public const uint MapVirtualKeyToScanCodeEx = 4;

    /// <summary>`KBDLLHOOKSTRUCT`, 24 bajtů</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct KeyboardHookEvent
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    public static partial nint SetWindowsHookEx(int hook, delegate* unmanaged[Stdcall]<int, nuint, nint, nint> callback, nint module, uint threadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWindowsHookEx(nint hook);

    [LibraryImport("user32.dll")]
    public static partial nint CallNextHookEx(nint hook, int code, nuint message, nint data);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint GetModuleHandle(string? name);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    public static partial short GetAsyncKeyState(int virtualKey);

    [LibraryImport("user32.dll")]
    public static partial short GetKeyState(int virtualKey);

    [LibraryImport("user32.dll")]
    public static partial nint GetKeyboardLayout(uint threadId);

    /// <param name="name">Aspoň 9 znaků (`KL_NAMELENGTH`).</param>
    [LibraryImport("user32.dll", EntryPoint = "GetKeyboardLayoutNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetKeyboardLayoutName(char* name);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    public static partial uint MapVirtualKeyEx(uint code, uint mapType, nint layout);

    [LibraryImport("user32.dll")]
    public static partial int ToUnicodeEx(uint virtualKey, uint scanCode, byte* keyState, char* buffer, int bufferLength, uint flags, nint layout);

    // Monitory

    /// <summary>`MONITOR_DEFAULTTONEAREST`</summary>
    public const uint MonitorNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct Rectangle
    {
        public int Left, Top, Right, Bottom;
    }

    /// <summary>`MONITORINFO`, 40 bajtů. Velikost musí být vyplněná předem.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MonitorInfo
    {
        public uint Size;
        public Rectangle Monitor;
        /// <summary>Bez hlavního panelu.</summary>
        public Rectangle Work;
        public uint Flags;
    }

    [LibraryImport("user32.dll")]
    public static partial nint MonitorFromWindow(nint window, uint fallback);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    // Schránka

    public const uint ClipboardUnicodeText = 13;
    /// <summary>`GMEM_MOVEABLE | GMEM_ZEROINIT`; přesouvatelnou paměť schránka vyžaduje.</summary>
    public const uint GlobalMoveableZeroed = 0x0042;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenClipboard(nint newOwner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    public static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    public static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterClipboardFormat(string name);

    [LibraryImport("user32.dll")]
    public static partial uint GetClipboardSequenceNumber();

    [LibraryImport("kernel32.dll")]
    public static partial nint GlobalAlloc(uint flags, nuint size);

    [LibraryImport("kernel32.dll")]
    public static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll")]
    public static partial void* GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll")]
    public static partial nuint GlobalSize(nint memory);

    // Kurzor

    public const uint BitFields = 3;

    /// <summary>`BITMAPV5HEADER`, 124 bajtů. Starší hlavička průhlednost nezaručuje.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapV5Header
    {
        public uint Size;
        public int Width;
        /// <summary>Záporná výška znamená řádky shora dolů.</summary>
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
        public uint RedMask;
        public uint GreenMask;
        public uint BlueMask;
        public uint AlphaMask;
        public uint ColorSpace;
        public fixed int Endpoints[9];
        public uint GammaRed;
        public uint GammaGreen;
        public uint GammaBlue;
        public uint Intent;
        public uint ProfileData;
        public uint ProfileSize;
        public uint Reserved;
    }

    /// <summary>`ICONINFO`, 32 bajtů</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IconInfo
    {
        /// <summary>0 = kurzor, 1 = ikona</summary>
        public int IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public nint Mask;
        public nint Color;
    }

    [LibraryImport("gdi32.dll")]
    public static partial nint CreateDIBSection(nint deviceContext, BitmapV5Header* header, uint usage, void** bits, nint section, uint offset);

    [LibraryImport("gdi32.dll")]
    public static partial nint CreateBitmap(int width, int height, uint planes, uint bitCount, void* bits);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteObject(nint handle);

    [LibraryImport("user32.dll")]
    public static partial nint CreateIconIndirect(IconInfo* info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(nint icon);
}
