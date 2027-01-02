using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Views;

/// <summary>Co mají společné plocha, terminál a soubory: jedno připojení, jeho stav, otázky a sdělení.</summary>
/// <remarks>
/// Připojení patří tomuhle prvku, ne oknu. Kde je zrovna vidět, určuje hostitel (<see cref="IConnectionHost"/>), a přesun mezi nimi ani
/// zmizení z obrazovky relaci nepřeruší. Skončí jen přes <see cref="End"/>.
/// </remarks>
public abstract class ConnectionContent : UserControl
{
    private StatusCard _card = null!;
    private NoticeBar _notice = null!;
    private Button _save = null!;
    /// <summary>„Server se neověřuje“.</summary>
    private UIElement _unchecked = null!;
    /// <summary>Do vlastního okna a zpátky.</summary>
    private Button _place = null!;
    /// <summary>Obraz, terminál nebo soubory.</summary>
    private UIElement _output = null!;
    private IRemoteConnection _connection = null!;
    private bool _hasConnected;
    /// <summary>Co mělo klávesnici dostat naposled.</summary>
    private UIElement? _lastFocus;
    /// <summary>Co má dostat fokus, až uživatel do okna přejde.</summary>
    private UIElement? _pendingFocus;

    private protected ConnectionContent()
    {
        UseLayoutRounding = true;
        Visibility = Visibility.Collapsed;
        AccessKeyManager.AddAccessKeyPressedHandler(this, OnAccessKey);
    }

    /// <summary>Potomek volá na konci konstruktoru, až má všechny prvky.</summary>
    private protected void Start(ConnectionProfile profile, StatusCard card, NoticeBar notice, Button save, Button place, UIElement uncheckedMark, UIElement output)
    {
        (_card, _notice, _save, _place, _unchecked, _output) = (card, notice, save, place, uncheckedMark, output);
        save.Click += (_, _) => Save();
        place.Click += (_, _) => ChangePlace();
        card.RetryRequested += Connect;
        card.CloseRequested += Close;
        card.FocusRequested += FocusWhenActive;
        Use(profile);
    }

    private protected abstract TabKind Kind { get; }
    internal TabId Id => new(Profile.Id, Kind);
    internal ConnectionProfile Profile => _connection.Profile;
    internal LoginBroker Login => _connection.Login;
    internal bool IsBusy => _connection.IsBusy;
    internal TabStatus Status => _connection.Status();
    /// <summary>Zavření by tu něco odpojilo.</summary>
    internal bool IsRunning => _connection.IsRunning();
    /// <summary>Konec aplikace by tu přerušil práci.</summary>
    internal virtual bool HasWork => IsBusy;

    /// <summary>Název do titulku okna. Část z něj může volit druhá strana.</summary>
    internal string Title { get; private set; } = "";
    /// <summary>Změnil se <see cref="Title"/>, <see cref="Status"/> nebo <see cref="Profile"/>.</summary>
    internal event Action? Changed;

    private protected void SetTitle(string title)
    {
        if (Title == title) return;
        Title = title;
        Changed?.Invoke();
    }

    private protected void TellChanged() => Changed?.Invoke();

    // Připojení

    /// <summary>Vyrobí připojení a napojí na něj obsah.</summary>
    private protected abstract IRemoteConnection Open(ConnectionProfile profile);

    private void Use(ConnectionProfile profile)
    {
        _connection = Open(profile);
        _connection.StateChanged += OnStateChanged;
        _connection.Notice += OnNotice;
        _connection.Login.PendingChanged += OnPendingChanged;
        SetTitle(profile.DisplayName);
        _unchecked.Visibility = profile.SkipsServerCheck ? Visibility.Visible : Visibility.Collapsed;
        ShowState();
        Changed?.Invoke();
    }

    private void Release()
    {
        _connection.StateChanged -= OnStateChanged;
        _connection.Notice -= OnNotice;
        _connection.Login.PendingChanged -= OnPendingChanged;
        App.Current.Close(_connection);
    }

    /// <summary>Připojí se podle současné podoby profilu; mohl se mezitím upravit.</summary>
    internal virtual void Connect()
    {
        if (IsBusy) return;
        // Přesun v seznamu nebo jiná ikona nejsou důvod otevřené připojení vyměnit.
        if (App.Current.Find(Profile.Id) is { } latest && (!latest.ConnectsLike(Profile) || Login.IsTemporary))
        {
            if (latest.Kind != Profile.Kind)
            {
                App.Current.Open(latest);
                return;
            }
            Release();
            Use(latest);
        }
        _connection.Connect();
    }

    /// <summary>Zavření by přerušilo přenos souborů.</summary>
    internal virtual bool AsksToClose => false;

    /// <summary>Zavřít se smí; když <see cref="AsksToClose"/>, zeptá se.</summary>
    internal virtual bool MayClose() => true;

    private protected void Close() => App.Current.Close(this);

