using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>
/// Klávesnicový háček: jen on dostane klávesu Windows, Alt+Tab a podobné dřív než systém. Volá se ve vlákně, které
/// ho nainstalovalo. V celé aplikaci je nejvýš jeden a jen dokud má relace fokus.
/// </summary>
/// <param name="handler">Musí být rychlý. True znamená, že klávesa do Windows nedojde.</param>
internal sealed unsafe class KeyboardHook(Func<WindowsKeyEvent, bool> handler)
{
    private static KeyboardHook? _current;
    private nint _handle;
    private nint _window;

    /// <summary>Kdy háček naposledy viděl klávesu, v hodnotách <see cref="Native.GetTickCount"/>. Co spolkne, nemusí systém počítat jako vstup.</summary>
    public static uint? LastKeyTime { get; private set; }

    /// <summary>Virtuální kód klávesy, kterou háček naposledy pustil do Windows.</summary>
    public ushort LastPassed { get; private set; }

    public bool Install(nint window)
    {
        _current?.Remove();
        LastPassed = 0;
        _window = window;
        _current = this;
        _handle = Native.SetWindowsHookEx(Native.LowLevelKeyboardHook, &Callback, Native.GetModuleHandle(null), 0);
        if (_handle != 0) return true;
        _current = null;
        return false;
    }

    public void Remove()
    {
        if (_handle != 0) Native.UnhookWindowsHookEx(_handle);
        _handle = 0;
        if (_current == this) _current = null;
    }

    /// <summary>Pro pád aplikace: nesmí po ní zůstat háček, který polyká klávesy.</summary>
    public static void RemoveCurrent() => _current?.Remove();

    /// <summary>Virtuální kódy držených kláves. Platí jen, dokud háček nic nespolkl.</summary>
    public static List<ushort> HeldKeys()
    {
        List<ushort> held = [];
        for (ushort key = 0x07; key < 0xFF; key++) if (Native.GetAsyncKeyState(key) < 0) held.Add(key);
        return held;
    }

    // Statická funkce místo delegáta: sběrač paměti ji nemůže uvolnit, dokud ji Windows volají.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint Callback(int code, nuint message, nint data)
    {
        try
        {
            if (code == 0) LastKeyTime = Native.GetTickCount();
            if (code == 0 && _current is { } hook && hook.Handle(*(Native.KeyboardHookEvent*)data)) return 1;
        }
        catch (Exception error)
        {
            // Výjimka nesmí přes hranici do Windows, shodila by celý proces.
            ErrorLog.Write(error);
        }
        return Native.CallNextHookEx(0, code, message, data);
    }

    private bool Handle(in Native.KeyboardHookEvent data)
    {
        // Háček vidí klávesy celého systému. Než dorazí zpráva o ztrátě fokusu, může být napsané už pro jiný program.
        if (Native.GetForegroundWindow() != _window) return false;
        var scanCode = data.ScanCode;
        var isExtended = (data.Flags & Native.KeyFlagExtended) != 0;
        if (scanCode == 0)
        {
            var mapped = Native.MapVirtualKeyEx(data.VirtualKey, Native.MapVirtualKeyToScanCodeEx, Native.GetKeyboardLayout(0));
            scanCode = mapped & 0xFF;
            isExtended |= mapped > 0xFF;
        }
        var isDown = (data.Flags & Native.KeyFlagUp) == 0;
        var swallow = handler(new((ushort)scanCode, isExtended, (ushort)data.VirtualKey, isDown, (data.Flags & Native.KeyFlagInjected) != 0));
        if (!swallow && isDown) LastPassed = (ushort)data.VirtualKey;
        return swallow;
    }
}
