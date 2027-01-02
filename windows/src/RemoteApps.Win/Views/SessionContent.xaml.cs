using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Views;

/// <summary>Jedna relace s plochou Macu nebo Windows: obraz, lišta a klávesnice.</summary>
public partial class SessionContent : ConnectionContent
{
    private const int WheelMessage = 0x020A, HorizontalWheelMessage = 0x020E;
    private const double WheelNotch = 120;
    /// <summary>`MK_CONTROL`</summary>
    private const int WheelWithControl = 0x0008;

    /// <summary>Zkratky, které by jinak uživatel musel znát z Macu.</summary>
    private static readonly (string Title, string Keys, ushort[] Usages)[] MacShortcuts =
    [
        ("Přepnout aplikaci", "⌘⇥", [KeyUsage.LeftCommand, KeyUsage.Tab]),
        ("Spotlight", "⌘Mezerník", [KeyUsage.LeftCommand, 0x2C]),
        ("Mission Control", "⌃↑", [KeyUsage.LeftControl, 0x52]),
        ("Zavřít okno", "⌘W", [KeyUsage.LeftCommand, 0x1A]),
        ("Ukončit aplikaci", "⌘Q", [KeyUsage.LeftCommand, 0x14]),
        ("Vynutit ukončení", "⌥⌘⎋", [KeyUsage.LeftOption, KeyUsage.LeftCommand, 0x29]),
        ("Zamknout obrazovku", "⌃⌘Q", [KeyUsage.LeftControl, KeyUsage.LeftCommand, 0x14]),
    ];

    /// <summary>Zkratky, které si nechávají zdejší Windows, a ty, které na dotykové klávesnici chybí. Klávesa Windows má kód klávesy ⌘.</summary>
    private static readonly (string Title, string Keys, ushort[] Usages)[] WindowsShortcuts =
    [
        ("Zabezpečení Windows", "Ctrl+Alt+Delete", [KeyUsage.LeftControl, KeyUsage.LeftOption, 0x4C]),
        ("Nabídka Start", "Win", [KeyUsage.LeftCommand]),
        ("Přepnout aplikaci", "Alt+Tab", [KeyUsage.LeftOption, KeyUsage.Tab]),
        ("Ukázat plochu", "Win+D", [KeyUsage.LeftCommand, 0x07]),
        ("Průzkumník", "Win+E", [KeyUsage.LeftCommand, 0x08]),
        ("Spustit", "Win+R", [KeyUsage.LeftCommand, 0x15]),
        ("Správce úloh", "Ctrl+Shift+Esc", [KeyUsage.LeftControl, KeyUsage.LeftShift, 0x29]),
        ("Zavřít okno", "Alt+F4", [KeyUsage.LeftOption, 0x3D]),
        ("Zamknout", "Win+L", [KeyUsage.LeftCommand, 0x0F]),
    ];

    private readonly KeyboardHook _hook;
    /// <summary>Na celé obrazovce hlídá, kdy lištu ukázat a schovat.</summary>
    private readonly DispatcherTimer _toolbarTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    /// <summary>Jednou za sekundu, dokud je relace připojená: měření obrazu a stav sdílené složky.</summary>
    private readonly DispatcherTimer _secondTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly PictureMeter _meter = new();
    /// <summary>Uživatel už ví, že se složka nesdílí.</summary>
    private bool _hasToldFolder;
    private SessionController _controller = null!;
    /// <summary>Okno Windows, ve kterém obraz zrovna je.</summary>
    private HwndSource? _source;
    private bool _hasInput;
    private bool _isLocked;
    private bool _isFullScreen;
    private int _ticksAtTop;

    internal SessionContent(ConnectionProfile profile)
    {
        InitializeComponent();
        _hook = new(OnKey);
        Start(profile, Card, Notice, SaveButton, PlaceButton, Unchecked, Picture);

        var isWindows = profile.Kind == ProfileKind.Windows;
        AutomationProperties.SetName(Picture, isWindows ? "Obraz vzdáleného počítače" : "Obraz vzdáleného Macu");
        AutomationProperties.SetHelpText(Picture,
            $"Klávesy jdou do {(isWindows ? "vzdáleného počítače" : "Macu")}. Na ovládání okna přejdeš Ctrl+Alt+Home, celou obrazovku přepneš Ctrl+Alt+Enter.");
        Picture.ZoomModeChanged += ShowZoom;
        Picture.PictureTooLarge += () => Notice.Show(isWindows
            ? "Obraz se nevešel do paměti. Zmenši okno."
            : "Obraz všech displejů se nevešel do paměti. Vyber v nabídce Displej jen jeden.");
        Picture.IsKeyboardFocusedChanged += (_, _) => UpdateInput();
        PresentationSource.AddSourceChangedHandler(this, OnSourceChanged);
        SystemEvents.SessionSwitch += OnSessionSwitch;
        App.Current.Lock.Changed += UpdateInput;
        _toolbarTimer.Tick += (_, _) => UpdateFullScreenToolbar();
        _secondTimer.Tick += (_, _) => UpdateMeasurement();

        BuildShortcutMenu(profile.Kind);
        ShowZoom();
    }

