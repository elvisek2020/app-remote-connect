using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;
using RemoteApps.Win.Views;

namespace RemoteApps.Win;

/// <summary>
/// Co zámek znamená pro okna: všechna zmizí a místo nich je jedno zamčené. Schovávají se na úrovni Windows, protože terminál je
/// samostatné okno, které z WPF nejde zakrýt, a o hlášení nebo výběru souboru WPF ani neví. Relace běží dál.
/// </summary>
internal sealed class LockScreen
{
    private readonly App _app;
    private readonly AppLock _lock;
    /// <summary>Hlídá odchod a nečinnost.</summary>
    private readonly DispatcherTimer _checks = new() { Interval = TimeSpan.FromSeconds(1) };
    /// <summary>I v zamčené aplikaci může doběhnout práce, která chce ukázat hlášení; počká na odemčení.</summary>
    private readonly DispatcherTimer _guard = new() { Interval = TimeSpan.FromMilliseconds(100) };
    /// <summary>Schovaná okna odshora dolů.</summary>
    private readonly List<nint> _hidden = [];
    private LockWindow? _window;
    private bool _isActive = true, _isSessionLocked;

    public LockScreen(App app, AppLock appLock)
    {
        (_app, _lock) = (app, appLock);
        appLock.Changed += OnChanged;
        _checks.Tick += (_, _) => Check();
        _guard.Tick += (_, _) => HideAll();
        app.Activated += (_, _) => SetPresence(isActive: true);
        app.Deactivated += (_, _) => SetPresence(isActive: false);
        SystemEvents.SessionSwitch += (_, change) =>
        {
            if (change.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect) SetPresence(isSessionLocked: true);
            else if (change.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect) SetPresence(isSessionLocked: false);
        };
        SystemEvents.PowerModeChanged += (_, change) => { if (change.Mode == PowerModes.Resume) Check(); };
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKey));
        Follow();
    }

    private void SetPresence(bool? isActive = null, bool? isSessionLocked = null)
    {
        _isActive = isActive ?? _isActive;
        _isSessionLocked = isSessionLocked ?? _isSessionLocked;
        _lock.SetPresent(_isActive && !_isSessionLocked);
    }

    private void Check() => _lock.Check(Uptime.Idle);

    private void Follow() => _checks.IsEnabled = _lock is { Options.IsOn: true, IsLocked: false };

    /// <summary>Změní a uloží volby zámku; oslabit ho smí jen ověřený majitel.</summary>
    public async Task<OwnerCheck> ChangeAsync(LockOptions options)
    {
        var result = await _lock.ChangeAsync(options);
        if (result != OwnerCheck.Verified) return result;
        _app.Settings = _app.Settings.With(options);
        Follow();
        return result;
    }

    /// <summary>Ctrl+Alt+L. V obrazu a v terminálu patří klávesy druhé straně.</summary>
    private void OnKey(object sender, KeyEventArgs e)
    {
        // AltGr Windows hlásí jako Ctrl+Alt a třeba polsky se jím s L píše ł.
        if ((e.Key == Key.System ? e.SystemKey : e.Key) != Key.L || Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Alt) || Keyboard.IsKeyDown(Key.RightAlt)) return;
        if (e.Handled || !_lock.Options.IsOn || ConnectionContent.IsRemoteKey(e)) return;
        e.Handled = true;
        if (!e.IsRepeat) _lock.Lock();
    }

    // Okna

    private void OnChanged()
    {
        Follow();
        // Zamknout se může uprostřed přepínání oken, kdy Windows další nové okno nesnesou.
        if (_lock.IsLocked) _app.Dispatcher.BeginInvoke(DispatcherPriority.Send, Cover); else Uncover();
    }

    /// <summary>Ukáže zamčené okno místo všech ostatních.</summary>
    public void Cover()
    {
        if (!_lock.IsLocked || _window is not null) return;
        var windows = OwnWindows.Visible();
        // Po spuštění žádné okno ještě není a aplikace v popředí bude.
        var isForeground = OwnWindows.IsForeground || windows.Count == 0;
        // Otevřená nabídka nebo tažení drží myš a zamčené okno by na ni nereagovalo.
        Mouse.Capture(null);
        if (OwnWindows.IsForeground) Native.SendMessage(Native.GetForegroundWindow(), Native.CancelModeMessage, 0, 0);
        _window = new(_lock, windows, isForeground);
        _window.Show();
        HideAll();
        _guard.Start();
    }

    private void HideAll()
    {
        foreach (var window in OwnWindows.Visible())
        {
            if (window == _window?.Handle) continue;
            OwnWindows.Hide(window);
            if (!_hidden.Contains(window)) _hidden.Add(window);
        }
    }

    private void Uncover()
    {
        if (_window is not { } window) return;
        _guard.Stop();
        foreach (var hidden in Enumerable.Reverse(_hidden)) OwnWindows.Show(hidden);
        // Po spuštění tu ještě žádné není. Otevřít se musí dřív, než se zavře zamčené, jinak by skončila aplikace.
        if (!_app.HasWindows) _app.ShowLibrary();
        var top = _hidden.FirstOrDefault();
        _hidden.Clear();
        _window = null;
        if (top != 0) OwnWindows.BringForward(top);
        window.CloseUnlocked();
    }

    /// <summary>Aplikace končí a místo ní se spustí nová verze, která se zamkne sama.</summary>
    public void Stop()
    {
        _lock.Changed -= OnChanged;
        _checks.Stop();
        _guard.Stop();
        _window?.CloseUnlocked();
    }

    /// <summary>Druhé spuštění zamčené aplikace.</summary>
    public void BringForward()
    {
        if (_window is { } window) OwnWindows.BringForward(window.Handle);
    }
}
