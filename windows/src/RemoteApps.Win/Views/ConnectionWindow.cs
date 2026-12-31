using System.Windows;
using System.Windows.Automation.Peers;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Views;

/// <summary>Co mají společné okno s plochou a okno terminálu: jedno připojení, jeho stav, otázky a sdělení.</summary>
public abstract class ConnectionWindow : Window
{
    private StatusCard _card = null!;
    private NoticeBar _notice = null!;
    private IRemoteConnection _connection = null!;
    /// <summary>Co má dostat fokus, až uživatel do okna přejde.</summary>
    private UIElement? _pendingFocus;

    /// <summary>Potomek volá na konci konstruktoru, až má všechny prvky.</summary>
    private protected void Start(ConnectionProfile profile, StatusCard card, NoticeBar notice)
    {
        (_card, _notice) = (card, notice);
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
        if (App.Current.Find(Profile.Id) is { } latest && latest != Profile)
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

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _notice.Hide();
        _card.Clear();
        Release();
    }

    private protected virtual void OnStateChanged(SessionState state) => ShowState();

    private protected virtual void ShowState() => _card.Show(_connection);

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
