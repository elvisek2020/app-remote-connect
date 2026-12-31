using System.Runtime.InteropServices;
using System.Windows.Interop;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Platform;

/// <summary>Textová schránka Windows. Přímo přes Win32, protože WPF čeká na obsazenou schránku i sekundu a neumí
/// v jednom zápisu vyloučit tajný text z historie.</summary>
internal sealed unsafe class WindowsClipboard : ILocalClipboard, IDisposable
{
    /// <summary>Delší text by relace stejně nepřenesla, tak se ani nekopíruje do paměti.</summary>
    private const int MaximumLength = 4 * 1024 * 1024;

    private static readonly uint Exclude = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint AllowHistory = Native.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    /// <summary>Jen pro zápis: zákaz cloudu sám o sobě tajný obsah neznamená.</summary>
    private static readonly uint AllowCloud = Native.RegisterClipboardFormat("CanUploadToCloudClipboard");
    /// <summary>Starší dohoda správců hesel (KeePass).</summary>
    private static readonly uint ViewerIgnore = Native.RegisterClipboardFormat("Clipboard Viewer Ignore");

    /// <summary>Bez okna by schránka po vyprázdnění neměla vlastníka a zápis by selhal. Okno jen pro zprávy (HWND_MESSAGE).</summary>
    private readonly HwndSource _owner = new(new HwndSourceParameters("RemoteApps.Clipboard", 0, 0) { ParentWindow = -3, WindowStyle = 0 });

    public uint ChangeCount => Native.GetClipboardSequenceNumber();

    public void Dispose() => _owner.Dispose();

    public bool TryRead(out ClipboardText? text)
    {
        text = null;
        if (!TryOpen()) return false;
        try
        {
            if (Text() is { Length: > 0 } content) text = new(content, IsConfidential());
            return true;
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    public bool TryWrite(ClipboardText text)
    {
        if (!TryOpen()) return false;
        try
        {
            if (!Native.EmptyClipboard()) return false;
            // Značky napřed: tajný text bez nich nesmí ve schránce zůstat.
            if (text.IsConfidential && !(Put(Exclude, new byte[4]) && Put(AllowHistory, new byte[4]) && Put(AllowCloud, new byte[4])))
            {
                Native.EmptyClipboard();
                return false;
            }
            return Put(Native.ClipboardUnicodeText, MemoryMarshal.AsBytes(text.Text.AsSpan()));
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    /// <summary>Schránku má vždy jen jeden program, obvykle na pár milisekund. Déle vlákno rozhraní nečeká,
    /// volající to zkusí znovu.</summary>
    private bool TryOpen()
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) Thread.Sleep(4);
            if (Native.OpenClipboard(_owner.Handle)) return true;
        }
        return false;
    }

    private static string? Text() => Read(Native.ClipboardUnicodeText, memory =>
    {
        var characters = MemoryMarshal.Cast<byte, char>(memory);
        var window = characters[..Math.Min(characters.Length, MaximumLength)];
        var end = window.IndexOf('\0');
        return end >= 0 ? new string(window[..end]) : characters.Length <= MaximumLength ? new string(window) : null;
    });

    private static bool IsConfidential() =>
        Native.IsClipboardFormatAvailable(Exclude) || Native.IsClipboardFormatAvailable(ViewerIgnore) || IsForbidden(AllowHistory);

    /// <summary>Formát nese DWORD; nula znamená zákaz.</summary>
    private static bool IsForbidden(uint format) =>
        Read(format, memory => memory.Length >= sizeof(uint) && MemoryMarshal.Read<uint>(memory) == 0 ? "" : null) is not null;

    private static string? Read(uint format, Func<ReadOnlySpan<byte>, string?> reader)
    {
        // Obsah patří schránce, uvolňovat se nesmí.
        var memory = Native.GetClipboardData(format);
        if (memory == 0) return null;
        var bytes = Native.GlobalLock(memory);
        if (bytes is null) return null;
        try { return reader(new(bytes, (int)Math.Min(Native.GlobalSize(memory), int.MaxValue))); }
        finally { Native.GlobalUnlock(memory); }
    }

    /// <summary>Vloží obsah zakončený dvěma nulovými bajty.</summary>
    private static bool Put(uint format, ReadOnlySpan<byte> content)
    {
        if (format == 0) return false;
        var memory = Native.GlobalAlloc(Native.GlobalMoveableZeroed, (nuint)content.Length + sizeof(char));
        if (memory == 0) return false;
        var bytes = Native.GlobalLock(memory);
        if (bytes is not null)
        {
            content.CopyTo(new(bytes, content.Length));
            Native.GlobalUnlock(memory);
            // Po úspěchu paměť patří Windows.
            if (Native.SetClipboardData(format, memory) != 0) return true;
        }
        Native.GlobalFree(memory);
        return false;
    }
}
