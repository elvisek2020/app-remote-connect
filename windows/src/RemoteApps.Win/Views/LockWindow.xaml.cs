using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Jediné okno zamčené aplikace. Nesmí z něj jít poznat, k čemu je kdo připojený.</summary>
public partial class LockWindow : Window
{
    private readonly AppLock _lock;
    /// <summary>Windows Hello se nabídne samo, jen když se uživatel do aplikace vrací. Kdo ji zamkl sám, zrovna odchází.</summary>
    private bool _asksWhenActivated;
    private bool _isAsking, _isConfirmed, _canClose;

    /// <param name="windows">Okna, místo kterých tohle bude, odshora dolů.</param>
    /// <param name="isForeground">Aplikace je v popředí. Jinak se okno nesmí vnutit před cizí program.</param>
    internal LockWindow(AppLock appLock, List<nint> windows, bool isForeground)
    {
        _lock = appLock;
        _asksWhenActivated = !isForeground || windows.Count == 0;
        InitializeComponent();
        Logo.Source = AboutWindow.LargestIcon();
        Status.Text = App.Current.RunningSessions > 0 ? "Připojení běží dál." : "Odemkneš ji přes Windows Hello.";
        ShowActivated = isForeground;
        Handle = new WindowInteropHelper(this).EnsureHandle();
        if (windows.Count > 0) Place(windows);
        Activated += (_, _) =>
        {
            if (!_asksWhenActivated) return;
            _asksWhenActivated = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, Unlock);
        };
        Loaded += (_, _) => UnlockButton.Focus();
    }

    internal nint Handle { get; }

    /// <summary>Na místo horního okna a pod něj, takže na pozadí nic nepřekryje.</summary>
    private unsafe void Place(List<nint> windows)
    {
        var top = windows.Find(window => !Native.IsIconic(window));
        if (top == 0)
        {
            WindowState = WindowState.Minimized;
            return;
        }
        Native.Rectangle target, own;
        if (!Native.GetWindowRect(top, &target) || !Native.GetWindowRect(Handle, &own)) return;
        var x = (target.Left + target.Right - own.Right + own.Left) / 2;
        var y = (target.Top + target.Bottom - own.Bottom + own.Top) / 2;
        Native.SetWindowPos(Handle, top, x, y, 0, 0, Native.PositionNoSize | Native.PositionNoActivate);
    }

    // Odemčení

    private void OnUnlock(object sender, RoutedEventArgs e) => Unlock();

    private async void Unlock()
    {
        if (_isAsking || _canClose) return;
        _isAsking = true;
        UnlockButton.IsEnabled = false;
        ShowProblem(null);
        var result = await _lock.UnlockAsync();
        _isAsking = false;
        UnlockButton.IsEnabled = true;
        if (result == OwnerCheck.Verified) return;
        ShowProblem(result.Advice());
        if (IsActive) UnlockButton.Focus();
    }

    private void ShowProblem(string? text)
    {
        Problem.Text = text ?? "";
        Problem.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        if (text is not null) ConnectionWindow.Announce(Problem);
    }

    // Konec. Zámek aplikaci ukončit nebrání, jinak by se jí bez Windows Hello nešlo zbavit.

    internal void CloseUnlocked()
    {
        _canClose = true;
        Close();
    }

    private void OnQuit(object sender, RoutedEventArgs e) => Quit();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_canClose) return;
        e.Cancel = true;
        Quit();
    }

    private void Quit()
    {
        var sessions = App.Current.RunningSessions;
        if (sessions > 0 && !_isConfirmed)
        {
            _isConfirmed = true;
            ShowProblem($"Ukončením se odpojí běžící připojení (počet: {sessions}) a přijdeš o rozepsané úpravy.");
            QuitButton.Content = "Přesto ukončit";
            return;
        }
        _canClose = true;
        App.Current.Shutdown();
    }
}
