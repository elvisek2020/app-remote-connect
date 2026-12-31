using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Views;

/// <summary>Okno jedné relace: obraz, lišta, stav připojení a otázka na heslo.</summary>
public partial class SessionWindow : Window
{
    private const int WheelMessage = 0x020A, HorizontalWheelMessage = 0x020E;
    private const double WheelNotch = 120;
    /// <summary>`MK_CONTROL`</summary>
    private const int WheelWithControl = 0x0008;

    /// <summary>Zkratky, které by jinak uživatel musel znát z Macu.</summary>
    private static readonly (string Title, string Keys, ushort[] Usages)[] Shortcuts =
    [
        ("Přepnout aplikaci", "⌘⇥", [KeyUsage.LeftCommand, KeyUsage.Tab]),
        ("Spotlight", "⌘Mezerník", [KeyUsage.LeftCommand, 0x2C]),
        ("Mission Control", "⌃↑", [KeyUsage.LeftControl, 0x52]),
        ("Zavřít okno", "⌘W", [KeyUsage.LeftCommand, 0x1A]),
        ("Ukončit aplikaci", "⌘Q", [KeyUsage.LeftCommand, 0x14]),
        ("Vynutit ukončení", "⌥⌘⎋", [KeyUsage.LeftOption, KeyUsage.LeftCommand, 0x29]),
        ("Zamknout obrazovku", "⌃⌘Q", [KeyUsage.LeftControl, KeyUsage.LeftCommand, 0x14]),
    ];

    private readonly Guid _id;
    private readonly KeyboardHook _hook;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    /// <summary>Na celé obrazovce hlídá, kdy lištu ukázat a schovat.</summary>
    private readonly DispatcherTimer _toolbarTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private SessionController _controller;
    private nint _handle;
    private bool _hasInput;
    private bool _isLocked;
    private bool _isFullScreen;
    private WindowState _stateBeforeFullScreen;
    private int _ticksAtTop;
    private bool _isCtrlDown, _isAltDown;
    /// <summary>Co má dostat fokus, až uživatel do okna přejde.</summary>
    private UIElement? _pendingFocus;

    internal SessionWindow(ConnectionProfile profile)
    {
        InitializeComponent();
        _id = profile.Id;
        _hook = new(OnKey);
        _controller = Adopt(profile);

        Picture.ZoomModeChanged += ShowZoom;
        Picture.PictureTooLarge += () => ShowNotice("Obraz všech displejů se nevešel do paměti. Vyber v nabídce Displej jen jeden.");
        Picture.IsKeyboardFocusedChanged += (_, _) => UpdateInput();
        Activated += (_, _) =>
        {
            if (_pendingFocus is { IsVisible: true, IsEnabled: true } target) target.Focus();
            _pendingFocus = null;
            UpdateInput();
        };
        Deactivated += (_, _) => UpdateInput();
        StateChanged += (_, _) => _controller.SetSuspended(WindowState == WindowState.Minimized);
        SystemEvents.SessionSwitch += OnSessionSwitch;
        _noticeTimer.Tick += (_, _) => HideNotice();
        _toolbarTimer.Tick += (_, _) => UpdateFullScreenToolbar();

        BuildShortcutMenu();
        ShowZoom();
        ShowState();
    }

    internal bool IsBusy => _controller.IsBusy;

    // Relace

    private SessionController Adopt(ConnectionProfile profile)
    {
        var controller = App.Current.CreateSession(profile);
        controller.Keyboard.Mapping = profile.Keyboard;
        controller.StateChanged += OnStateChanged;
        controller.LayoutChanged += OnLayoutChanged;
        controller.Notice += OnNotice;
        controller.Login.PendingChanged += ShowState;
        controller.SetSuspended(WindowState == WindowState.Minimized);
        Picture.Attach(controller);
        Title = profile.DisplayName;
        return controller;
    }

    private void Release(SessionController controller)
    {
        controller.StateChanged -= OnStateChanged;
        controller.LayoutChanged -= OnLayoutChanged;
        controller.Notice -= OnNotice;
        controller.Login.PendingChanged -= ShowState;
        App.Current.Close(controller);
    }