    private protected override TabKind Kind => TabKind.Session;
    internal override Size UsualSize => new(1280, 800);
    internal override Size SmallestSize => new(560, 400);

    // Relace

    private protected override IRemoteConnection Open(ConnectionProfile profile)
    {
        var controller = _controller = App.Current.CreateSession(profile);
        controller.Keyboard.Mapping = profile.Keyboard;
        controller.LayoutChanged += OnLayoutChanged;
        controller.SetSuspended(!IsShown || IsMinimized);
        Picture.Attach(controller);
        FitDisplay();
        return controller;
    }

    internal override void End()
    {
        // Statická událost by obsah držela v paměti navždy.
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        App.Current.Lock.Changed -= UpdateInput;
        _toolbarTimer.Stop();
        _secondTimer.Stop();
        SetInput(false);
        Picture.Detach();
        PresentationSource.RemoveSourceChangedHandler(this, OnSourceChanged);
        base.End();
    }

    private protected override void OnStateChanged(SessionState state)
    {
        base.OnStateChanged(state);
        if (state is SessionState.Connected)
        {
            SetTitle(_controller.Info is { RemoteName.Length: > 0 } info ? info.RemoteName : Profile.DisplayName);
            FocusWhenActive(Picture);
            _meter.Restart();
            _hasToldFolder = false;
            _secondTimer.Start();
        }
        else
        {
            _secondTimer.Stop();
            Measurement.Visibility = Visibility.Collapsed;
        }
        UpdateInput();
    }

    private void UpdateMeasurement()
    {
        if (_controller.Session is not { } session) return;
        // Čte se pořád, aby zapnuté měření ukázalo součet od začátku.
        MeasurementText.Text = _meter.Read(session.Statistics, session.Layout.Size);
        Measurement.Visibility = App.Current.Settings.ShowsMeasurement ? Visibility.Visible : Visibility.Collapsed;
        if (_hasToldFolder || session is not IFolderSharing { SharedFolder: FolderSharing.Failed }) return;
        _hasToldFolder = true;
        Notice.Show("Sdílená složka se nepřipojila: buď v tomhle počítači není, nebo ji vzdálený počítač odmítl. Relace běží bez ní.");
    }

