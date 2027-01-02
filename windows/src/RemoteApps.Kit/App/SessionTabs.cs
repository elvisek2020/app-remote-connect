namespace RemoteApps.Kit;

/// <summary>Co se dá u připojení otevřít: relace (plocha nebo terminál) a k terminálu soubory na serveru.</summary>
public enum TabKind { Session, Files }

/// <summary>Kde je otevřený obsah vidět.</summary>
public enum TabPlace { Tab, Window }

/// <summary>Jeden otevřený obsah.</summary>
/// <param name="Connection">Číslo připojení. Rychlé připojení má svoje taky, jen v seznamu není.</param>
public readonly record struct TabId(Guid Connection, TabKind Kind);

/// <summary>
/// Co je otevřené v záložkách hlavního okna, v jakém pořadí, co je vidět a co má vlastní okno. Nic nepřipojuje ani nezavírá, jen
/// drží pravidla, která má stejná i aplikace pro Apple. Volá se z vlákna rozhraní.
/// </summary>
public sealed class SessionTabs
{
    private readonly List<TabId> _tabs = [], _detached = [];

    /// <summary>Záložky zleva doprava. Přehled mezi nimi není, je vždycky první a nejde zavřít.</summary>
    public IReadOnlyList<TabId> Tabs => _tabs;
    /// <summary>Co je ve vlastním okně, v pořadí otevření.</summary>
    public IReadOnlyList<TabId> Detached => _detached;
    /// <summary>Záložka, která je vidět. Null je Přehled.</summary>
    public TabId? Active { get; private set; }

    /// <summary>Změnily se záložky, jejich pořadí, nebo která je vidět. Uvnitř už platí nový stav.</summary>
    public event Action? Changed;

    /// <summary>Null, když otevřené není.</summary>
    public TabPlace? PlaceOf(TabId id) => _tabs.Contains(id) ? TabPlace.Tab : _detached.Contains(id) ? TabPlace.Window : null;

    /// <summary>Na co přepnout po klepnutí na připojení ve stromu: na jeho záložku, která už je vidět, jinak na relaci, a když ta mezi
    /// záložkami není, na soubory.</summary>
    /// <returns>Null, když žádnou záložku nemá. Co je ve vlastním okně, se nepočítá.</returns>
    public TabId? TabOf(Guid connection) =>
        Active is { } active && active.Connection == connection ? active
        : new TabId?[] { new(connection, TabKind.Session), new(connection, TabKind.Files) }.FirstOrDefault(id => _tabs.Contains(id!.Value));

    /// <summary>Kolik připojení by odpojilo zavření hlavního okna. Terminál a soubory k němu jsou pro uživatele jedno.</summary>
    /// <param name="isRunning">Jestli v záložce něco běží, viz <see cref="TabStatuses.IsRunning"/>.</param>
    public int CountConnections(Func<TabId, bool> isRunning) => _tabs.Where(isRunning).Select(id => id.Connection).Distinct().Count();

    /// <summary>Otevře obsah a ukáže ho. Co už otevřené je, zůstane, kde je, i když by se nové otevíralo jinam.</summary>
    /// <returns>Kde obsah je. Okno do popředí přenese volající.</returns>
    public TabPlace Open(TabId id, TabPlace place)
    {
        if (PlaceOf(id) is { } known) place = known;
        else if (place == TabPlace.Window) _detached.Add(id);
        else Insert(id);
        if (place == TabPlace.Tab) Active = id;
        Changed?.Invoke();
        return place;
    }

    /// <summary>Ukáže záložku, nebo Přehled. Na to, co v záložkách není, nereaguje.</summary>
    public void Select(TabId? id)
    {
        if (Active == id || id is { } tab && !_tabs.Contains(tab)) return;
        Active = id;
        Changed?.Invoke();
    }

    /// <summary>Další nebo předchozí záložka dokola, i přes Přehled.</summary>
    public void Step(int by)
    {
        var count = _tabs.Count + 1;
        var place = Active is { } active ? _tabs.IndexOf(active) + 1 : 0;
        var next = ((place + by) % count + count) % count;
        Select(next == 0 ? null : _tabs[next - 1]);
    }

    /// <summary>Přesune záložku tažením.</summary>
    /// <param name="index">Kolikátá má po přesunu být, bez Přehledu. Mimo rozsah se přitiskne ke kraji.</param>
    public void Move(TabId id, int index)
    {
        var from = _tabs.IndexOf(id);
        var to = Math.Clamp(index, 0, Math.Max(0, _tabs.Count - 1));
        if (from < 0 || from == to) return;
        _tabs.RemoveAt(from);
        _tabs.Insert(to, id);
        Changed?.Invoke();
    }

