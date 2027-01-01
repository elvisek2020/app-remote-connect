using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Views;

/// <summary>Co mají společné okno s plochou, okno terminálu a okno se soubory: jedno připojení, jeho stav, otázky a sdělení.</summary>
public abstract class ConnectionWindow : Window
{
    private StatusCard _card = null!;
    private NoticeBar _notice = null!;
    private Button _save = null!;
    /// <summary>„Server se neověřuje“.</summary>
    private UIElement _unchecked = null!;
    /// <summary>Obraz, terminál nebo soubory.</summary>
    private UIElement _output = null!;
    private IRemoteConnection _connection = null!;
    private bool _hasConnected;
    /// <summary>Zavřít se má bez otázky na rozdělanou práci.</summary>
    private protected bool IsClosingForSure { get; private set; }
    /// <summary>Co má dostat fokus, až uživatel do okna přejde.</summary>
    private UIElement? _pendingFocus;

    /// <summary>Potomek volá na konci konstruktoru, až má všechny prvky.</summary>
    private protected void Start(ConnectionProfile profile, StatusCard card, NoticeBar notice, Button save, UIElement uncheckedMark, UIElement output)
    {
        (_card, _notice, _save, _unchecked, _output) = (card, notice, save, uncheckedMark, output);
        save.Click += (_, _) => Save();
        card.RetryRequested += Connect;
        card.CloseRequested += Close;
        card.FocusRequested += FocusWhenActive;
        Activated += (_, _) =>
        {
            if (_pendingFocus is { IsVisible: true, IsEnabled: true } target) GiveFocus(target);
            _pendingFocus = null;
        };
        Use(profile);
    }

    internal ConnectionProfile Profile => _connection.Profile;
    internal LoginBroker Login => _connection.Login;
    internal bool IsBusy => _connection.IsBusy;

    /// <summary>Vyrobí připojení a napojí na něj obsah okna.</summary>
    private protected abstract IRemoteConnection Open(ConnectionProfile profile);

    private void Use(ConnectionProfile profile)
    {
        _connection = Open(profile);
        _connection.StateChanged += OnStateChanged;
        _connection.Notice += OnNotice;
        _connection.Login.PendingChanged += ShowState;
        Title = profile.DisplayName;
        _unchecked.Visibility = profile.SkipsServerCheck ? Visibility.Visible : Visibility.Collapsed;
        ShowState();
    }

    private void Release()
    {
        _connection.StateChanged -= OnStateChanged;
        _connection.Notice -= OnNotice;
        _connection.Login.PendingChanged -= ShowState;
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

    /// <summary>Zavře okno, i když v něm něco běží; uživatel už s tím souhlasil jinde.</summary>
    internal void CloseWithoutAsking()
    {
        IsClosingForSure = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _notice.Hide();
        _card.Clear();
        Release();
    }

    private protected virtual void OnStateChanged(SessionState state) => ShowState();

    private protected virtual void ShowState()
    {
        _hasConnected |= _connection.State is SessionState.Connected;
        _save.Visibility = Login.IsTemporary && _hasConnected && App.Current.Find(Profile.Id) is null ? Visibility.Visible : Visibility.Collapsed;
        _card.Show(_connection);
    }

    /// <summary>Přidá rychlé připojení do seznamu. Relace běží dál a heslo se neuloží ani teď.</summary>
    private void Save()
    {
        if (new ProfileEditor(Profile, isNew: true) { Owner = this }.ShowDialog() == true)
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

    // Fokus

    /// <summary>`Focus()` v okně na pozadí by ho vytáhl dopředu a uživatel by dopsal do jiného počítače, než chtěl.</summary>
    private protected void FocusWhenActive(UIElement element)
    {
        if (IsActive) GiveFocus(element);
        _pendingFocus = IsActive ? null : element;
    }

    private protected virtual void GiveFocus(UIElement element) => element.Focus();

    /// <summary>Přečte změnu čtečka obrazovky; samotné LiveSetting ve WPF nestačí.</summary>
    internal static void Announce(UIElement element) =>
        UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
}