    private protected override void ShowState()
    {
        Picture.IsLive = SessionTools.IsEnabled = _controller.State is SessionState.Connected;
        base.ShowState();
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

    // Kde je relace vidět

    private protected override void OnPlaced()
    {
        // Během přesunu do jiného okna se obraz nezastavuje, hned by se zase žádal celý.
        if (Host is not null) _controller.SetSuspended(!IsShown || IsMinimized);
        UpdateInput();
        // Ve skrytém prvku se rozměry nepočítají, platí až po rozvržení.
        if (IsShown && Host is not null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FitDisplay);
    }

    private protected override void OnLeaving()
    {
        if (_isFullScreen) ToggleFullScreen();
        SetInput(false);
        Picture.ForgetButtons();
    }

    private void OnSourceChanged(object sender, SourceChangedEventArgs e)
    {
        _source?.RemoveHook(OnMessage);
        _source = e.NewSource as HwndSource;
        _source?.AddHook(OnMessage);
    }

    // Velikost vzdálené plochy

    private void OnPictureResized(object sender, SizeChangedEventArgs e)
    {
        Notice.MaxWidth = Math.Clamp(e.NewSize.Width / 3, 180, 420);
        FitDisplay();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // Obraz se přeměří až po téhle zprávě.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FitDisplay);
    }

    /// <summary>Plocha vzdálených Windows má tolik pixelů, kolik jich obraz zabírá na monitoru. Mac se tím neřídí.</summary>
    private void FitDisplay()
    {
        if (!IsShown || IsBeingResized) return;
        var dpi = VisualTreeHelper.GetDpi(Picture);
        _controller.SetDisplay(new(
            new((int)Math.Round(Picture.ActualWidth * dpi.DpiScaleX), (int)Math.Round(Picture.ActualHeight * dpi.DpiScaleY)),
            (int)Math.Round(dpi.DpiScaleX * 100)));
    }

    // Lišta

    /// <summary>Provede volbu z lišty a vrátí klávesnici vzdálenému počítači.</summary>
    private void Do(Action action)
    {
        action();
        // Až se nabídka zavře; ta by si jinak fokus vzala zpátky.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FocusWhenActive(Picture));
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private void OnFit(object sender, RoutedEventArgs e) => Do(() => Picture.SetZoom(ZoomMode.Fit));
    private void OnActualSize(object sender, RoutedEventArgs e) => Do(() => Picture.SetZoom(ZoomMode.ActualSize));
    private void OnFullScreen(object sender, RoutedEventArgs e) => Do(ToggleFullScreen);

    private void ShowZoom()
    {
        FitButton.IsChecked = Picture.ZoomMode == ZoomMode.Fit;
        ActualSizeButton.IsChecked = Picture.ZoomMode == ZoomMode.ActualSize;
    }

    private void BuildShortcutMenu(ProfileKind kind)
    {
        foreach (var (title, keys, usages) in kind == ProfileKind.Windows ? WindowsShortcuts : MacShortcuts)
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
        // Mezi počítači s Windows je každá klávesa sama za sebe.
        if (kind == ProfileKind.Windows) return;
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
            App.Current.Remember(HostWindow, Profile.Id, mapping);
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
        if (Host is not { } host) return;
        _isFullScreen = !_isFullScreen;
        host.SetFullScreen(this, _isFullScreen);
        if (_isFullScreen)
        {
            Grid.SetRow(Toolbar, 1);
            Toolbar.VerticalAlignment = VerticalAlignment.Top;
            Toolbar.Visibility = Visibility.Collapsed;
            _toolbarTimer.Start();
            Notice.Show("Zpátky do okna se vrátíš Ctrl+Alt+Enter. Lištu ukáže ukazatel podržený u horního okraje, nebo Ctrl+Alt+Home.");
        }
        else
        {
            _toolbarTimer.Stop();
            Grid.SetRow(Toolbar, 0);
            Toolbar.VerticalAlignment = VerticalAlignment.Stretch;
            Toolbar.Visibility = Visibility.Visible;
            Notice.Hide();
        }
        FullScreenButton.Content = _isFullScreen ? "\uE73F" : "\uE740";
        var name = _isFullScreen ? "Zpátky do okna" : "Celá obrazovka";
        FullScreenButton.ToolTip = name + " (Ctrl+Alt+Enter)";
        AutomationProperties.SetName(FullScreenButton, name);
    }

    private void UpdateFullScreenToolbar()
    {
        if (Toolbar.IsVisible)
        {
            _ticksAtTop = 0;
            if (!Toolbar.IsMouseOver && !Toolbar.IsKeyboardFocusWithin) Toolbar.Visibility = Visibility.Collapsed;
        }
        // Nahoře má vzdálený počítač vlastní nabídky, proto až když tam ukazatel zůstane.
        else if (!Picture.IsPointerAtTop) _ticksAtTop = 0;
        else if (++_ticksAtTop >= 3) Toolbar.Visibility = Visibility.Visible;
    }

    private protected override void FocusToolbar()
    {
        Toolbar.Visibility = Visibility.Visible;
        Toolbar.UpdateLayout();
        Toolbar.MoveFocus(new(FocusNavigationDirection.First));
    }

    // Klávesnice a fokus

    /// <summary>Klávesnice patří vzdálenému počítači, jen dokud má fokus živý obraz, který je vidět v aktivním okně.</summary>
    private void UpdateInput() => SetInput(IsInFront && !_isLocked && !App.Current.Lock.IsLocked && Picture.IsKeyboardFocused && _controller.State is SessionState.Connected);

    private void SetInput(bool active)
    {
        if (_hasInput == active) return;
        _hasInput = active;
        App.Current.ResetKeys();
        if (active)
        {
            _controller.SetActive(true, KeyboardHook.HeldKeys());
            if (!_hook.Install(_source?.Handle ?? 0)) Notice.Show("Windows nedovolily převzít klávesnici. Myš funguje dál.");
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
        var result = _controller.HandleKey(key);
        switch (result.Command)
        {
            case LocalCommand.ToggleFullScreen: Dispatcher.BeginInvoke(ToggleFullScreen); break;
            // Jediná cesta z obrazu pryč bez myši; Tab i klávesa Windows patří druhé straně.
            case LocalCommand.FocusToolbar: Dispatcher.BeginInvoke(FocusToolbar); break;
        }
        return result.Swallow;
    }

    internal override void PreviewKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Enter && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            if (!e.IsRepeat) ToggleFullScreen();
            e.Handled = true;
        }
        else if (_hasInput && KeyInterop.VirtualKeyFromKey(key) is var virtualKey and not 0 && virtualKey != _hook.LastPassed)
        {
            // Klávesa háček minula: Windows ho tiše odpojí, když někdy odpoví pozdě. Mohlo mu utéct i uvolnění Ctrl, takže se
            // na druhé straně všechno pustí a začne se znovu tím, co se opravdu drží.
            SetInput(false);
            UpdateInput();
            e.Handled = true;
        }
    }

    internal override void HandleKey(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !Picture.IsLive) return;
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
