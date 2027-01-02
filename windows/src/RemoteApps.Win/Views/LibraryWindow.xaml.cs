using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Hlavní okno: vlevo strom připojení, vpravo záložky a pod nimi přehled složky, nebo otevřené připojení. Záložky, přehled
/// a přetahování jsou ve vlastních souborech.</summary>
public partial class LibraryWindow : HostWindow
{
    private const double NarrowestPanel = 180, WidestPanel = 420;
    /// <summary>Kolik místa musí zbýt vedle panelu, aby se obsah nerozpadl.</summary>
    private const double NarrowestContent = 420;

    /// <summary>Seznam se obnovil, když bylo okno na pozadí; fokus dostane až s návratem uživatele.</summary>
    private bool _needsFocus;

    /// <summary>Strom se právě obnovuje, takže změna výběru není od uživatele.</summary>
    private bool _isRefreshing;
    /// <summary>Podržená šipka nemá přepínat záložky u každého řádku, který mine.</summary>
    private readonly DispatcherTimer _followTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public LibraryWindow()
    {
        InitializeComponent();
        // Na malém monitoru by se výchozí velikost nevešla.
        (Width, Height) = (Math.Clamp(SystemParameters.WorkArea.Width - 40, MinWidth, Width), Math.Clamp(SystemParameters.WorkArea.Height - 40, MinHeight, Height));
        _fullScreen = new(this);
        TabRow.ItemsSource = _heads;
        List.ExpansionRequested += SetExpanded;
        ShowLayout();
        Refresh();
        App.Current.TabHost = this;
        App.Current.Profiles.Changed += Refresh;
        App.Current.Folders.Changed += Refresh;
        App.Current.Logins.Changed += Refresh;
        App.Current.SessionsChanged += Refresh;
        App.Current.Updates.Changed += ShowUpdate;
        Tabs.Changed += OnTabsChanged;
        ShowUpdate();
        Loaded += (_, _) => FocusSelection();
        ContentRendered += (_, _) => App.Current.TellAboutSettings(this);
        Activated += (_, _) => { if (_needsFocus) FocusSelection(); };
        Deactivated += (_, _) => _isCycling = false;
        _followTimer.Tick += (_, _) =>
        {
            _followTimer.Stop();
            // Uživatel mohl mezitím odejít jinam.
            if (List.IsKeyboardFocusWithin) Follow();
        };
        _dragTimer.Tick += OnDragTick;
        DropLayer.LostMouseCapture += (_, _) => EndDrag();
        DropLayer.MouseMove += (_, _) => ShowSpot();
        DropLayer.MouseLeftButtonUp += (_, _) => FinishDrag();
    }

    private static void Show(UIElement element, bool isVisible) => element.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;

