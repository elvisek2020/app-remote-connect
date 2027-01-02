using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;

namespace RemoteApps.Win.Views;

/// <summary>Kde je obsah připojení vidět: vlastní okno, nebo hlavní okno se záložkami.</summary>
/// <remarks>Obsah, který zrovna není vidět, v okně zůstává (<see cref="ConnectionContent.IsShown"/> ho jen skryje), jinak by nezačal terminál.</remarks>
internal interface IConnectionHost
{
    /// <summary>Okno, ke kterému patří dialogy, klávesnice a fokus. Musí to být <see cref="HostWindow"/>.</summary>
    HostWindow Window { get; }

    /// <summary>Vloží obsah do okna a zavolá <see cref="ConnectionContent.Enter"/>.</summary>
    void Take(ConnectionContent content);

    /// <summary>Zavolá <see cref="ConnectionContent.Leave"/> a obsah z okna vyjme. Relace běží dál.</summary>
    void Release(ConnectionContent content);

    /// <summary>Ukáže obsah uživateli: okno do popředí, i minimalizované, a v něm tuhle záložku.</summary>
    void Reveal(ConnectionContent content);

    /// <summary>Nechá na celé obrazovce jen tenhle obsah, nebo okno vrátí.</summary>
    void SetFullScreen(ConnectionContent content, bool isOn);
}

/// <summary>Vlastní okno jednoho připojení. Má jen rám, všechno ostatní je v obsahu. Zavřením okna připojení skončí.</summary>
internal sealed class ConnectionWindow : HostWindow, IConnectionHost
{
    private readonly FullScreen _fullScreen;
    /// <summary>Null, když se obsah přestěhoval nebo skončil a okno se jen zavře.</summary>
    private ConnectionContent? _content;
    private bool _isGone;

    public ConnectionWindow()
    {
        UseLayoutRounding = true;
        _fullScreen = new(this);
    }

    HostWindow IConnectionHost.Window => this;

    public void Take(ConnectionContent content)
    {
        _content = content;
        (Width, Height) = (content.UsualSize.Width, content.UsualSize.Height);
        (MinWidth, MinHeight) = (content.SmallestSize.Width, content.SmallestSize.Height);
        content.Changed += ShowTitle;
        ShowTitle();
        Content = content;
        content.Enter(this);
    }

    public void Release(ConnectionContent content)
    {
        content.Leave();
        content.Changed -= ShowTitle;
        Content = _content = null;
    }

    public void Reveal(ConnectionContent content)
    {
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    public void SetFullScreen(ConnectionContent content, bool isOn)
    {
        if (!_isGone) _fullScreen.Set(isOn);
    }

    private void ShowTitle() => Title = _content!.Title;

    protected override bool AsksToClose => _content?.AsksToClose == true;
    protected override bool ConfirmsClosing() => _content!.MayClose();

    protected override void OnGone()
    {
        _isGone = true;
        if (_content is { } content) App.Current.End(content);
    }

    // Dokud nemá klávesnici nic v obsahu, dostane klávesy jen okno.

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.OriginalSource == this) _content?.PreviewKey(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.OriginalSource == this) _content?.HandleKey(e);
    }

    /// <summary>Přečte změnu čtečka obrazovky; samotné LiveSetting ve WPF nestačí. Co není vidět, to mlčí.</summary>
    internal static void Announce(UIElement element)
    {
        if (element.IsVisible) UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
