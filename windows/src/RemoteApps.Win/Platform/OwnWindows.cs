using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RemoteApps.Win.Platform;

/// <summary>Okna celé aplikace, i ta, o kterých WPF neví: hlášení, výběr souboru, otevřené nabídky.</summary>
internal static unsafe class OwnWindows
{
    private const uint KeepsPlace = Native.PositionNoSize | Native.PositionNoMove | Native.PositionNoOrder | Native.PositionNoOwnerOrder | Native.PositionNoActivate;

    /// <summary>Viditelná okna odshora dolů, i minimalizovaná.</summary>
    public static List<nint> Visible()
    {
        List<nint> found = [];
        var handle = GCHandle.Alloc(found);
        try { Native.EnumWindows(&Collect, GCHandle.ToIntPtr(handle)); }
        finally { handle.Free(); }
        return found;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Collect(nint window, nint found)
    {
        if (IsOwn(window) && Native.IsWindowVisible(window)) ((List<nint>)GCHandle.FromIntPtr(found).Target!).Add(window);
        return 1;
    }

    private static bool IsOwn(nint window)
    {
        uint process;
        return window != 0 && Native.GetWindowThreadProcessId(window, &process) != 0 && process == Environment.ProcessId;
    }

    /// <summary>Aplikace je v popředí.</summary>
    public static bool IsForeground => IsOwn(Native.GetForegroundWindow());

    /// <summary>Schová okno, aniž by se to dozvědělo WPF nebo smyčka dialogu. Zmizí i z hlavního panelu a náhledů.</summary>
    public static void Hide(nint window) => Native.SetWindowPos(window, 0, 0, 0, 0, 0, KeepsPlace | Native.PositionHide);

    /// <summary>Vrátí okno tam, kde bylo. Mezitím mohlo zaniknout.</summary>
    public static void Show(nint window)
    {
        if (IsOwn(window)) Native.SetWindowPos(window, 0, 0, 0, 0, 0, KeepsPlace | Native.PositionShow);
    }

    /// <summary>Přenese aplikaci do popředí.</summary>
    /// <param name="preferred">Které okno; když na něj kvůli otevřenému dialogu nejde sáhnout, dostane přednost ten dialog.</param>
    public static void BringForward(nint preferred)
    {
        // S minimalizovaným oknem je schovaný i jeho dialog.
        if (Native.IsIconic(preferred)) Native.ShowWindow(preferred, Native.ShowRestored);
        var target = Native.IsWindowEnabled(preferred) ? preferred : Visible().Find(Native.IsWindowEnabled);
        if (target != 0) Native.SetForegroundWindow(target);
    }
}