    /// <summary>Připojí se podle současné podoby profilu; mohl se mezitím upravit.</summary>
    internal void Connect()
    {
        if (_controller.IsBusy) return;
        if (App.Current.Find(_id) is { } latest && latest != _controller.Profile)
        {
            Release(_controller);
            _controller = Adopt(latest);
        }
        _controller.Connect();
    }

    internal void ForgetPassword() => _controller.Login.Forget();

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        // Statická událost by okno držela v paměti navždy.
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _noticeTimer.Stop();
        _toolbarTimer.Stop();
        SetInput(false);
        Picture.Detach();
        LoginPassword.Clear();
        Release(_controller);
    }

    private void OnStateChanged(SessionState state)
    {
        ShowState();
        if (state is SessionState.Connected)
        {
            Title = _controller.Info is { RemoteName.Length: > 0 } info ? info.RemoteName : _controller.Profile.DisplayName;
            FocusWhenActive(Picture);
        }
        UpdateInput();
    }

    private void OnLayoutChanged(DesktopLayout layout)
    {
        DisplayMenu.Items.Clear();
        DisplayMenu.Visibility = layout.AllDisplays.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (layout.AllDisplays.Count < 2) return;
        foreach (var display in layout.AllDisplays)
        {
            // Podtržítko v názvu by nabídka brala jako přístupovou klávesu.
            AddDisplay($"{display.Name.Replace("_", "__")} ({display.Frame.Width} × {display.Frame.Height})", display.Id);
        }
        AddDisplay("Všechny displeje", null);

        void AddDisplay(string title, uint? display)
        {
            var item = new MenuItem { Header = title, IsChecked = _controller.SelectedDisplay == display };
            item.Click += (_, _) => Do(() => _controller.SelectDisplay(display));
            DisplayMenu.Items.Add(item);
        }
    }

    // Stav

    private void ShowState()
    {
        var state = _controller.State;
        var isLive = state is SessionState.Connected;
        Picture.IsLive = isLive;
        SessionTools.IsEnabled = isLive;
        Card.Visibility = isLive ? Visibility.Collapsed : Visibility.Visible;
        if (isLive) return;
        if (_controller.Login.Pending is { } prompt)
        {
            ShowLogin(prompt);
            return;
        }
        LoginForm.Tag = null;
        LoginForm.Visibility = Visibility.Collapsed;
        LoginPassword.Clear();
        Status.Visibility = Visibility.Visible;
        switch (state)
        {
            case SessionState.Connecting connecting:
                ShowStatus(connecting.Phase?.Title() ?? "Připojuji", connecting.Phase?.Advice(), close: "Zrušit");
                break;
            case SessionState.Reconnecting reconnecting:
                ShowStatus("Spojení se přerušilo", $"Obnovuji ho, pokus {reconnecting.Attempt}.", close: "Odpojit");
                break;
            case SessionState.Failed failed:
                ShowStatus(failed.Kind.Title(), failed.Kind.Advice(), failed.Detail, retry: "Zkusit znovu", isWarning: true);
                break;
            case SessionState.Ended ended:
                ShowStatus(ended.Reason.Kind.Title(), ended.Reason.Kind.Advice(), ended.Reason.Detail, retry: "Připojit znovu");
                break;
            default:
                ShowStatus("Odpojeno", null, retry: "Připojit");
                break;
        }
    }

    /// <param name="retry">Null znamená, že se právě připojuje.</param>
    private void ShowStatus(string title, string? advice, string? detail = null, string close = "Zavřít", string? retry = null, bool isWarning = false)
    {
        var isNew = StatusTitle.Text != title;
        StatusIcon.Visibility = Visible(isWarning);
        StatusProgress.Visibility = Visible(retry is null);
        // Neurčitý průběh se animuje, i když není vidět.
        StatusProgress.IsIndeterminate = retry is null;
        StatusTitle.Text = title;
        StatusAdvice.Text = advice ?? "";
        StatusAdvice.Visibility = Visible(!string.IsNullOrEmpty(advice));
        StatusDetail.Text = detail ?? "";
        StatusDetail.Visibility = Visible(!string.IsNullOrEmpty(detail));
        CloseButton.Content = close;
        RetryButton.Content = retry;
        RetryButton.Visibility = Visible(retry is not null);
        if (!isNew) return;
        Announce(StatusTitle);
        // Během připojování ne tlačítko: podržený Enter ze seznamu by ho hned stiskl a připojení zrušil.
        FocusWhenActive(retry is null ? Card : RetryButton);
    }

    /// <summary>`Focus()` v okně na pozadí by ho vytáhl dopředu a uživatel by dopsal do jiného Macu, než chtěl.</summary>
    private void FocusWhenActive(UIElement element)
    {
        if (IsActive) element.Focus();
        _pendingFocus = IsActive ? null : element;
    }

    private static Visibility Visible(bool isVisible) => isVisible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Přečte změnu čtečka obrazovky; samotné LiveSetting ve WPF nestačí.</summary>
    private static void Announce(UIElement element) =>
        UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    private void OnRetry(object sender, RoutedEventArgs e) => Connect();
    private void OnClose(object sender, RoutedEventArgs e) => Close();

    // Heslo

    private void ShowLogin(LoginPrompt prompt)
    {
        if (ReferenceEquals(LoginForm.Tag, prompt)) return;
        LoginForm.Tag = prompt;
        LoginTitle.Text = _controller.Profile.DisplayName;
        // Po odmítnutí zůstane jméno, které uživatel zadal; opravuje se nejspíš jen heslo.
        if (prompt.Request.Attempt == 1 || LoginName.Text.Length == 0) LoginName.Text = prompt.Username;
        LoginPassword.Clear();
        LoginProblem.Visibility = Visible(prompt.Request.Attempt > 1);
        Status.Visibility = Visibility.Collapsed;
        StatusTitle.Text = "";
        LoginForm.Visibility = Visibility.Visible;
        ValidateLogin();
        LoginForm.UpdateLayout();
        FocusWhenActive(LoginName.Text.Length == 0 ? LoginName : LoginPassword);
        if (prompt.Request.Attempt > 1) Announce(LoginProblem);
    }

    private void OnLoginNameChanged(object sender, TextChangedEventArgs e) => ValidateLogin();
    private void OnPasswordChanged(object sender, RoutedEventArgs e) => ValidateLogin();

    // Délka místo textu: ten by při každém stisku nechal v paměti další kopii hesla.
    private void ValidateLogin()
    {
        using var password = LoginPassword.SecurePassword;
        LoginButton.IsEnabled = LoginName.Text.Trim().Length > 0 && password.Length > 0;
    }

    private void OnLogin(object sender, RoutedEventArgs e)
    {
        if (LoginForm.Tag is not LoginPrompt prompt) return;
        var credentials = new Credentials(LoginName.Text.Trim(), LoginPassword.Password);
        LoginPassword.Clear();
        _controller.Login.Answer(prompt, credentials, LoginRemember.IsChecked == true);
    }

    private void OnCancelLogin(object sender, RoutedEventArgs e)
    {
        if (LoginForm.Tag is LoginPrompt prompt) _controller.Login.Answer(prompt, null);
    }

    // Sdělení

    private void OnNotice(SessionNotice notice)
    {
        if (notice.Text() is { Length: > 0 } text) ShowNotice(text);
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        Notice.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
        Announce(NoticeText);
    }

    private void HideNotice()
    {
        _noticeTimer.Stop();
        Notice.Visibility = Visibility.Collapsed;
    }

    private void OnDismissNotice(object sender, RoutedEventArgs e) => HideNotice();

    // Lišta

    /// <summary>Provede volbu z lišty a vrátí klávesnici Macu.</summary>
    private void Do(Action action)
    {
        action();
        // Až se nabídka zavře; ta by si jinak fokus vzala zpátky.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FocusWhenActive(Picture));
    }

    private void OnFit(object sender, RoutedEventArgs e) => Do(() => Picture.SetZoom(ZoomMode.Fit));
    private void OnActualSize(object sender, RoutedEventArgs e) => Do(() => Picture.SetZoom(ZoomMode.ActualSize));
    private void OnFullScreen(object sender, RoutedEventArgs e) => Do(ToggleFullScreen);

    private void ShowZoom()
    {
        FitButton.IsChecked = Picture.ZoomMode == ZoomMode.Fit;
        ActualSizeButton.IsChecked = Picture.ZoomMode == ZoomMode.ActualSize;
    }

    private void BuildShortcutMenu()
    {
        foreach (var (title, keys, usages) in Shortcuts)
        {
            var item = new MenuItem { Header = title, InputGestureText = keys };
            // Zkratka jde ven až po návratu fokusu: jeho ztráta by ji hned zase pustila.
            item.Click += (_, _) =>
            {
                Do(() => { });
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _controller.SendShortcut(usages));
            };
            ShortcutMenu.Items.Add(item);
        }
        ShortcutMenu.Items.Add(new Separator());
        var shortcuts = new MenuItem { Header = "Ctrl jako ⌘, klávesa Windows jako ⌃" };
        var swapped = new MenuItem { Header = "Ctrl jako ⌃, klávesa Windows jako ⌘ (pro Terminál)" };
        Check(_controller.Keyboard.Mapping);
        shortcuts.Click += (_, _) => Choose(KeyMapping.Shortcuts);
        swapped.Click += (_, _) => Choose(KeyMapping.Swapped);
        ShortcutMenu.Items.Add(shortcuts);
        ShortcutMenu.Items.Add(swapped);

        void Choose(KeyMapping mapping) => Do(() =>
        {
            _controller.Keyboard.Mapping = mapping;
            Check(mapping);
            App.Current.Remember(this, _id, mapping);
        });

        void Check(KeyMapping mapping)
        {
            shortcuts.IsChecked = mapping == KeyMapping.Shortcuts;
            swapped.IsChecked = mapping == KeyMapping.Swapped;
        }
    }

    // Celá obrazovka

    private void ToggleFullScreen()
    {
        _isFullScreen = !_isFullScreen;
        if (_isFullScreen)
        {
            _stateBeforeFullScreen = WindowState;
            // Už maximalizované okno by po odebrání rámu nechalo vidět hlavní panel.
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            Grid.SetRow(Toolbar, 1);
            Toolbar.VerticalAlignment = VerticalAlignment.Top;
            Toolbar.Visibility = Visibility.Collapsed;
            _toolbarTimer.Start();
            ShowNotice("Zpátky do okna se vrátíš Ctrl+Alt+Enter. Lištu ukáže ukazatel podržený u horního okraje, nebo Ctrl+Alt+Home.");
        }
        else
        {
            _toolbarTimer.Stop();
            Grid.SetRow(Toolbar, 0);
            Toolbar.VerticalAlignment = VerticalAlignment.Stretch;
            Toolbar.Visibility = Visibility.Visible;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _stateBeforeFullScreen;
            HideNotice();
        }
        FullScreenButton.Content = _isFullScreen ? "\uE73F" : "\uE740";
        var name = _isFullScreen ? "Zpátky do okna" : "Celá obrazovka";
        FullScreenButton.ToolTip = name + " (Ctrl+Alt+Enter)";
        System.Windows.Automation.AutomationProperties.SetName(FullScreenButton, name);
    }

    private void UpdateFullScreenToolbar()
    {
        if (Toolbar.IsVisible)
        {
            _ticksAtTop = 0;
            if (!Toolbar.IsMouseOver && !Toolbar.IsKeyboardFocusWithin) Toolbar.Visibility = Visibility.Collapsed;
        }
        // Nahoře má Mac vlastní nabídky, proto až když tam ukazatel zůstane.
        else if (!Picture.IsPointerAtTop) _ticksAtTop = 0;
        else if (++_ticksAtTop >= 3) Toolbar.Visibility = Visibility.Visible;
    }

    private void FocusToolbar()
    {
        Toolbar.Visibility = Visibility.Visible;
        Toolbar.UpdateLayout();
        Toolbar.MoveFocus(new(FocusNavigationDirection.First));
    }

    // Klávesnice a fokus

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_handle)?.AddHook(OnMessage);
    }

    /// <summary>Klávesnice patří Macu, jen dokud má fokus živý obraz v aktivním okně.</summary>
    private void UpdateInput() => SetInput(IsActive && !_isLocked && Picture.IsKeyboardFocused && _controller.State is SessionState.Connected);

    private void SetInput(bool active)
    {
        if (_hasInput == active) return;
        _hasInput = active;
        _isCtrlDown = _isAltDown = false;
        App.Current.ResetKeys();
        if (active)
        {
            _controller.SetActive(true, KeyboardHook.HeldKeys());
            if (!_hook.Install(_handle)) ShowNotice("Windows nedovolily převzít klávesnici. Myš funguje dál.");
        }
        else
        {
            _hook.Remove();
            _controller.SetActive(false);
            Picture.ForgetButtons();
        }
    }

    /// <summary>Na zamykací obrazovce okno fokus formálně neztratí.</summary>
    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        _isLocked = e.Reason switch
        {
            SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect => true,
            SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect => false,
            _ => _isLocked,
        };
        UpdateInput();
    }

    /// <summary>Volá se z háčku, takže tu nic nesmí čekat.</summary>
    private bool OnKey(WindowsKeyEvent key)
    {
        const ushort simulated = 0x200, home = 0x24;
        // Levý Ctrl, který si Windows vymyslely k AltGr, se nepočítá.
        if ((key.ScanCode & simulated) == 0)
        {
            if (key.VirtualKey is 0xA2 or 0xA3) _isCtrlDown = key.IsDown;
            if (key.VirtualKey is 0xA4 or 0xA5) _isAltDown = key.IsDown;
        }
        if (key.VirtualKey == home && key.IsDown && _isCtrlDown && _isAltDown)
        {
            // Jediná cesta z obrazu pryč bez myši; Tab i klávesa Windows patří Macu.
            Dispatcher.BeginInvoke(FocusToolbar);
            return true;
        }
        var result = _controller.HandleKey(key);
        if (result.Command == LocalCommand.ToggleFullScreen) Dispatcher.BeginInvoke(ToggleFullScreen);
        return result.Swallow;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Enter && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            if (!e.IsRepeat) ToggleFullScreen();
            e.Handled = true;
        }
        else if (_hasInput && KeyInterop.VirtualKeyFromKey(key) is var virtualKey and not 0 && virtualKey != _hook.LastPassed)
        {
            // Klávesa háček minula: Windows ho tiše odpojí, když někdy odpoví pozdě. Mohlo mu utéct i uvolnění Ctrl, takže se
            // na Macu všechno pustí a začne se znovu tím, co se opravdu drží.
            SetInput(false);
            UpdateInput();
            e.Handled = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || !Picture.IsLive) return;
        Picture.Focus();
        e.Handled = true;
    }

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message is WheelMessage or HorizontalWheelMessage)
        {
            // Souřadnice i posun mají znaménko; na monitoru vlevo od hlavního jsou záporné.
            int packed = unchecked((int)wParam), position = unchecked((int)lParam);
            var notches = (short)(packed >> 16) / WheelNotch;
            var isHorizontal = message == HorizontalWheelMessage;
            // Ctrl, který drží uživatel, háček spolkl. Když ho kolečko přesto hlásí, je to roztažení prstů na touchpadu.
            var zooms = !isHorizontal && (packed & WheelWithControl) != 0;
            handled = Picture.Scroll(new((short)position, (short)(position >> 16)), isHorizontal ? notches : 0, isHorizontal ? 0 : notches, zooms);
        }
        return 0;
    }
}
