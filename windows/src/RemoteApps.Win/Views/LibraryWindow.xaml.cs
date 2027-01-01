using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Hlavní okno se seznamem připojení. Přetahování je ve vlastním souboru.</summary>
public partial class LibraryWindow : Window
{
    /// <summary>V nižším okně by pruh s obrázkem vzal místo seznamu.</summary>
    private const double LowestWithBanner = 580;

    /// <summary>Seznam se obnovil, když bylo okno na pozadí; fokus dostane až s návratem uživatele.</summary>
    private bool _needsFocus;

    public LibraryWindow()
    {
        InitializeComponent();
        Refresh();
        App.Current.Profiles.Changed += Refresh;
        App.Current.Folders.Changed += Refresh;
        App.Current.Logins.Changed += Refresh;
        App.Current.SessionsChanged += Refresh;
        App.Current.Updates.Changed += ShowUpdate;
        ShowUpdate();
        Closed += (_, _) =>
        {
            App.Current.Profiles.Changed -= Refresh;
            App.Current.Folders.Changed -= Refresh;
            App.Current.Logins.Changed -= Refresh;
            App.Current.SessionsChanged -= Refresh;
            App.Current.Updates.Changed -= ShowUpdate;
        };
        Loaded += (_, _) => FocusSelection();
        ContentRendered += (_, _) => App.Current.TellAboutSettings(this);
        Activated += (_, _) => { if (_needsFocus) FocusSelection(); };
        _dragTimer.Tick += OnDragTick;
        DropLayer.LostMouseCapture += (_, _) => EndDrag();
        DropLayer.MouseMove += (_, _) => ShowSpot();
        DropLayer.MouseLeftButtonUp += (_, _) => FinishDrag();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ShowBanner();
    }

    private void ShowBanner() => Show(Banner, List.HasItems && !IsSearching && ActualHeight >= LowestWithBanner);
    private static void Show(UIElement element, bool isVisible) => element.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;

    private List<object> Rows => (List<object>)List.ItemsSource;
    private ProfileRow? Selected => List.SelectedItem as ProfileRow;
    private HeaderRow? SelectedHeader => List.SelectedItem as HeaderRow;

    private void Refresh()
    {
        var app = App.Current;
        var rows = LibraryRows.Of(app, SearchedText);
        if (List.ItemsSource is not List<object> old || !old.SequenceEqual(rows))
        {
            // Fokus okna, ne klávesnice: ta je v okně relace, ale po návratu mají šipky fungovat dál.
            var hadFocus = _needsFocus || FocusManager.GetFocusedElement(this) is ListBoxItem;
            var selected = Counterpart(List.SelectedItem, rows);
            List.ItemsSource = rows;
            List.SelectedItem = selected ?? rows.Find(row => row is ProfileRow) ?? rows.FirstOrDefault();
            if (hadFocus && IsActive) FocusSelection(); else _needsFocus = hadFocus;
        }
        // Prázdný seznam změnu výběru neohlásí a filtr se může změnit i beze změny řádků.
        var isFiltered = app.Settings.ShowsOnlyFavorites;
        var isEmpty = app.Profiles.Profiles.Count + app.Folders.Folders.Count == 0;
        Show(Empty, isEmpty);
        Show(SearchField, !isEmpty);
        Show(NoFavorites, !isEmpty && isFiltered && !IsSearching && rows.Count == 0);
        Show(NoResults, !isEmpty && IsSearching && rows.Count == 0);
        Show(FilterBar, !isEmpty && isFiltered && !IsSearching);
        Show(List, rows.Count > 0);
        foreach (var button in new UIElement[] { FavoritesButton, EditButton, DeleteButton, ConnectButton }) Show(button, !isEmpty);
        FavoritesButton.IsChecked = isFiltered;
        ExportItem.IsEnabled = !isEmpty || app.Logins.Logins.Count + app.Library.Tunnels.Tunnels.Count > 0;
        ShowBanner();
        ShowSelection();
        var (newer, damaged) = (app.Library.NewerItems, app.Library.DamagedFiles);
        Unreadable.Text = string.Join('\n', new[] { Texts.NewerItems(newer), damaged.Count == 0 ? null : $"Nešlo načíst: {string.Join(", ", damaged)}" }.Where(text => text is not null));
        // Pole zmizelo i s textem, který by po přidání prvního připojení zase začal platit.
        if (isEmpty) Search.Clear();
    }

