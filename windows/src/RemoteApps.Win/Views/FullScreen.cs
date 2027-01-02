using System.Windows;

namespace RemoteApps.Win.Views;

/// <summary>Přepne okno na celou obrazovku a zpátky do podoby, jakou mělo předtím.</summary>
internal sealed class FullScreen(Window window)
{
    private (WindowState State, WindowStyle Style, ResizeMode Resize)? _before;

    public void Set(bool isOn)
    {
        if (isOn == _before is not null) return;
        if (isOn)
        {
            _before = (window.WindowState, window.WindowStyle, window.ResizeMode);
            // Už maximalizované okno by po odebrání rámu nechalo vidět hlavní panel.
            window.WindowState = WindowState.Normal;
            window.WindowStyle = WindowStyle.None;
            window.ResizeMode = ResizeMode.NoResize;
            window.WindowState = WindowState.Maximized;
        }
        else if (_before is var (state, style, resize))
        {
            _before = null;
            window.WindowState = WindowState.Normal;
            window.WindowStyle = style;
            window.ResizeMode = resize;
            window.WindowState = state;
        }
    }
}
