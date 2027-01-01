using System.Windows;

namespace RemoteApps.Win.Views;

/// <summary>Okno s formulářem: výšku má podle obsahu a vejde se na monitor. Rozepsané údaje drží, dokud ho uživatel nezavře.</summary>
public abstract class Dialog : Window
{
    protected Dialog()
    {
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Placement.FitToMonitor(this);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Placement.KeepOnMonitor(this, sizeInfo);
    }

    private protected static void Show(UIElement element, bool isVisible) => element.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Otázka, na kterou je výchozí odpověď Ne.</summary>
    internal static bool Confirms(Window owner, string question, string title) =>
        MessageBox.Show(owner, question, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
}