    /// <summary>Tentýž řádek v novém seznamu. Co zmizelo ve sbalené složce, zastoupí její záhlaví.</summary>
    private static object? Counterpart(object? row, List<object> rows) => row switch
    {
        HeaderRow header => rows.Find(other => other is HeaderRow known && known.IsSame(header)) ?? (header.Folder is { } folder ? HeaderAbove(folder.Id, rows) : null),
        ProfileRow { Profile.Id: var id, IsInFavorites: var isInFavorites } =>
            rows.Find(other => other is ProfileRow known && known.Profile.Id == id && known.IsInFavorites == isInFavorites)
            ?? rows.Find(other => other is ProfileRow known && known.Profile.Id == id)
            ?? (App.Current.Find(id) is { } hidden ? HeaderAbove(hidden, rows) : null),
        _ => null,
    };

    /// <summary>Záhlaví, pod kterým připojení je; ve sbalené složce to nejbližší viditelné.</summary>
    private static HeaderRow? HeaderAbove(ConnectionProfile profile, List<object> rows) =>
        App.Current.Library.Tree.FolderOf(profile) is { } node ? HeaderAbove(node.Folder.Id, rows) : rows.OfType<HeaderRow>().FirstOrDefault(header => header.Kind == SectionKind.Rest);

    private static HeaderRow? HeaderAbove(Guid folder, List<object> rows)
    {
        var tree = App.Current.Library.Tree;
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
        if (Empty.IsVisible)
        {
            FirstTile.Focus();
            return;
        }
        List.UpdateLayout();
        if (List.SelectedItem is { } row && List.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item) item.Focus(); else List.Focus();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSelection();

    private void ShowSelection()
    {
        ConnectButton.IsEnabled = Selected is not null;
        ConnectButton.Content = OpenTitle(Selected?.Profile);
        // Oblíbené a připojení bez složky nic, co by šlo upravit nebo smazat, nemají.
        EditButton.IsEnabled = DeleteButton.IsEnabled = Selected is not null || SelectedHeader?.Folder is not null;
        var what = SelectedHeader is null ? "připojení" : "složku";
        AutomationProperties.SetName(EditButton, $"Upravit {what}");
        AutomationProperties.SetName(DeleteButton, $"Smazat {what}");
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(List, source) is not ListBoxItem) return;
        // Šipka u složky přepíná už jedním klepnutím.
        if (SelectedHeader is not null && _isChevronPressed) return;
        Open();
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
            case Key.Enter when IsSearching && Selected is not null: Connect(); break;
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
        // Při tažení patří klávesy jemu.
        if (e.Handled || _dragged is not null) return;
        switch (e.Key, Keyboard.Modifiers)
        {
            case (Key.F or Key.K, ModifierKeys.Control) when SearchField.IsVisible:
                Search.Focus();
                Search.SelectAll();
                break;
            case (Key.K, ModifierKeys.Control | ModifierKeys.Shift): QuickConnect(""); break;
            case (Key.OemComma, ModifierKeys.Control): ShowSettings(); break;
            case (Key.Escape, ModifierKeys.None) when Search.IsKeyboardFocused || IsSearching:
                Search.Clear();
                FocusSelection();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: Open(); break;
            case Key.F2: Edit(); break;
            case Key.Delete: Delete(); break;
            case Key.D when Keyboard.Modifiers == ModifierKeys.Control: Duplicate(); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Šipky vlevo a vpravo a mezerník by si seznam vzal pro sebe. U složek fungují jako ve stromu.</summary>
    private void OnListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey is Key.Up or Key.Down)
        {
            Shift(e.SystemKey == Key.Up ? -1 : 1);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key, List.SelectedItem)
        {
            case (Key.Space, HeaderRow row): SetExpanded(row, !row.IsExpanded); break;
            case (Key.Left, HeaderRow { IsExpanded: true } row): SetExpanded(row, false); break;
            case (Key.Left, HeaderRow { Parent: { } parent }): Select(HeaderAbove(parent, Rows)); break;
            case (Key.Left, HeaderRow): break;
            case (Key.Right, HeaderRow row): SetExpanded(row, true); break;
            case (Key.Left, ProfileRow { Level: > 0, IsInFavorites: true }): Select(Rows.OfType<HeaderRow>().First()); break;
            case (Key.Left, ProfileRow { Level: > 0 } row): Select(HeaderAbove(row.Profile, Rows)); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Připojí se, složku sbalí nebo rozbalí.</summary>
    private void Open()
    {
        if (SelectedHeader is { } header) SetExpanded(header, !header.IsExpanded); else Connect();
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
        List.SelectedItem = row;
        SetExpanded(row, !row.IsExpanded);
        FocusSelection();
    }

    private void SetExpanded(HeaderRow row, bool isExpanded)
    {
        if (row.IsExpanded == isExpanded) return;
        if (row.Kind == SectionKind.Favorites)
        {
            App.Current.Settings = App.Current.Settings with { HidesFavorites = !isExpanded };
            Refresh();
        }
        else if (isExpanded) Expand([row.Folder?.Id ?? Guid.Empty]);
        else SetCollapsed(Collapsed.Append(row.Folder?.Id ?? Guid.Empty));
    }

    private static IEnumerable<Guid> Collapsed => App.Current.Settings.CollapsedFolders ?? [];
    private void Expand(IReadOnlyCollection<Guid> folders) => SetCollapsed(Collapsed.Where(id => !folders.Contains(id)));

    private void SetCollapsed(IEnumerable<Guid> folders)
    {
        // Smazané složky se při té příležitosti zapomenou.
        App.Current.Settings = App.Current.Settings with { CollapsedFolders = [.. folders.Distinct().Where(id => id == Guid.Empty || App.Current.Folders.Find(id) is not null)] };
        Refresh();
    }

    /// <summary>Rozbalí všechno nad položkou a vypne filtr, který by ji skryl.</summary>
    private void Uncover(Guid? folder, bool isFavorite = false)
    {
        Search.Clear();
        if (!isFavorite) SetFavoritesOnly(false);
        List<Guid> above = [];
        var tree = App.Current.Library.Tree;
        for (var node = folder is { } id ? tree.Find(id) : null; node is not null; node = node.Parent is { } parent ? tree.Find(parent) : null) above.Add(node.Folder.Id);
        Expand(above.Count > 0 ? above : [Guid.Empty]);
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
    private bool CanShift(int by) => List.SelectedItem switch
    {
        ProfileRow { IsInFavorites: false, Profile: var profile } => App.Current.Library.CanShift(profile, by),
        HeaderRow { Folder: { } folder } => App.Current.Library.CanShift(folder, by),
        _ => false,
    };

    private void Shift(int by)
    {
        if (!CanShift(by)) return;
        var library = App.Current.Library;
        App.Attempt(this, () =>
        {
            if (Selected is { } row) library.Shift(row.Profile, by); else if (SelectedHeader?.Folder is { } folder) library.Shift(folder, by);
        });
        List.ScrollIntoView(List.SelectedItem);
    }

    // Místní nabídka

    private void OnListMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Pravé tlačítko pod seznamem nesmí nabídnout práci s řádkem, který je zrovna vybraný. Klávesa nabídky polohu nemá.
        var isOnRow = e.CursorLeft < 0 || e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(List, source) is ListBoxItem;
        var menu = List.ContextMenu.Items;
        menu.Clear();
        if (!isOnRow) e.Handled = true;
        else if (Selected is { } row) AddItems(menu, row);
        else if (SelectedHeader is { } header) AddItems(menu, header);
    }

    private void AddItems(ItemCollection menu, ProfileRow row)
    {
        var library = App.Current.Library;
        var profile = row.Profile;
        menu.Add(Item(OpenTitle(profile), Connect, "Enter"));
        if (profile.Kind == ProfileKind.Ssh && Texts.Limitation(profile) is null) menu.Add(Item("Sou_bory…", () => App.Current.OpenFiles(profile)));
        menu.Add(Item("_Upravit…", Edit, "F2"));
        menu.Add(Item("_Duplikovat…", Duplicate, "Ctrl+D"));
        menu.Add(new Separator());
        menu.Add(Item(profile.IsFavorite ? "Odebrat z _oblíbených" : "Přidat do _oblíbených", () => SetFavorite(profile, !profile.IsFavorite)));
        menu.Add(MoveMenu("Bez složky", row.Folder, _ => true, folder => Move(profile, folder)));
        if (!row.IsInFavorites)
        {
            AddShifts(menu);
            menu.Add(Item("Seřadit připojení podle _názvu", () => App.Attempt(this, () => library.SortProfiles(row.Folder)),
                isEnabled: library.Tree.ProfilesIn(row.Folder).Any(known => known.Order is not null)));
        }
        menu.Add(new Separator());
        menu.Add(Item("_Smazat…", Delete, "Delete"));
    }

    private void AddItems(ItemCollection menu, HeaderRow row)
    {
        menu.Add(Item(row.IsExpanded ? "S_balit" : "_Rozbalit", Open, "Enter"));
        if (row.Folder is not { } folder) return;
        var library = App.Current.Library;
        var tree = library.Tree;
        menu.Add(Item("_Upravit složku…", Edit, "F2"));
        if (row.Level < LibraryTree.DeepestLevel) menu.Add(Item("_Nová podsložka…", () => NewFolder(folder.Id)));
        menu.Add(Item("Nastavit _přístupové údaje…", () => new FolderLoginWindow(folder) { Owner = this }.ShowDialog(),
            isEnabled: tree.Find(folder.Id)!.AllProfiles.Any(profile => profile.Kind != ProfileKind.Web)));
        menu.Add(new Separator());
        menu.Add(MoveMenu("Nejvyšší úroveň", row.Parent, target => tree.CanMove(folder.Id, target), target => Move(folder, target)));
        AddShifts(menu);
        menu.Add(Item("Seřadit složky podle ná_zvu", () => App.Attempt(this, () => library.SortFolders(row.Parent)),
            isEnabled: tree.FoldersIn(row.Parent).Any(node => node.Folder.Order is not null)));
        menu.Add(new Separator());
        menu.Add(Item("_Smazat složku…", Delete, "Delete"));
    }

    private void AddShifts(ItemCollection menu)
    {
        menu.Add(Item("Posunout na_horu", () => Shift(-1), "Alt+↑", CanShift(-1)));
        menu.Add(Item("Posunou_t dolů", () => Shift(1), "Alt+↓", CanShift(1)));
    }

    /// <summary>„Přesunout do složky“ se složkami odsazenými jako v seznamu.</summary>
    /// <param name="none">Jak se jmenuje cíl mimo složky.</param>
    /// <param name="current">Kde položka je teď.</param>
    private MenuItem MoveMenu(string none, Guid? current, Func<Guid, bool> isAllowed, Action<Guid?> move)
    {
        var menu = new MenuItem { Header = "Přesunout do s_ložky" };
        foreach (var choice in FolderChoices.Of(App.Current.Library.Tree, none))
        {
            var target = choice.Value as Guid?;
            // Text místo řetězce: podtržítko v názvu by nabídka brala jako přístupovou klávesu.
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(choice.Level * 20, 0, 0, 0) };
            if (choice.Folder is not null) row.Children.Add(new FolderGlyph { Folder = choice.Folder, FontSize = 16, Width = 26 });
            row.Children.Add(new TextBlock { Text = choice.Title, VerticalAlignment = VerticalAlignment.Center });
            var item = Item(row, () => move(target), isEnabled: target != current && (target is not { } id || isAllowed(id)));
            AutomationProperties.SetName(item, choice.ToString());
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("_Nová složka…", () => { if (CreateFolder(null) is { } created) move(created); }));
        return menu;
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
        var (before, wasEmpty) = (List.ItemsSource, !List.HasItems);
        new ImportWindow(file, Path.GetFileName(path)) { Owner = this }.ShowDialog();
        if (ReferenceEquals(List.ItemsSource, before)) return;
        // Složky se ukládají dřív než připojení, takže by v dosud prázdném seznamu zůstala vybraná složka.
        Select(wasEmpty ? List.Items.OfType<ProfileRow>().FirstOrDefault() : null);
    }

    private void OnSettings(object sender, RoutedEventArgs e) => ShowSettings();
    private void ShowSettings() => new SettingsWindow { Owner = this }.ShowDialog();
    private void OnLock(object sender, RoutedEventArgs e) => App.Current.Lock.Lock();

    // Nová verze

    private void OnCheckUpdates(object sender, RoutedEventArgs e) => _ = App.Current.Updates.CheckAsync(isAutomatic: false);
    private void OnUpdateDownload(object sender, RoutedEventArgs e) => App.Current.Updates.Download();
    private void OnUpdateLater(object sender, RoutedEventArgs e) => App.Current.Updates.Dismiss();

    private void ShowUpdate()
    {
        var news = App.Current.Updates.News;
        Show(UpdateBar, news is not null);
        if (news is null) return;
        UpdateText.Text = news.Text;
        Show(UpdateDownload, news.Release is not null);
        UpdateLater.Content = news.Release is null ? "Zavřít" : "Později";
        ConnectionWindow.Announce(UpdateText);
    }

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    // Připojení

    private void OnConnect(object sender, RoutedEventArgs e) => Connect();
    private void OnEdit(object sender, RoutedEventArgs e) => Edit();
    private void OnDelete(object sender, RoutedEventArgs e) => Delete();

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        AddButton.ContextMenu.PlacementTarget = AddButton;
        AddButton.ContextMenu.IsOpen = true;
    }