    /// <summary>Zavře záložku nebo vlastní okno. Místo zavřené záložky se ukáže sousední: ta vpravo, za poslední ta vlevo, bez
    /// žádné Přehled.</summary>
    public void Close(TabId id)
    {
        if (!_detached.Remove(id) && !Remove(id)) return;
        Changed?.Invoke();
    }

    /// <summary>Přesune záložku do vlastního okna. Na jejím místě zůstane totéž, co po zavření.</summary>
    /// <returns>False, když v záložkách není.</returns>
    public bool Detach(TabId id)
    {
        if (!Remove(id)) return false;
        _detached.Add(id);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Vrátí obsah z vlastního okna do záložek a ukáže ho.</summary>
    /// <returns>False, když ve vlastním okně není.</returns>
    public bool Attach(TabId id)
    {
        if (!_detached.Remove(id)) return false;
        Insert(id);
        Active = id;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Hlavní okno se zavřelo. Zavře všechny záložky najednou, takže se mezitím žádná neukáže; vlastní okna zůstanou.</summary>
    /// <returns>Co v záložkách bylo.</returns>
    public IReadOnlyList<TabId> CloseTabs()
    {
        if (_tabs.Count == 0) return [];
        TabId[] closed = [.. _tabs];
        _tabs.Clear();
        Active = null;
        Changed?.Invoke();
        return closed;
    }

    /// <summary>Terminál a soubory téhož připojení jsou vedle sebe, ostatní přibývají na konec.</summary>
    private void Insert(TabId id)
    {
        var sibling = _tabs.FindIndex(tab => tab.Connection == id.Connection);
        _tabs.Insert(sibling < 0 ? _tabs.Count : sibling + 1, id);
    }

    private bool Remove(TabId id)
    {
        var index = _tabs.IndexOf(id);
        if (index < 0) return false;
        _tabs.RemoveAt(index);
        if (Active == id) Active = _tabs.Count == 0 ? null : _tabs[Math.Min(index, _tabs.Count - 1)];
        return true;
    }
}

/// <summary>Stav připojení, jak ho ukáže záložka.</summary>
public enum TabStatus
{
    Idle, Connecting, Connected,
    /// <summary>Spojení spadlo a obnovuje se.</summary>
    Reconnecting,
    Failed, Ended,
    /// <summary>Čeká na uživatele: heslo, klíč serveru, nebo co s existujícím souborem. Skrytá záložka na to musí upozornit.</summary>
    Asking,
}

public static class TabStatuses
{
    public static TabStatus Status(this IRemoteConnection connection) => connection switch
    {
        { Login.Pending: not null } or FilesController { Queue.Conflict: not null } => TabStatus.Asking,
        { State: SessionState.Connecting } => TabStatus.Connecting,
        { State: SessionState.Connected } => TabStatus.Connected,
        { State: SessionState.Reconnecting } => TabStatus.Reconnecting,
        { State: SessionState.Failed } => TabStatus.Failed,
        { State: SessionState.Ended } => TabStatus.Ended,
        _ => TabStatus.Idle,
    };

    /// <summary>Konec by tu něco odpojil nebo zrušil: spojení žije nebo se navazuje, nebo se ještě přenášejí soubory. Připojené soubory
    /// se počítají, i když se zrovna nic nepřenáší.</summary>
    public static bool IsRunning(this IRemoteConnection connection) => connection.IsBusy || connection is FilesController { Queue.IsActive: true };

    /// <summary>Stav připojení podle všeho, co má otevřené: první, co ještě žije, jinak první vůbec.</summary>
    /// <param name="open">Relace a pak soubory; null, co otevřené není.</param>
    public static TabStatus? Of(params IEnumerable<TabStatus?> open)
    {
        TabStatus?[] known = [.. open.Where(status => status is not null)];
        return known.FirstOrDefault(status => status is not (TabStatus.Idle or TabStatus.Ended or TabStatus.Failed)) ?? known.FirstOrDefault();
    }

    /// <summary>Stav slovy: v přehledu, v popisku záložky a pro čtečku obrazovky.</summary>
    public static string Title(this TabStatus status) => status switch
    {
        TabStatus.Connecting => "Připojuje se",
        TabStatus.Connected => "Připojeno",
        TabStatus.Reconnecting => "Spojení spadlo, obnovuje se",
        TabStatus.Failed => "Připojení se nepovedlo",
        TabStatus.Asking => "Čeká na tebe",
        TabStatus.Ended => "Odpojeno",
        _ => "Nepřipojeno",
    };
}