    private protected bool HasEnded { get; private set; }

    /// <summary>Konec připojení i obsahu. Volá ho jen <see cref="App.End"/>.</summary>
    internal virtual void End()
    {
        HasEnded = true;
        _notice.Hide();
        _card.Clear();
        Release();
    }

    private protected virtual void OnStateChanged(SessionState state)
    {
        ShowState();
        Changed?.Invoke();
    }

    private void OnPendingChanged()
    {
        ShowState();
        Changed?.Invoke();
        App.Current.TellSessionsChanged();
    }

    private protected virtual void ShowState()
    {
        _hasConnected |= _connection.State is SessionState.Connected;
        _save.Visibility = Login.IsTemporary && _hasConnected && App.Current.Find(Profile.Id) is null ? Visibility.Visible : Visibility.Collapsed;
        _card.Show(_connection);
    }

    /// <summary>Přidá rychlé připojení do seznamu. Relace běží dál a heslo se neuloží ani teď.</summary>
    private void Save()
    {
        if (new ProfileEditor(Profile, isNew: true) { Owner = HostWindow }.ShowDialog() == true)
        {
            ShowState();
            _notice.Show("Připojení je v seznamu. Heslo zadáš při dalším připojení.");
        }
        // Až si fokus vezme tlačítko, které okno otevřelo.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (_connection.State is SessionState.Connected) FocusWhenActive(_output); });
    }

    // Sdělení

    private void OnNotice(SessionNotice notice)
    {
        if (notice.Text() is { Length: > 0 } text) _notice.Show(text);
        // Heslo je zadané, takže sdělení, že na něj Mac čeká, už neplatí.
        else if (notice.Kind == NoticeKind.SecureInputOff) _notice.Hide(new SessionNotice(NoticeKind.SecureInputOn).Text());
    }

    // Kde je obsah vidět

    /// <summary>Jaké vlastní okno dostane poprvé.</summary>
    internal abstract Size UsualSize { get; }
    internal abstract Size SmallestSize { get; }

    /// <summary>Null během přesunu a po konci.</summary>
    internal IConnectionHost? Host { get; private set; }
    /// <summary>Okno pro dialogy. Mimo hostitele se obsah na nic ptát nemůže.</summary>
    private protected Window HostWindow => Host!.Window;

    /// <summary>Hostitel si obsah vložil do okna. Hned je vidět: otevírá a přesouvá se jen to, co uživatel chce mít před sebou.</summary>
    internal void Enter(IConnectionHost host)
    {
        Host = host;
        host.Window.Activated += OnWindowActivated;
        host.Window.Deactivated += OnWindowDeactivated;
        host.Window.StateChanged += OnWindowStateChanged;
        ShowPlace();
        if (IsShown) OnPlaced(); else IsShown = true;
    }

    private void ShowPlace()
    {
        var isInWindow = Host is ConnectionWindow;
        var title = isInWindow ? "Vrátit do záložky" : "Do vlastního okna";
        _place.Content = isInWindow ? Glyphs.ToTab : Glyphs.ToWindow;
        _place.ToolTip = title;
        AutomationProperties.SetName(_place, title);
    }

    private void ChangePlace()
    {
        if (Host is ConnectionWindow) App.Current.MoveToTab(this); else App.Current.MoveToWindow(this);
    }

