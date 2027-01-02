using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using RemoteApps.Kit;
using RemoteApps.Win.Terminal;

namespace RemoteApps.Win.Views;

/// <summary>Terminál přes SSH.</summary>
public partial class TerminalContent : ConnectionContent
{
    /// <summary>Terminál zakrytý kartou se jen odsune z okna: WebView2 ve skrytém prvku nemusí začít a terminál by neznal svou velikost.</summary>
    private static readonly Thickness Aside = new(0, 5_000, 0, -5_000);

    private TerminalController _controller = null!;
    /// <summary>Na obrazovce je výstup z tohoto nebo minulého připojení, takže má zůstat vidět i po odpojení.</summary>
    private bool _hasOutput;

    internal TerminalContent(ConnectionProfile profile)
    {
        InitializeComponent();
        var settings = App.Current.Settings;
        Terminal.TextSize = settings.TerminalTextSize;
        Terminal.ScreenReaderMode = settings.ReadsTerminalAloud;
        ReadAloudButton.IsChecked = settings.ReadsTerminalAloud;
        Terminal.Consumed += count => _controller.Acknowledge(count);
        Terminal.Input += data => _controller.Send(data);
        Terminal.TerminalSizeChanged += size => _controller.Resize(size);
        Terminal.TitleChanged += title => _controller.SetTitle(title);
        Terminal.Bell += SystemSounds.Beep.Play;
        Terminal.TextSizeChanged += RememberTextSize;
        Terminal.CopyRequested += Copy;
        Terminal.PasteRequested += Paste;
        Terminal.LinkRequested += OpenLink;
        Terminal.LeaveRequested += FocusToolbar;
        Terminal.Failed += OnTerminalFailed;
        Terminal.Restarted += () => { if (!Toolbar.IsKeyboardFocusWithin) ReturnFocus(); };
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        FollowTheme();
        ShowTextSize();
        Start(profile, Card, Notice, SaveButton, PlaceButton, Unchecked, Terminal);
    }

    private protected override TabKind Kind => TabKind.Session;
    internal override Size UsualSize => new(980, 660);
    internal override Size SmallestSize => new(560, 400);

    // Připojení

    private protected override IRemoteConnection Open(ConnectionProfile profile)
    {
        var controller = _controller = App.Current.CreateTerminal(profile);
        controller.Resize(Terminal.TerminalSize);
        controller.TitleChanged += ShowTitle;
        controller.Attach(Terminal.Write);
        return controller;
    }

    internal override void Connect()
    {
        // Zobrazení a připojení začínají zároveň; výstup na terminál počká.
        _ = Terminal.InitializeAsync();
        base.Connect();
    }

    internal override void End()
    {
        // Statická událost by obsah držela v paměti navždy.
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        base.End();
        // Bez toho by zůstaly běžet procesy prohlížeče.
        Terminal.Dispose();
    }

    private protected override void OnStateChanged(SessionState state)
    {
        if (state is SessionState.Connected) _hasOutput = true;
        base.OnStateChanged(state);
        if (state is SessionState.Connected) FocusWhenActive(Terminal);
    }

    private protected override void ShowState()
    {
        Card.IsBesideOutput = _hasOutput;
        base.ShowState();
        PlaceCard();
        DisconnectButton.IsEnabled = IsBusy;
        ReconnectButton.IsEnabled = _controller.State is not (SessionState.Connecting or SessionState.Reconnecting);
    }

    /// <summary>Stav po odpojení je nad posledním výstupem, otázky a první připojení místo terminálu.</summary>
    private void PlaceCard()
    {
        var isShown = Card.Visibility == Visibility.Visible;
        var covers = isShown && (!_hasOutput || Login.Pending is not null);
        Grid.SetRow(Card, covers || !isShown ? 2 : 1);
        Terminal.Margin = covers ? Aside : default;
    }

    /// <summary>Bez zobrazení nemá připojení smysl: uživatel by neviděl, co v něm dělá.</summary>
    private void OnTerminalFailed(string problem)
    {
        App.Current.Close(_controller);
        Card.IsBesideOutput = _hasOutput = false;
        PlaceCard();
        Card.ShowProblem("Terminál nejde zobrazit", problem);
    }

    /// <summary>Název volí program na serveru, proto je u něj vždy i název připojení.</summary>
    private void ShowTitle() => SetTitle(_controller.Title is { } title ? $"{title} – {Profile.DisplayName}" : Profile.DisplayName);

    internal override bool HasKeyboard => base.HasKeyboard || Terminal.HasKeyboard;

    private protected override void GiveFocus(UIElement element)
    {
        if (element == Terminal) Terminal.FocusTerminal(); else base.GiveFocus(element);
    }

    // Lišta

    private void OnDisconnect(object sender, RoutedEventArgs e) => App.Current.Close(_controller);

    private void OnReconnect(object sender, RoutedEventArgs e)
    {
        if (IsBusy) App.Current.Close(_controller);
        Connect();
    }

    private void OnFiles(object sender, RoutedEventArgs e) => App.Current.OpenFiles(App.Current.Find(Profile.Id) ?? Profile);

    private void OnClear(object sender, RoutedEventArgs e)
    {
        Terminal.Clear();
        ReturnFocus();
    }

    private void OnSmaller(object sender, RoutedEventArgs e) => ChangeTextSize(-1);
    private void OnLarger(object sender, RoutedEventArgs e) => ChangeTextSize(1);

    private void ChangeTextSize(double change)
    {
        Terminal.TextSize += change;
        RememberTextSize(Terminal.TextSize);
    }

    private void RememberTextSize(double size)
    {
        App.Current.Settings = App.Current.Settings with { TerminalTextSize = size };
        ShowTextSize();
    }

    private void ShowTextSize()
    {
        SmallerButton.IsEnabled = Terminal.TextSize > TerminalView.SmallestTextSize;
        LargerButton.IsEnabled = Terminal.TextSize < TerminalView.LargestTextSize;
    }

    private void OnReadAloud(object sender, RoutedEventArgs e)
    {
        Terminal.ScreenReaderMode = ReadAloudButton.IsChecked == true;
        App.Current.Settings = App.Current.Settings with { ReadsTerminalAloud = Terminal.ScreenReaderMode };
        ReturnFocus();
    }

    private void ReturnFocus()
    {
        if (_controller.State is SessionState.Connected) FocusWhenActive(Terminal);
    }

    private protected override void FocusToolbar() => Toolbar.MoveFocus(new(FocusNavigationDirection.First));

    internal override void HandleKey(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !Toolbar.IsKeyboardFocusWithin) return;
        ReturnFocus();
        e.Handled = true;
    }

    // Vzhled

    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => FollowTheme();

    private void FollowTheme() => Terminal.SetTheme(Platform.Theme.IsDark);

    // Schránka a odkazy. O obojí si může říct i program na serveru, číst schránku ale nesmí. Terminál ve skryté záložce nebo v okně
    // na pozadí a zamčená aplikace nedělají nic z toho.

    private bool IsReachable => IsInFront && !App.Current.Lock.IsLocked;

    private void Copy(string text)
    {
        if (!IsReachable) return;
        if (!App.Current.TryCopy(text)) Notice.Show(App.ClipboardIsBusy);
    }

    private void Paste()
    {
        if (!IsReachable) return;
        if (!App.Current.TryPaste(out var text)) Notice.Show(App.ClipboardIsBusy);
        else if (text is not null) Terminal.Paste(text);
    }

    private void OpenLink(Uri link)
    {
        if (IsReachable && !Platform.Browser.Open(link)) Notice.Show("Odkaz se nepodařilo otevřít v prohlížeči.");
    }
}
