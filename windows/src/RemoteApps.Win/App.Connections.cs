using System.Windows;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;
using RemoteApps.Win.Views;

namespace RemoteApps.Win;

/// <summary>Otevřená připojení. Patří aplikaci, ne oknům: kde je které vidět, určuje jen <see cref="Tabs"/> a hostitel obsahu.</summary>
public partial class App
{
    private readonly Dictionary<TabId, ConnectionContent> _contents = [];

    /// <summary>Kde je co otevřené. Mění ho jen metody tady; výběr a pořadí záložek i hlavní okno.</summary>
    internal SessionTabs Tabs { get; } = new();

    /// <summary>Hlavní okno se záložkami. Bez něj se všechno otevírá ve vlastním okně.</summary>
    internal IConnectionHost? TabHost { get; set; }

    /// <summary>Otevřený obsah, nebo null.</summary>
    internal ConnectionContent? Content(TabId id) => _contents.GetValueOrDefault(id);

    /// <summary>Kolik práce by skončilo s aplikací: otevřené relace a soubory, které se ještě přenášejí.</summary>
    internal int RunningSessions => _contents.Values.Count(content => content.HasWork);

    /// <summary>Před restartem kvůli aktualizaci se zeptá, když by něco odpojil.</summary>
    internal bool ConfirmsRestart(Window owner)
    {
        var running = Contents(_ => true).Where(content => content.IsRunning || content.HasWork).ToList();
        if (running.Count == 0) return true;
        var question = new ConfirmWindow($"Odpojit {running.DistinctBy(content => content.Profile.Id).Count()} připojení?",
            $"RemoteApps se zavře se všemi okny a nová verze je sama znovu nepřipojí.{FilesContent.UnfinishedIn(running)}", "Odpojit a aktualizovat") { Owner = owner };
        return question.ShowDialog() == true;
    }

    /// <summary>Stav připojení, i když má otevřené jen soubory. Null, když nemá otevřené nic.</summary>
    internal TabStatus? StatusOf(Guid id) => TabStatuses.Of(Content(new(id, TabKind.Session))?.Status, Content(new(id, TabKind.Files))?.Status);

    /// <summary>U tohohle připojení se ještě přenášejí soubory.</summary>
    internal bool IsTransferring(Guid id) => Content(new(id, TabKind.Files))?.HasWork == true;

    /// <summary>Všechno, co patří k připojením, na která se hodí podmínka, a tedy si pamatuje jejich přihlášení.</summary>
    private ConnectionContent[] Contents(Func<ConnectionProfile, bool> isWanted) => [.. _contents.Values.Where(content => isWanted(content.Profile))];

    // Otevření

    /// <summary>Otevře připojení, nebo ukáže to, které už běží. Odkaz žádnou relaci nemá, ten otevře prohlížeč.</summary>
    /// <param name="profile">Uložené připojení, nebo rychlé, které v seznamu není.</param>
    internal void Open(ConnectionProfile profile)
    {
        if (Lock.IsLocked) return;
        if (profile.Kind == ProfileKind.Web)
        {
            if (WebLink.Parse(profile.Url) is not { } link || !Browser.Open(link))
                MessageBox.Show($"Odkaz se nepodařilo otevřít v prohlížeči:\n{profile.Url}", profile.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var old = Content(new(profile.Id, TabKind.Session));
        // Import mohl změnit druh připojení a obsah umí jen ten svůj. Běžící relaci ale nezavře.
        if (old is not null && (old.Profile.Kind == profile.Kind || old.IsBusy))
        {
            ShowAndConnect(old);
            return;
        }
        var opened = Add(profile.Kind == ProfileKind.Ssh ? new TerminalContent(profile) : new SessionContent(profile));
        // Až po otevření nového: zavřením posledního okna by skončila aplikace.
        if (old is not null) Close(old, asks: false);
        ShowAndConnect(opened);
    }

    /// <summary>Otevře soubory na serveru SSH, nebo ukáže ty, které už otevřené jsou.</summary>
    internal void OpenFiles(ConnectionProfile profile)
    {
        if (Lock.IsLocked || profile.Kind != ProfileKind.Ssh) return;
        ShowAndConnect(Content(new(profile.Id, TabKind.Files)) ?? Add(new FilesContent(profile)));
    }

    private ConnectionContent Add(ConnectionContent content)
    {
        _contents[content.Id] = content;
        // Nastavení platí jen pro nově otevřené. Náhrada za jiný druh připojení zůstane tam, kde byl ten starý.
        var place = Tabs.PlaceOf(content.Id) ?? (TabHost is null || Settings.OpensInWindow ? TabPlace.Window : TabPlace.Tab);
        Put(content, place);
        Tabs.Open(content.Id, place);
        return content;
    }

    /// <summary>Vloží obsah do hlavního okna, nebo do nového vlastního.</summary>
    private void Put(ConnectionContent content, TabPlace place)
    {
        if (place == TabPlace.Tab && TabHost is { } tabs)
        {
            tabs.Take(content);
            return;
        }
        var window = new ConnectionWindow();
        window.Take(content);
        window.Show();
    }

    private static void ShowAndConnect(ConnectionContent content)
    {
        content.Host?.Reveal(content);
        content.Connect();
    }

    // Přesun. Relace o něm neví.

    /// <summary>Přesune záložku do vlastního okna.</summary>
    internal void MoveToWindow(ConnectionContent content)
    {
        if (Tabs.PlaceOf(content.Id) != TabPlace.Tab) return;
        Move(content, TabPlace.Window);
        Tabs.Detach(content.Id);
        content.TakeFocus();
    }

    /// <summary>Vrátí obsah z vlastního okna do záložek.</summary>
    internal void MoveToTab(ConnectionContent content)
    {
        if (Tabs.PlaceOf(content.Id) != TabPlace.Window) return;
        // Hlavní okno mohl uživatel mezitím zavřít.
        if (TabHost is null) ShowLibrary();
        if (TabHost is not { } tabs) return;
        Move(content, TabPlace.Tab);
        Tabs.Attach(content.Id);
        tabs.Reveal(content);
        content.TakeFocus();
    }

    private void Move(ConnectionContent content, TabPlace place)
    {
        var old = content.Host;
        old?.Release(content);
        Put(content, place);
        // Zase až teď, kdy je otevřené další okno.
        (old as ConnectionWindow)?.Close();
    }

    // Konec

    /// <summary>Odpojí a zavře záložku nebo vlastní okno.</summary>
    /// <param name="asks">Na rozdělanou práci se zeptá. False, když už uživatel souhlasil jinde.</param>
    internal void Close(ConnectionContent content, bool asks = true)
    {
        if (asks && !content.MayClose()) return;
        // Vlastní okno nejdřív zmizí, obsah ukončí samo.
        if (content.Host is ConnectionWindow window) window.CloseWithoutAsking(); else End(content);
    }

    /// <summary>Ukončí obsah, jehož okno zaniklo nebo jehož záložka se zavírá. Na nic se neptá.</summary>
    internal void End(ConnectionContent content)
    {
        content.Host?.Release(content);
        content.End();
        // Jinak už je na jeho místě náhrada.
        if (Content(content.Id) == content)
        {
            _contents.Remove(content.Id);
            Tabs.Close(content.Id);
        }
        SessionsChanged?.Invoke();
    }

    /// <summary>Hlavní okno zaniklo a s ním všechny záložky. Vlastní okna běží dál.</summary>
    internal void EndTabs()
    {
        foreach (var content in Tabs.CloseTabs().Select(Content).OfType<ConnectionContent>()) End(content);
    }
}