    /// <summary>Uživatel zrovna táhne šířku panelu vedle. Vzdálená plocha se přizpůsobí až výsledné velikosti.</summary>
    internal bool IsBeingResized
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (!value) OnPlaced();
        }
    }

    /// <summary>Klávesa patří druhé straně: živému obrazu, nebo terminálu. Ten klávesy jen ohlašuje, fokus WPF při psaní nemá.</summary>
    internal static bool IsRemoteKey(KeyEventArgs e) => e.OriginalSource is WebView2 || Keyboard.FocusedElement is PictureView { IsLive: true } or WebView2;

    /// <summary>Uživatel psal do relace, které vypadlo spojení, a než si toho všimne, píše dál. Lišta obsahu k tomu nepatří.</summary>
    internal bool IsInterrupted => Kind == TabKind.Session && Status == TabStatus.Reconnecting && (_card.IsKeyboardFocusWithin || _output.IsKeyboardFocusWithin);

    /// <summary>Hostitel obsah z okna hned vyjme. Stisknuté klávesy a tlačítka se pustí, relace běží dál.</summary>
    internal void Leave()
    {
        if (Host is not { } host) return;
        OnLeaving();
        LoseFocus();
        host.Window.Activated -= OnWindowActivated;
        host.Window.Deactivated -= OnWindowDeactivated;
        host.Window.StateChanged -= OnWindowStateChanged;
        Host = null;
        OnPlaced();
    }

    /// <summary>Jestli je v okně vidět právě tenhle obsah. Skrytý běží dál, ale nekreslí a nedostane klávesy, myš ani schránku.</summary>
    internal bool IsShown
    {
        get;
        set
        {
            if (field == value) return;
            if (!value)
            {
                OnLeaving();
                LoseFocus();
            }
            field = value;
            Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            OnPlaced();
        }
    }

    /// <summary>Obsah je vidět v okně, se kterým uživatel pracuje.</summary>
    private protected bool IsInFront => IsShown && Host is { Window.IsActive: true };
    /// <summary>Okno je schované v hlavním panelu.</summary>
    private protected bool IsMinimized => Host is { Window.WindowState: WindowState.Minimized };

    /// <summary>Obsah za chvíli zmizí: skryje se, nebo se přesune. Ještě je na svém místě.</summary>
    private protected virtual void OnLeaving() { }

    /// <summary>Změnil se hostitel, <see cref="IsShown"/>, <see cref="IsInFront"/> nebo <see cref="IsMinimized"/>.</summary>
    private protected virtual void OnPlaced() { }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (IsShown)
        {
            if (_pendingFocus is { IsVisible: true, IsEnabled: true } target && !IsFocusElsewhere) GiveFocus(target);
            _pendingFocus = null;
        }
        OnPlaced();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => OnPlaced();
    private void OnWindowStateChanged(object? sender, EventArgs e) => OnPlaced();

    // Fokus

    /// <summary>Obsah má klávesnici.</summary>
    internal virtual bool HasKeyboard => IsKeyboardFocusWithin;

    /// <summary>V okně se seznamem nesmí relace, která se právě připojila, vzít klávesnici hledání nebo stromu.</summary>
    private bool IsFocusElsewhere =>
        FocusManager.GetFocusedElement(HostWindow) is UIElement { IsVisible: true } other && other != HostWindow && !IsAncestorOf(other);

    /// <summary>`Focus()` v okně na pozadí by ho vytáhl dopředu a uživatel by dopsal do jiného počítače, než chtěl.</summary>
    private protected void FocusWhenActive(UIElement element)
    {
        _lastFocus = element;
        var isAllowed = IsInFront && !IsFocusElsewhere;
        _pendingFocus = isAllowed ? null : element;
        if (isAllowed) GiveFocus(element);
    }

    /// <summary>Uživatel přešel na tenhle obsah, takže dostane klávesnici, ať ji teď má kdokoli v okně.</summary>
    internal void TakeFocus()
    {
        var target = _lastFocus is { IsVisible: true, IsEnabled: true } last ? last : _card.IsVisible ? _card : _output;
        _pendingFocus = IsInFront ? null : target;
        if (IsInFront) GiveFocus(target);
    }

    private protected virtual void GiveFocus(UIElement element) => element.Focus();

    /// <summary>Ve skrytém nebo přesouvaném terminálu by fokus Windows zůstal a psalo by se do něj dál.</summary>
    private void LoseFocus()
    {
        if (IsKeyboardFocusWithin) Keyboard.ClearFocus();
        // O klávesnici terminálu WPF neví, takže by ji vymazání fokusu nechalo, kde je. Okno je aktivní, jinak by ji terminál neměl.
        if (HasKeyboard) HostWindow.Focus();
    }

    /// <summary>Klávesnice přejde z obsahu na jeho lištu.</summary>
    private protected virtual void FocusToolbar() { }

    /// <summary>Enter, Esc a přístupové klávesy obsahu platí, jen když má klávesnici on. Ve stromu připojení znamenají něco jiného.</summary>
    private void OnAccessKey(object sender, AccessKeyPressedEventArgs e)
    {
        if (e.Handled || e.Scope is not null || Host is null or ConnectionWindow) return;
        e.Scope = this;
        e.Handled = true;
    }

    // Klávesy, které dostal obsah, nebo samo vlastní okno.

    internal virtual void PreviewKey(KeyEventArgs e) { }
    internal virtual void HandleKey(KeyEventArgs e) { }

    protected sealed override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        // Živý obraz a terminál mají tuhle zkratku vlastní.
        if (!e.Handled && IsInterrupted && (e.Key == Key.System ? e.SystemKey : e.Key) == Key.Home && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            FocusToolbar();
            e.Handled = true;
        }
        if (!e.Handled) PreviewKey(e);
        // Tabulátor a šipky by z karty přešly na „Odpojit“ a další mezerník by relaci zavřel.
        if (!e.Handled && IsInterrupted && (_card.IsKeyboardFocused || _output.IsKeyboardFocused) && !IsRemoteKey(e) && !IsSystemKey(e)) e.Handled = true;
    }

    /// <summary>Klávesa patří Windows: Alt+F4, Alt+mezerník, hlasitost a přehrávání.</summary>
    private static bool IsSystemKey(KeyEventArgs e) => e is { Key: Key.System, SystemKey: Key.F4 or Key.Space } or { Key: >= Key.BrowserBack and <= Key.LaunchApplication2 };

    protected sealed override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled) HandleKey(e);
    }
}
