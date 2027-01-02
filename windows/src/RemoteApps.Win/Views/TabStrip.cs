using System.ComponentModel;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Řada záložek. Čtečka obrazovky ji zná jako záložky, ne jako seznam.</summary>
public sealed class TabStrip : ListBox
{
    protected override AutomationPeer OnCreateAutomationPeer() => new StripPeer(this);

    private sealed class StripPeer(TabStrip owner) : ListBoxAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tab;
        protected override AutomationOrientation GetOrientationCore() => AutomationOrientation.Horizontal;
        protected override ItemAutomationPeer CreateItemAutomationPeer(object item) => new TabPeer(item, this);
    }

    private sealed class TabPeer(object item, StripPeer strip) : ListBoxItemAutomationPeer(item, strip)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;
        protected override string GetClassNameCore() => "TabItem";
    }
}

/// <summary>Co je na jedné záložce. Přehled nemá <paramref name="id"/> a nejde zavřít.</summary>
public sealed class TabHead(TabId? id) : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs Everything = new(null);

    public event PropertyChangedEventHandler? PropertyChanged;

    public TabId? Id => id;
    public string Title { get; private set; } = "Přehled";
    /// <summary>Připojení, podle kterého má záložka ikonu a barvu.</summary>
    public ConnectionProfile? Profile { get; private set; }
    /// <summary>Ikona místo ikony připojení.</summary>
    public string? Glyph => id switch { null => Glyphs.Overview, { Kind: TabKind.Files } => Glyphs.Folder, _ => null };
    public TabStatus? Status { get; private set; }
    public string Tip { get; private set; } = "Obsah vybrané složky";
    public string CloseTitle => $"Zavřít záložku {Title}";
    public bool CanClose => id is not null;

    /// <param name="content">Obsah záložky.</param>
    /// <param name="profile">Připojení, jak je teď v seznamu; od otevření se mohlo přejmenovat.</param>
    internal void Show(ConnectionContent content, ConnectionProfile profile)
    {
        var title = id?.Kind == TabKind.Files ? $"Soubory: {profile.DisplayName}" : profile.DisplayName;
        // Název z druhé strany může být dlouhý, takže je jen tady.
        var tip = string.Join('\n', new[] { title, content.Title == title ? "" : content.Title, profile.Address, content.Status.Title() }.Where(line => line.Length > 0));
        if ((Title, Profile, Status, Tip) == (title, profile, content.Status, tip)) return;
        (Title, Profile, Status, Tip) = (title, profile, content.Status, tip);
        PropertyChanged?.Invoke(this, Everything);
    }

    /// <summary>Tohle přečte čtečka obrazovky.</summary>
    public override string ToString() => Status is { } status ? $"{Title}, {status.Title()}" : Title;
}