    private void OnAddMac(object sender, RoutedEventArgs e) => Add(ProfileKind.MacScreenSharing);
    private void OnAddWindows(object sender, RoutedEventArgs e) => Add(ProfileKind.Windows);
    private void OnAddSsh(object sender, RoutedEventArgs e) => Add(ProfileKind.Ssh);
    private void OnAddWeb(object sender, RoutedEventArgs e) => Add(ProfileKind.Web);

    /// <summary>Kdo stojí na složce, chce nejspíš přidávat do ní; v editoru to jde změnit.</summary>
    private void Add(ProfileKind kind) => Add(new ProfileEditor(App.Current.Library.New(kind, SelectedHeader?.Folder?.Id), isNew: true));

    private void Duplicate()
    {
        if (Selected is { Profile: var original }) Add(new ProfileEditor(App.Current.Library.CopyOf(original), isNew: true, copyOf: original.Id));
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

    private void Connect()
    {
        if (Selected is not { Profile: var profile }) return;
        if (Texts.Limitation(profile) is not { } limitation) App.Current.Open(profile);
        else if (MessageBox.Show(this, $"{limitation}\n\nOtevřít úpravu připojení?", $"{profile.DisplayName} odsud nejde otevřít", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No)
            == MessageBoxResult.Yes) Edit();
    }

    private void Edit()
    {
        if (Selected is { } row) new ProfileEditor(row.Profile, isNew: false) { Owner = this }.ShowDialog();
        else if (SelectedHeader?.Folder is { } folder) new FolderEditor(folder, isNew: false) { Owner = this }.ShowDialog();
    }

    private void Delete()
    {
        if (Selected is { Profile: var profile })
        {
            var password = profile.Kind == ProfileKind.Web ? "" : App.Current.Logins.Of(profile) is { } login ? $"\n\nPřístupové údaje {login.Name} zůstanou." : "\n\nSmaže se i uložené heslo.";
            var transfers = App.Current.IsTransferring(profile.Id) ? "\n\nV okně Soubory se ještě něco přenáší. Zavře se a zbylé přenosy se zruší." : "";
            if (Dialog.Confirms(this, $"Smazat připojení {profile.DisplayName}?{password}{transfers}", "Smazat připojení")) App.Current.Delete(this, profile);
        }
        else if (SelectedHeader is { Folder: { } folder } header)
        {
            var tree = App.Current.Library.Tree;
            var isEmpty = header.Count == 0 && tree.FoldersIn(folder.Id).Count == 0;
            var target = header.Parent is { } parent ? $"přesune se do složky {tree.Find(parent)!.Folder.Name}" : "přesune se na nejvyšší úroveň";
            if (Dialog.Confirms(this, $"Smazat složku {folder.Name}?" + (isEmpty ? "" : $"\n\nCo je v ní, se nesmaže, {target}."), "Smazat složku")) App.Current.Delete(this, folder);
        }
    }
}
