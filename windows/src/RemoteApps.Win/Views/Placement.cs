using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Umístění dialogu, který se výškou přizpůsobuje obsahu.</summary>
internal static class Placement
{
    /// <summary>Volá se, než se okno poprvé ukáže.</summary>
    public static void FitToMonitor(Window window)
    {
        // Vlastní okno ještě nemusí být na svém místě.
        if (WorkArea(window.Owner ?? window) is var (top, bottom)) window.MaxHeight = bottom - top;
    }

    /// <summary>Okno po změně obsahu povyroste nebo se zmenší. Zůstane uprostřed, ale celé na monitoru, hlavně titulek, za
    /// který se dá přetáhnout.</summary>
    public static void KeepOnMonitor(Window window, SizeChangedInfo sizeInfo)
    {
        if (!window.IsLoaded) return;
        var centered = window.Top - (sizeInfo.NewSize.Height - sizeInfo.PreviousSize.Height) / 2;
        if (WorkArea(window) is var (top, bottom))
        {
            // Okno mohl uživatel přetáhnout na jiný monitor.
            window.MaxHeight = bottom - top;
            centered = Math.Max(top, Math.Min(centered, bottom - sizeInfo.NewSize.Height));
        }
        window.Top = centered;
    }

    /// <summary>Svislý rozsah monitoru s oknem bez hlavního panelu, v jednotkách WPF.</summary>
    private static (double Top, double Bottom)? WorkArea(Window window)
    {
        var info = new Native.MonitorInfo { Size = (uint)Marshal.SizeOf<Native.MonitorInfo>() };
        var monitor = Native.MonitorFromWindow(new WindowInteropHelper(window).Handle, Native.MonitorNearest);
        if (!Native.GetMonitorInfo(monitor, ref info)) return null;
        var scale = VisualTreeHelper.GetDpi(window).DpiScaleY;
        return (info.Work.Top / scale, info.Work.Bottom / scale);
    }
}