    // Levý panel

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ShowLayout();
    }

    private void ShowLayout()
    {
        var isHidden = App.Current.Settings.HidesPanel;
        var hasPanel = !_isFullScreen && !isHidden;
        Show(Side, hasPanel);
        Show(Splitter, hasPanel);
        Show(PanelButton, !_isFullScreen);
        Show(Strip, !_isFullScreen);
        Show(StripLine, !_isFullScreen);
        // Vlevo od záložek zůstává tlačítko panelu.
        Strip.Margin = new(hasPanel ? 2 : 42, 0, 0, 0);
        // Uložená šířka platí dál, i když se zrovna do okna nevejde.
        PanelColumn.MinWidth = hasPanel ? NarrowestPanel : 0;
        PanelColumn.MaxWidth = hasPanel ? Math.Clamp((ActualWidth > 0 ? ActualWidth : Width) - NarrowestContent, NarrowestPanel, WidestPanel) : 0;
        PanelColumn.Width = new(hasPanel ? Math.Clamp(App.Current.Settings.PanelWidth, NarrowestPanel, WidestPanel) : 0);
        var title = hasPanel ? "Skrýt seznam připojení" : "Zobrazit seznam připojení";
        PanelButton.ToolTip = $"{title} (Ctrl+B)";
        AutomationProperties.SetName(PanelButton, title);
        // Co není strom, musí být dostupné i bez panelu.
        Put(Tools, isHidden ? StripTools : PanelTools);
        Show(StripTools, isHidden);
        Put(UpdateBar, isHidden ? OverviewUpdate : PanelUpdate);
        UpdateBar.Margin = isHidden ? new(16, 10, 12, 0) : new(8, 0, 8, 8);
        Put(Unreadable, isHidden ? OverviewUnreadable : PanelUnreadable);

        static void Put(FrameworkElement element, Decorator place)
        {
            if (element.Parent == place) return;
            ((Decorator)element.Parent).Child = null;
            place.Child = element;
        }
    }

    private void OnPanel(object sender, RoutedEventArgs e) => SetPanel(App.Current.Settings.HidesPanel);

    private void SetPanel(bool isShown)
    {
        // Schovaný strom klávesnici mít nemůže a relace o ni nežádala.
        if (!isShown && Side.IsKeyboardFocusWithin) PanelButton.Focus();
        App.Current.Settings = App.Current.Settings with { HidesPanel = !isShown };
        ShowLayout();
    }

    private void OnSplitterStarted(object sender, DragStartedEventArgs e)
    {
        foreach (var content in Opened) content.IsBeingResized = true;
    }

    private void OnSplitterCompleted(object sender, DragCompletedEventArgs e)
    {
        RememberPanelWidth();
        foreach (var content in Opened) content.IsBeingResized = false;
    }

    private void OnSplitterKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right) RememberPanelWidth();
    }

    private void RememberPanelWidth() => App.Current.Settings = App.Current.Settings with { PanelWidth = Math.Round(PanelColumn.ActualWidth) };

    // Strom

    private List<object> Rows => (List<object>)List.ItemsSource;
    private ProfileRow? Selected => List.SelectedItem as ProfileRow;

    private void Refresh()
    {
        var app = App.Current;
        var tree = app.Library.Tree;
        var rows = LibraryRows.Of(app, tree, SearchedText);
        if (List.ItemsSource is not List<object> old || !old.SequenceEqual(rows))
        {
            // Fokus okna, ne klávesnice: ta je v jiném okně, ale po návratu mají šipky fungovat dál.
            var hadFocus = _needsFocus || FocusManager.GetFocusedElement(this) is ListBoxItem item && List.IsAncestorOf(item);
            var selected = List.SelectedItem is not { } row ? null : Counterpart(tree, row, rows) ?? (IsKnown(row) ? null : Neighbor(rows, List.SelectedIndex));
            _isRefreshing = true;
            List.ItemsSource = rows;
            List.SelectedItem = selected;
            _isRefreshing = false;
            if (hadFocus && IsActive)
            {
                // Terminál se o klávesnici ohlásí až za chvíli, do té doby ji má podle WPF pořád strom.
                if (ActiveContent?.HasKeyboard == true) _needsFocus = false; else FocusSelection();
            }
            else _needsFocus = hadFocus;
        }
        // Prázdný seznam změnu výběru neohlásí a filtr se může změnit i beze změny řádků.
        var isFiltered = app.Settings.ShowsOnlyFavorites;
        var isEmpty = app.Profiles.Profiles.Count + app.Folders.Folders.Count == 0;
        Show(Empty, isEmpty);
        Show(Browser, !isEmpty);
        Show(SearchField, !isEmpty);
        Show(NoFavorites, !isEmpty && isFiltered && !IsSearching && rows.Count == 0);
        Show(NoResults, !isEmpty && IsSearching && rows.Count == 0);
        Show(FilterBar, !isEmpty && isFiltered && !IsSearching);
        Show(List, rows.Count > 0);
        Show(FavoritesButton, !isEmpty);
        FavoritesButton.IsChecked = isFiltered;
        ExportItem.IsEnabled = !isEmpty || app.Logins.Logins.Count + app.Library.Tunnels.Tunnels.Count > 0;
        ShowOverview(tree);
        ShowTabs();
        var (newer, damaged) = (app.Library.NewerItems, app.Library.DamagedFiles);
        Unreadable.Text = string.Join('\n', new[] { Texts.NewerItems(newer), damaged.Count == 0 ? null : $"Nešlo načíst: {string.Join(", ", damaged)}" }.Where(text => text is not null));
        Show(Unreadable, Unreadable.Text.Length > 0);
        // Pole zmizelo i s textem, který by po přidání prvního připojení zase začal platit.
        if (isEmpty) Search.Clear();
    }

    /// <summary>Položka řádku pořád existuje, i když ji filtr nebo hledání neukazuje. Smazanou zastoupí ve výběru soused.</summary>
    private static bool IsKnown(object row) => row switch
    {
        ProfileRow { Profile.Id: var id } => App.Current.Find(id) is not null,
        HeaderRow { Folder.Id: var id } => App.Current.Folders.Find(id) is not null,
        _ => true,
    };

    /// <summary>Řádek na místě smazaného. Když po něm zbyla prázdná složka, je to ona.</summary>
    private static object? Neighbor(List<object> rows, int index) =>
        rows.ElementAtOrDefault(Math.Min(index, rows.Count - 1)) is EmptyRow empty ? rows[rows.IndexOf(empty) - 1] : rows.ElementAtOrDefault(Math.Min(index, rows.Count - 1));

    /// <summary>Tentýž řádek v novém seznamu. Co zmizelo ve sbalené složce, zastoupí její záhlaví.</summary>
    private static object? Counterpart(LibraryTree tree, object row, List<object> rows) => Same(row, rows) ?? row switch
    {
        HeaderRow { Folder.Id: var id } => HeaderAbove(tree, id, rows),
        ProfileRow { Profile.Id: var id } => rows.Find(other => other is ProfileRow known && known.Profile.Id == id) ?? (App.Current.Find(id) is { } hidden ? HeaderAbove(tree, hidden, rows) : null),
        _ => null,
    };

    /// <summary>Řádek téže položky na témže místě.</summary>
    private static object? Same(object? row, List<object> rows) => row switch
    {
        HeaderRow header => rows.Find(other => other is HeaderRow known && known.IsSame(header)),
        ProfileRow { Profile.Id: var id, IsInFavorites: var isInFavorites } => rows.Find(other => other is ProfileRow known && known.Profile.Id == id && known.IsInFavorites == isInFavorites),
        _ => null,
    };

    /// <summary>Záhlaví, pod kterým připojení je; ve sbalené složce to nejbližší viditelné. Bez složky žádné není.</summary>
    private static HeaderRow? HeaderAbove(LibraryTree tree, ConnectionProfile profile, List<object> rows) =>
        tree.FolderOf(profile) is { } node ? HeaderAbove(tree, node.Folder.Id, rows) : null;

    private static HeaderRow? HeaderAbove(LibraryTree tree, Guid folder, List<object> rows)
    {
        for (var node = tree.Find(folder); node is not null; node = node.Parent is { } parent ? tree.Find(parent) : null)
            if (rows.OfType<HeaderRow>().FirstOrDefault(header => header.Folder?.Id == node.Folder.Id) is { } header) return header;
        return null;
    }

    /// <summary>Vybere řádek a ukáže ho; null nechá výběr být.</summary>
    private void Select(object? row)
    {
        if (row is not null) List.SelectedItem = row;
        List.ScrollIntoView(List.SelectedItem);
        FocusSelection();
    }

    /// <summary>Šipky mají chodit od vybraného řádku, ne od začátku seznamu.</summary>
    private void FocusSelection()
    {
        _needsFocus = false;
        if (Side.Visibility == Visibility.Visible && List.HasItems) FocusRow(List);
        else if (Overview.IsVisible) FocusOverview();
        else FocusTabs();
    }

    private static void FocusRow(ListBox list)
    {
        list.UpdateLayout();
        if (list.SelectedItem is { } row && list.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item) item.Focus(); else list.Focus();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing) return;
        ShowSelected();
        _followTimer.Stop();
        if (List.IsKeyboardFocusWithin && Mouse.LeftButton == MouseButtonState.Released && Mouse.RightButton == MouseButtonState.Released) _followTimer.Start();
    }

    /// <summary>Přehled ukáže složku vybraného řádku a v ní ho zvýrazní.</summary>
    private void ShowSelected()
    {
        var tree = App.Current.Library.Tree;
        _place = List.SelectedItem switch
        {
            HeaderRow header => new(header.Kind, header.Folder?.Id),
            ProfileRow { Folder: var folder } => Place.In(folder),
            _ => default,
        };
        ShowOverview(tree);
        // Ve složce je zvýrazněné to, co je vybrané ve stromu.
        Table.SelectedItem = Selected is { Profile.Id: var id } ? ((List<object>)Table.ItemsSource).Find(row => row is ProfileRow known && known.Profile.Id == id) : null;
        if (Table.SelectedItem is { } shown) Table.ScrollIntoView(shown);
    }

    /// <summary>Ukáže, co je vybrané ve stromu: záložku běžícího připojení, jinak přehled. Klávesnici nechá, kde je.</summary>
    private void Follow()
    {
        _followTimer.Stop();
        if (List.SelectedItem is null) return;
        Tabs.Select(Selected is { Profile.Id: var id } ? Tabs.TabOf(id) : null);
    }

    private void OnListReleased(object sender, MouseButtonEventArgs e)
    {
        _pressed = null;
        // Šipka jen sbaluje a posuvník nic nevybírá.
        if (_isChevronPressed || e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(List, source) is not ListBoxItem) return;
        // Řádek, který ve výběru zastoupil sbalený nebo smazaný, už vybraný je, takže klepnutí výběr nezmění a přehled by zůstal, kde byl.
        ShowSelected();
        Follow();
        // Kdo klepl na běžící připojení, chce pracovat v něm. Procházení šipkami nechá klávesy stromu.
        if (Selected is { Profile.Id: var id } && Tabs.Active?.Connection == id) Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusActive);
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(List, source) is not ListBoxItem) return;
        // Šipka u složky přepíná už jedním klepnutím.
        if (_isChevronPressed) return;
        Open(List.SelectedItem);
    }

    /// <summary>K odkazu se nepřipojuje.</summary>
    private static string OpenTitle(ConnectionProfile? profile) => profile?.Kind == ProfileKind.Web ? "_Otevřít" : "_Připojit";

    // Hledání

    private string SearchedText => Search.Text.Trimmed();
    private bool IsSearching => SearchedText.Length > 0;

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        Show(SearchHint, Search.Text.Length == 0);
        Refresh();
        if (!IsSearching)
        {
            if (List.SelectedItem is { } selected) List.ScrollIntoView(selected);
            return;
        }
        if (List.HasItems)
        {
            // Enter má připojit první výsledek, ne ten, který zbyl z předchozího písmene.
            List.SelectedIndex = 0;
            List.ScrollIntoView(List.SelectedItem);
            return;
        }
        Show(ConnectToSearched, QuickAddress.IsLikely(SearchedText));
        // Text místo řetězce: podtržítko v adrese by tlačítko bralo jako přístupovou klávesu.
        ConnectToSearched.Content = new TextBlock { Text = $"Připojit k {SearchedText}…", TextTrimming = System.Windows.TextTrimming.CharacterEllipsis };
        ConnectionWindow.Announce(NoResultsTitle);
    }

    /// <summary>Výsledky se procházejí bez odchodu z pole, takže jde rovnou psát dál.</summary>
    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Enter when IsSearching && Selected is { } found: Connect(found); break;
            case Key.Enter when NoResults.IsVisible && ConnectToSearched.IsVisible: QuickConnect(SearchedText); break;
            case Key.Down when !IsSearching: FocusSelection(); break;
            case Key.Down: Step(1); break;
            case Key.Up when IsSearching: Step(-1); break;
            default: return;
        }
        e.Handled = true;

        void Step(int by)
        {
            if (!List.HasItems) return;
            List.SelectedIndex = Math.Clamp(List.SelectedIndex + by, 0, List.Items.Count - 1);
            List.ScrollIntoView(List.SelectedItem);
        }
    }

    private void OnConnectToSearched(object sender, RoutedEventArgs e) => QuickConnect(SearchedText);

    // Klávesnice

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        // Při tažení patří klávesy jemu a z relace nesmí aplikace vzít žádnou, ani když jí zrovna vypadlo spojení.
        if (e.Handled || _dragged is not null || ConnectionContent.IsRemoteKey(e) || ActiveContent?.IsInterrupted == true) return;
        switch (e.Key, Keyboard.Modifiers)
        {
            case (Key.F or Key.K, ModifierKeys.Control) when SearchField.Visibility == Visibility.Visible:
                SetPanel(true);
                Side.UpdateLayout();
                Search.Focus();
                Search.SelectAll();
                break;
            case (Key.K, ModifierKeys.Control | ModifierKeys.Shift): QuickConnect(""); break;
            case (Key.OemComma, ModifierKeys.Control): ShowSettings(); break;
            case (Key.B, ModifierKeys.Control):
                SetPanel(App.Current.Settings.HidesPanel);
                if (Side.Visibility == Visibility.Visible) FocusSelection();
                break;
            case (Key.W, ModifierKeys.Control): CloseActive(); break;
            case (Key.Tab, ModifierKeys.Control): Cycle(1); break;
            case (Key.Tab, ModifierKeys.Control | ModifierKeys.Shift): Cycle(-1); break;
            case (Key.F6, ModifierKeys.None): FocusNext(1); break;
            case (Key.F6, ModifierKeys.Shift): FocusNext(-1); break;
            case (var arrow, ModifierKeys.Control | ModifierKeys.Shift) when ShiftTab(arrow): break;
            case (Key.Escape, ModifierKeys.None) when Side.IsKeyboardFocusWithin && (Search.IsKeyboardFocused || IsSearching):
                Search.Clear();
                FocusSelection();
                break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>F6 přechází mezi stromem, záložkami a obsahem. Tabulátor z lišty relace nevede, aby se v ní neztratil.</summary>
    private void FocusNext(int by)
    {
        var (tree, tabs) = (Side.Visibility == Visibility.Visible && List.HasItems, 1);
        var current = Side.IsKeyboardFocusWithin ? 0 : TabRow.IsKeyboardFocusWithin ? tabs : 2;
        var next = (current + by + 3) % 3;
        if (next == 0 && !tree) next = (next + by + 3) % 3;
        if (next == 0) FocusRow(List); else if (next == tabs) FocusTabs(); else FocusActive();
    }

    /// <summary>Klávesy řádku, stejné ve stromu i v přehledu.</summary>
    private void OnRowKeyDown(object sender, KeyEventArgs e)
    {
        var row = ((ListBox)sender).SelectedItem;
        switch (e.Key)
        {
            case Key.Enter when sender == Table: OpenTableRow(); break;
            case Key.Enter: Open(row); break;
            case Key.F2: Edit(row); break;
            case Key.Delete: Delete(row); break;
            case Key.D when Keyboard.Modifiers == ModifierKeys.Control: Duplicate(row as ProfileRow); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Alt+šipky změní pořadí.</summary>
    private bool ShiftsRow(KeyEventArgs e, object? row)
    {
        if (Keyboard.Modifiers != ModifierKeys.Alt || e.SystemKey is not (Key.Up or Key.Down)) return false;
        Shift(row, e.SystemKey == Key.Up ? -1 : 1);
        return e.Handled = true;
    }

    /// <summary>Šipky vlevo a vpravo a mezerník by si seznam vzal pro sebe. U složek fungují jako ve stromu.</summary>
    private void OnListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ShiftsRow(e, List.SelectedItem)) return;
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key, List.SelectedItem)
        {
            case (Key.Space, HeaderRow row): SetExpanded(row, !row.IsExpanded); break;
            case (Key.Left, HeaderRow { IsExpanded: true } row): SetExpanded(row, false); break;
            case (Key.Left, HeaderRow { Parent: { } parent }): Select(HeaderAbove(App.Current.Library.Tree, parent, Rows)); break;
            case (Key.Left, HeaderRow): break;
            case (Key.Right, HeaderRow row): SetExpanded(row, true); break;
            case (Key.Left, ProfileRow { Level: > 0, IsInFavorites: true }): Select(Rows.OfType<HeaderRow>().First()); break;
            case (Key.Left, ProfileRow { Level: > 0 } row): Select(HeaderAbove(App.Current.Library.Tree, row.Profile, Rows)); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Řádek stromu: připojí se, složku sbalí nebo rozbalí.</summary>
    private void Open(object? row)
    {
        if (row is HeaderRow header) SetExpanded(header, !header.IsExpanded); else Connect(row as ProfileRow);
    }

    // Sbalování

    /// <summary>Poslední stisk myši patřil šipce u složky.</summary>
    private bool _isChevronPressed;

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        _isChevronPressed = false;
        base.OnPreviewMouseDown(e);
    }

    private void OnChevron(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not HeaderRow row) return;
        e.Handled = _isChevronPressed = true;
        // Vybrané zůstane, co bylo, a s ním i přehled.
        SetExpanded(row, !row.IsExpanded);
    }

    private void SetExpanded(HeaderRow row, bool isExpanded)
    {
        if (row.IsExpanded == isExpanded) return;
        if (row.Kind == SectionKind.Favorites)
        {
            App.Current.Settings = App.Current.Settings with { HidesFavorites = !isExpanded };
            Refresh();
        }
        else if (isExpanded) Expand([row.Folder!.Id]);
        else SetCollapsed(Collapsed.Append(row.Folder!.Id));
    }

    private static IEnumerable<Guid> Collapsed => App.Current.Settings.CollapsedFolders ?? [];
    private void Expand(IReadOnlyCollection<Guid> folders) => SetCollapsed(Collapsed.Where(id => !folders.Contains(id)));

    private void SetCollapsed(IEnumerable<Guid> folders)
    {
        // Smazané složky se při té příležitosti zapomenou.
        App.Current.Settings = App.Current.Settings with { CollapsedFolders = [.. folders.Distinct().Where(id => App.Current.Folders.Find(id) is not null)] };
        Refresh();
    }

    /// <summary>Rozbalí všechno nad položkou a vypne filtr, který by ji skryl.</summary>
    /// <param name="keepsPlace">Hledání ani filtr se neruší.</param>
    private void Uncover(Guid? folder, bool isFavorite = false, bool keepsPlace = false)
    {
        if (!keepsPlace) Search.Clear();
        if (!isFavorite && !keepsPlace) SetFavoritesOnly(false);
        List<Guid> above = [];
        var tree = App.Current.Library.Tree;
        for (var node = folder is { } id ? tree.Find(id) : null; node is not null; node = node.Parent is { } parent ? tree.Find(parent) : null) above.Add(node.Folder.Id);
        if (above.Count > 0) Expand(above);
    }

    // Oblíbené

    private void OnFavoritesOnly(object sender, RoutedEventArgs e)
    {
        var isOn = FavoritesButton.IsChecked == true;
        // Hledá se ve všech, takže by stisk hvězdy nic neukázal.
        Search.Clear();
        SetFavoritesOnly(isOn);
    }

    private void OnShowAll(object sender, RoutedEventArgs e)
    {
        SetFavoritesOnly(false);
        Select(null);
    }

    private void SetFavoritesOnly(bool isOn)
    {
        App.Current.Settings = App.Current.Settings with { ShowsOnlyFavorites = isOn };
        Refresh();
    }

    private void SetFavorite(ConnectionProfile profile, bool isFavorite) => App.Attempt(this, () => App.Current.Library.Save(profile with { IsFavorite = isFavorite }));

    // Složky a pořadí

    private void OnNewFolder(object sender, RoutedEventArgs e) => NewFolder(null);

    private void NewFolder(Guid? parent)
    {
        if (CreateFolder(parent) is not { } id) return;
        Uncover(App.Current.Library.Tree.Find(id)?.Parent);
        Select(Rows.OfType<HeaderRow>().FirstOrDefault(row => row.Folder?.Id == id));
    }

    private Guid? CreateFolder(Guid? parent)
    {
        var editor = new FolderEditor(new() { Parent = parent }, isNew: true) { Owner = this };
        return editor.ShowDialog() == true ? editor.FolderId : null;
    }

    private void Move(ConnectionProfile profile, Guid? folder) => App.Attempt(this, () => App.Current.Library.Move(profile, folder));
    private void Move(Folder folder, Guid? parent) => App.Attempt(this, () => App.Current.Library.Move(folder, parent));

    /// <summary>V oddílu Oblíbené a ve filtru se řadí podle názvu, takže tam posouvat nejde.</summary>
    private static bool CanShift(object? row, int by) => row switch
    {
        ProfileRow { IsInFavorites: false, Profile: var profile } => App.Current.Library.CanShift(profile, by),
        HeaderRow { Folder: { } folder } => App.Current.Library.CanShift(folder, by),
        _ => false,
    };

    private void Shift(object? row, int by)
    {
        if (!CanShift(row, by)) return;
        var library = App.Current.Library;
        App.Attempt(this, () =>
        {
            if (row is ProfileRow { Profile: var profile }) library.Shift(profile, by); else if (row is HeaderRow { Folder: { } folder }) library.Shift(folder, by);
        });
        foreach (var list in new ListBox[] { List, Table }) if (list.SelectedItem is { } selected) list.ScrollIntoView(selected);
    }

    // Místní nabídka

    /// <summary>Nabídka řádku, stejná ve stromu i v přehledu.</summary>
    private void OnRowMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var list = (ListBox)sender;
        // Pravé tlačítko pod seznamem nesmí nabídnout práci s řádkem, který je zrovna vybraný. Klávesa nabídky polohu nemá.
        var isOnRow = e.CursorLeft < 0 || e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is ListBoxItem;
        var menu = list.ContextMenu.Items;
        menu.Clear();
        if (!isOnRow) e.Handled = true;
        else if (list.SelectedItem is ProfileRow row) AddItems(menu, row);
        else if (list.SelectedItem is HeaderRow header) AddItems(menu, header, isInTree: list == List);
        else e.Handled = true;
    }

    private void AddItems(ItemCollection menu, ProfileRow row)
    {
        var library = App.Current.Library;
        var profile = row.Profile;
        menu.Add(Item(OpenTitle(profile), () => Connect(row), "Enter"));
        if (profile.Kind == ProfileKind.Ssh && Texts.Limitation(profile) is null) menu.Add(Item("Sou_bory…", () => App.Current.OpenFiles(profile)));
        menu.Add(Item("_Upravit…", () => Edit(row), "F2"));
        menu.Add(Item("_Duplikovat…", () => Duplicate(row), "Ctrl+D"));
        menu.Add(new Separator());
        menu.Add(Item(profile.IsFavorite ? "Odebrat z _oblíbených" : "Přidat do _oblíbených", () => SetFavorite(profile, !profile.IsFavorite)));
        menu.Add(MoveMenu("Bez složky", row.Folder, _ => true, folder => Move(profile, folder)));
        if (!row.IsInFavorites)
        {
            AddShifts(menu, row);
            menu.Add(Item("Seřadit připojení podle _názvu", () => App.Attempt(this, () => library.SortProfiles(row.Folder)),
                isEnabled: library.Tree.ProfilesIn(row.Folder).Any(known => known.Order is not null)));
        }
        menu.Add(new Separator());
        menu.Add(Item("_Smazat…", () => Delete(row), "Delete"));
    }

    private void AddItems(ItemCollection menu, HeaderRow row, bool isInTree)
    {
        if (isInTree) menu.Add(Item(row.IsExpanded ? "S_balit" : "_Rozbalit", () => Open(row), "Enter")); else menu.Add(Item("_Otevřít", OpenTableRow, "Enter"));
        if (row.Folder is not { } folder) return;
        var library = App.Current.Library;
        var tree = library.Tree;
        menu.Add(Item("_Upravit složku…", () => Edit(row), "F2"));
        if (row.Level < LibraryTree.DeepestLevel) menu.Add(Item("_Nová podsložka…", () => NewFolder(folder.Id)));
        menu.Add(Item("Nastavit _přístupové údaje…", () => new FolderLoginWindow(folder) { Owner = this }.ShowDialog(),
            isEnabled: tree.Find(folder.Id)!.AllProfiles.Any(profile => profile.Kind != ProfileKind.Web)));
        menu.Add(new Separator());
        menu.Add(MoveMenu("Nejvyšší úroveň", row.Parent, target => tree.CanMove(folder.Id, target), target => Move(folder, target)));
        AddShifts(menu, row);
        menu.Add(Item("Seřadit složky podle ná_zvu", () => App.Attempt(this, () => library.SortFolders(row.Parent)),
            isEnabled: tree.FoldersIn(row.Parent).Any(node => node.Folder.Order is not null)));
        menu.Add(new Separator());
        menu.Add(Item("_Smazat složku…", () => Delete(row), "Delete"));
    }

    private void AddShifts(ItemCollection menu, object row)
    {
        menu.Add(Item("Posunout na_horu", () => Shift(row, -1), "Alt+↑", CanShift(row, -1)));
        menu.Add(Item("Posunou_t dolů", () => Shift(row, 1), "Alt+↓", CanShift(row, 1)));
    }

    /// <summary>„Přesunout do složky“ se složkami odsazenými jako v seznamu.</summary>
    /// <param name="none">Jak se jmenuje cíl mimo složky.</param>
    /// <param name="current">Kde položka je teď.</param>
    private MenuItem MoveMenu(string none, Guid? current, Func<Guid, bool> isAllowed, Action<Guid?> move)
    {
        var menu = new MenuItem { Header = "Přesunout do s_ložky" };
        // Složek můžou být stovky a tuhle část nabídky skoro nikdo neotevře, takže se plní až s otevřením.
        menu.Items.Add(new MenuItem());
        menu.SubmenuOpened += Fill;
        return menu;

        void Fill(object sender, RoutedEventArgs e)
        {
            menu.SubmenuOpened -= Fill;
            menu.Items.Clear();
            foreach (var choice in FolderChoices.Of(App.Current.Library.Tree, none))
            {
                var target = choice.Value as Guid?;
                // Text místo řetězce: podtržítko v názvu by nabídka brala jako přístupovou klávesu.
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(choice.Level * 16, 0, 0, 0) };
                if (choice.Folder is not null) row.Children.Add(new FolderGlyph { Folder = choice.Folder, FontSize = 16, Width = 26 });
                row.Children.Add(new TextBlock { Text = choice.Title, VerticalAlignment = VerticalAlignment.Center });
                var item = Item(row, () => move(target), isEnabled: target != current && (target is not { } id || isAllowed(id)));
                AutomationProperties.SetName(item, choice.ToString());
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("_Nová složka…", () => { if (CreateFolder(null) is { } created) move(created); }));
        }
    }

    private static MenuItem Item(object header, Action act, string gesture = "", bool isEnabled = true)
    {
        var item = new MenuItem { Header = header, InputGestureText = gesture, IsEnabled = isEnabled };
        item.Click += (_, _) => act();
        return item;
    }

    // Další možnosti

    private void OnMore(object sender, RoutedEventArgs e)
    {
        LockItem.IsEnabled = App.Current.Lock.Options.IsOn;
        MoreButton.ContextMenu.PlacementTarget = MoreButton;
        MoreButton.ContextMenu.IsOpen = true;
    }

    private void OnLogins(object sender, RoutedEventArgs e) => new LoginsWindow { Owner = this }.ShowDialog();
    private void OnExport(object sender, RoutedEventArgs e) => new ExportWindow { Owner = this }.ShowDialog();

    private void OnImport(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Vyber soubor s připojeními", Filter = $"Připojení RemoteApps|*{ExportFile.Extension}|Všechny soubory|*.*" };
        if (dialog.ShowDialog(this) == true) Import(dialog.FileName);
    }

    /// <summary>Otevře soubor s připojeními; cestu mohlo předat i druhé spuštění aplikace. Nic se neuloží, dokud to uživatel nepotvrdí.</summary>
    internal void Import(string path)
    {
        ExportFile file;
        try { file = ExportFile.ReadFile(path); }
        catch (Exception error) when (error is ExportException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, "Soubor nejde otevřít", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var before = List.ItemsSource;
        new ImportWindow(file, Path.GetFileName(path)) { Owner = this }.ShowDialog();
        if (!ReferenceEquals(List.ItemsSource, before)) FocusSelection();
    }

    private void OnSettings(object sender, RoutedEventArgs e) => ShowSettings();
    private void ShowSettings() => new SettingsWindow { Owner = this }.ShowDialog();
    private void OnLock(object sender, RoutedEventArgs e) => App.Current.Lock.Lock();

    // Nová verze

    private void OnCheckUpdates(object sender, RoutedEventArgs e) => _ = App.Current.Updates.CheckAsync(isAutomatic: false);

    private void OnUpdateMain(object sender, RoutedEventArgs e)
    {
        var updates = App.Current.Updates;
        switch (updates.News?.Step)
        {
            case UpdateStep.Browser: updates.OpenPage(); break;
            case UpdateStep.Offer: updates.Download(); break;
            case UpdateStep.Ready: updates.Restart(this); break;
        }
    }

    private void OnUpdateLater(object sender, RoutedEventArgs e)
    {
        if (App.Current.Updates.News?.Step == UpdateStep.Downloading) App.Current.Updates.CancelDownload(); else App.Current.Updates.Dismiss();
    }

    private void ShowUpdate()
    {
        var news = App.Current.Updates.News;
        Show(UpdateBar, news is not null);
        if (news is null)
        {
            UpdateText.Text = "";
            return;
        }
        // Procenta by čtečka obrazovky hlásila pořád dokola.
        var isNew = UpdateText.Text != news.Text;
        var (main, later) = news.Step switch
        {
            UpdateStep.Browser => ("Stáhnout", "Později"),
            UpdateStep.Offer => ("Aktualizovat", "Později"),
            UpdateStep.Downloading => (null, "Zrušit"),
            UpdateStep.Ready => ("Restartovat a aktualizovat", "Později"),
            UpdateStep.Replacing => (null, null),
            _ => ((string?)null, "Zavřít"),
        };
        var losesFocus = main is null && UpdateMain.IsKeyboardFocused;
        UpdateText.Text = news.Text;
        UpdateMainText.Text = main ?? "";
        Show(UpdateMain, main is not null);
        UpdateLater.Content = later;
        Show(UpdateLater, later is not null);
        Show(UpdateWork, news.Step is UpdateStep.Downloading or UpdateStep.Replacing);
        Show(UpdatePercent, news.Step == UpdateStep.Downloading);
        UpdatePercent.Text = $"{news.Percent} %";
        UpdateProgress.Value = news.Percent;
        UpdateProgress.IsIndeterminate = news.Step == UpdateStep.Replacing;
        if (losesFocus && later is not null) UpdateLater.Focus();
        if (isNew) ConnectionWindow.Announce(UpdateText);
    }

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    // Připojení

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        AddButton.ContextMenu.PlacementTarget = AddButton;
        AddButton.ContextMenu.IsOpen = true;
    }

    private void OnAddMac(object sender, RoutedEventArgs e) => Add(ProfileKind.MacScreenSharing);
    private void OnAddWindows(object sender, RoutedEventArgs e) => Add(ProfileKind.Windows);
    private void OnAddSsh(object sender, RoutedEventArgs e) => Add(ProfileKind.Ssh);
    private void OnAddWeb(object sender, RoutedEventArgs e) => Add(ProfileKind.Web);

    /// <summary>Kdo má před sebou složku, chce nejspíš přidávat do ní; v editoru to jde změnit.</summary>
    private void Add(ProfileKind kind) => Add(new ProfileEditor(App.Current.Library.New(kind, _place.Folder), isNew: true));

    private void Duplicate(ProfileRow? row)
    {
        if (row is { Profile: var original }) Add(new ProfileEditor(App.Current.Library.CopyOf(original), isNew: true, copyOf: original.Id));
    }

    private void Add(ProfileEditor editor)
    {
        editor.Owner = this;
        if (editor.ShowDialog() != true || App.Current.Find(editor.ProfileId) is not { } added) return;
        Uncover(App.Current.Library.Tree.FolderOf(added)?.Folder.Id, added.IsFavorite);
        // Připojit se má to, co uživatel právě přidal.
        Select(Rows.OfType<ProfileRow>().LastOrDefault(row => row.Profile.Id == added.Id));
    }

    private void OnQuickConnect(object sender, RoutedEventArgs e) => QuickConnect("");

    /// <param name="address">Předvyplněná adresa, třeba z hledání.</param>
    private void QuickConnect(string address)
    {
        var window = new QuickConnectWindow(address) { Owner = this };
        if (window.ShowDialog() == true && window.Target is { } target) App.Current.Open(target);
    }

    private void Connect(ProfileRow? row)
    {
        if (row is not { Profile: var profile }) return;
        if (Texts.Limitation(profile) is not { } limitation) App.Current.Open(profile);
        else if (MessageBox.Show(this, $"{limitation}\n\nOtevřít úpravu připojení?", $"{profile.DisplayName} odsud nejde otevřít", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No)
            == MessageBoxResult.Yes) Edit(row);
    }

    private void Edit(object? row)
    {
        if (row is ProfileRow { Profile: var profile }) new ProfileEditor(profile, isNew: false) { Owner = this }.ShowDialog();
        else if (row is HeaderRow { Folder: { } folder }) new FolderEditor(folder, isNew: false) { Owner = this }.ShowDialog();
    }

    private void Delete(object? row)
    {
        if (row is ProfileRow { Profile: var profile })
        {
            var password = profile.Kind == ProfileKind.Web ? "" : App.Current.Logins.Of(profile) is { } login ? $"\n\nPřístupové údaje {login.Name} zůstanou." : "\n\nSmaže se i uložené heslo.";
            var transfers = App.Current.IsTransferring(profile.Id) ? "\n\nJeště se přes něj přenášejí soubory. Zbylé přenosy se zruší." : "";
            if (Dialog.Confirms(this, $"Smazat připojení {profile.DisplayName}?{password}{transfers}", "Smazat připojení")) App.Current.Delete(this, profile);
        }
        else if (row is HeaderRow { Folder: { } folder } header)
        {
            var tree = App.Current.Library.Tree;
            var isEmpty = header.Count == 0 && tree.FoldersIn(folder.Id).Count == 0;
            var target = header.Parent is { } parent ? $"přesune se do složky {tree.Find(parent)!.Folder.Name}" : "přesune se na nejvyšší úroveň";
            if (Dialog.Confirms(this, $"Smazat složku {folder.Name}?" + (isEmpty ? "" : $"\n\nCo je v ní, se nesmaže, {target}."), "Smazat složku")) App.Current.Delete(this, folder);
        }
    }
}
