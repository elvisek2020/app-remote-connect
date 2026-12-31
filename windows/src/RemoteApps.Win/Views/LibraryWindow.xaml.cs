using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Záhlaví složky v seznamu.</summary>
/// <param name="Folder">Null jsou připojení bez složky.</param>
public sealed record FolderRow(Folder? Folder, int Count, bool IsExpanded)
{
    /// <summary>Pod čím si sbalení pamatuje <see cref="Settings"/>.</summary>
    public Guid Id => Folder?.Id ?? Guid.Empty;
    public string Title => Folder?.Name ?? "Bez složky";
    public string Chevron => IsExpanded ? "\uE70D" : "\uE76C";

    /// <summary>Tohle přečte čtečka obrazovky.</summary>
    public override string ToString() => $"{Title}, {(Folder is null ? "skupina" : "složka")}, připojení: {Count}, {(IsExpanded ? "rozbaleno" : "sbaleno")}";
}

/// <summary>Řádek seznamu připojení.</summary>
/// <param name="IsInGroup">Seznam má složky, takže připojení je odsazené pod záhlavím.</param>
public sealed record ProfileRow(ConnectionProfile Profile, bool IsConnected, bool IsInGroup)
{
    public Thickness Indent => new(IsInGroup ? 28 : 4, 8, 4, 8);
    public string Title => Profile.DisplayName;
    public string Detail
    {
        get
        {
            var server = Profile.Port == Profile.Kind.DefaultPort() ? Profile.Host : Profile.Endpoint.ToString();
            var text = Profile.Username.Length == 0 ? server : $"{Profile.Username} na {server}";
            return Texts.Limitation(Profile) is null ? text : text + " přes SSH";
        }
    }
    public string Note => Texts.Limitation(Profile) is null ? "" : "SSH tunel zatím umí jen aplikace pro Mac, iPad a iPhone";
    public Visibility NoteVisibility => Note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string Status => IsConnected ? "Připojeno" : "";
    public string Glyph => Profile.Kind switch
    {
        ProfileKind.Windows => "\uE977",
        ProfileKind.Ssh => "\uE756",
        _ => "\uE7F8",
    };

    /// <summary>Tohle přečte čtečka obrazovky.</summary>
    public override string ToString() => string.Join(", ", new[] { Title, Detail, Note, Status }.Where(part => part.Length > 0));
}

public partial class LibraryWindow : Window
{
    /// <summary>V nižším okně by pruh s obrázkem vzal místo seznamu.</summary>
    private const double LowestWithBanner = 540;

    /// <summary>Seznam se obnovil, když bylo okno na pozadí; fokus dostane až s návratem uživatele.</summary>
    private bool _needsFocus;

    public LibraryWindow()
    {
        InitializeComponent();
        Refresh();
        App.Current.Profiles.Changed += Refresh;
        App.Current.Folders.Changed += Refresh;
        App.Current.SessionsChanged += Refresh;
        Closed += (_, _) =>
        {
            App.Current.Profiles.Changed -= Refresh;
            App.Current.Folders.Changed -= Refresh;
            App.Current.SessionsChanged -= Refresh;
        };
        Loaded += (_, _) => FocusSelection();
        Activated += (_, _) => { if (_needsFocus) FocusSelection(); };
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ShowBanner();
    }

    private void ShowBanner() => Banner.Visibility = List.HasItems && ActualHeight >= LowestWithBanner ? Visibility.Visible : Visibility.Collapsed;

    private ProfileRow? Selected => List.SelectedItem as ProfileRow;
    private FolderRow? SelectedFolder => List.SelectedItem as FolderRow;

    /// <summary>Záhlaví a pod nimi připojení. Bez složek jen připojení. Složka, která tu není, znamená bez složky.</summary>
    private static List<object> Rows()
    {
        var app = App.Current;
        var folders = app.Folders.Folders;
        var collapsed = app.Settings.CollapsedFolders ?? [];
        var groups = app.Profiles.Profiles.ToLookup(profile => profile.Folder is { } id && app.Folders.Find(id) is not null ? id : Guid.Empty);
        List<object> rows = [];
        void Add(Folder? folder)
        {
            var id = folder?.Id ?? Guid.Empty;
            var profiles = groups[id].ToList();
            if (folder is null && profiles.Count == 0) return;
            var isExpanded = folders.Count == 0 || !collapsed.Contains(id);
            if (folders.Count > 0) rows.Add(new FolderRow(folder, profiles.Count, isExpanded));
            if (isExpanded) rows.AddRange(profiles.Select(profile => new ProfileRow(profile, app.IsConnected(profile.Id), folders.Count > 0)));
        }
        foreach (var folder in folders) Add(folder);
        Add(null);
        return rows;
    }

    private void Refresh()
    {
        var app = App.Current;
        var rows = Rows();
        if (List.ItemsSource is not List<object> old || !old.SequenceEqual(rows))
        {
            // Fokus okna, ne klávesnice: ta je v okně relace, ale po návratu mají šipky fungovat dál.
            var hadFocus = _needsFocus || FocusManager.GetFocusedElement(this) is ListBoxItem;
            var selected = Counterpart(List.SelectedItem, rows);
            List.ItemsSource = rows;
            List.SelectedItem = selected ?? rows.Find(row => row is ProfileRow) ?? rows.FirstOrDefault();
            var isEmpty = rows.Count == 0;
            Empty.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            List.Visibility = EditButton.Visibility = DeleteButton.Visibility = ConnectButton.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
            ExportItem.IsEnabled = !isEmpty;
            ShowBanner();
            // Prázdný seznam změnu výběru neohlásí.
            ShowSelection();
            if (hadFocus && IsActive) FocusSelection(); else _needsFocus = hadFocus;
        }
        List<string> unreadable = [.. app.Folders.UnreadableFiles, .. app.Profiles.UnreadableFiles];
        Unreadable.Text = unreadable.Count == 0 ? "" : $"Nešlo načíst: {string.Join(", ", unreadable)}";
    }

    /// <summary>Tentýž řádek v novém seznamu. Připojení ve sbalené složce zastoupí její záhlaví.</summary>
    private static object? Counterpart(object? row, List<object> rows) => row switch
    {
        FolderRow folder => rows.Find(other => other is FolderRow { Id: var id } && id == folder.Id),
        ProfileRow { Profile.Id: var id } => rows.Find(other => other is ProfileRow known && known.Profile.Id == id)
            ?? (App.Current.Find(id) is { } hidden ? HeaderOf(hidden, rows) : null),
        _ => null,
    };

    private static FolderRow? HeaderOf(ConnectionProfile profile, List<object> rows)
    {
        var headers = rows.OfType<FolderRow>().ToList();
        return headers.Find(header => header.Id == profile.Folder) ?? headers.Find(header => header.Folder is null);
    }

    /// <summary>Šipky mají chodit od vybraného řádku, ne od začátku seznamu.</summary>
    private void FocusSelection()
    {
        _needsFocus = false;
        if (!List.IsVisible)
        {
            FirstTile.Focus();
            return;
        }
        List.UpdateLayout();
        if (List.ItemContainerGenerator.ContainerFromItem(List.SelectedItem) is ListBoxItem item) item.Focus(); else List.Focus();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSelection();

    private void ShowSelection()
    {
        ConnectButton.IsEnabled = ConnectItem.IsEnabled = MoveItem.IsEnabled = Selected is not null;
        // Skupina bez složky nic, co by šlo upravit nebo smazat, nemá.
        EditButton.IsEnabled = EditItem.IsEnabled = DeleteButton.IsEnabled = DeleteItem.IsEnabled = Selected is not null || SelectedFolder?.Folder is not null;
        var what = SelectedFolder is null ? "připojení" : "složku";
        AutomationProperties.SetName(EditButton, $"Upravit {what}");
        AutomationProperties.SetName(DeleteButton, $"Smazat {what}");
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(List, source) is not ListBoxItem) return;
        // Šipka u složky přepíná už jedním klepnutím.
        if (SelectedFolder is not null && _isChevronPressed) return;
        Open();
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: Open(); break;
            case Key.F2: Edit(); break;
            case Key.Delete: Delete(); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Šipky vlevo a vpravo a mezerník by si seznam vzal pro sebe. U složek fungují jako ve stromu.</summary>
    private void OnListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key, List.SelectedItem)
        {
            case (Key.Space, FolderRow row): SetExpanded(row, !row.IsExpanded); break;
            case (Key.Left, FolderRow row): SetExpanded(row, false); break;
            case (Key.Right, FolderRow row): SetExpanded(row, true); break;
            case (Key.Left, ProfileRow { IsInGroup: true } row):
                List.SelectedItem = HeaderOf(row.Profile, (List<object>)List.ItemsSource);
                List.ScrollIntoView(List.SelectedItem);
                FocusSelection();
                break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Připojí se, složku sbalí nebo rozbalí.</summary>
    private void Open()
    {
        if (SelectedFolder is { } folder) SetExpanded(folder, !folder.IsExpanded); else Connect();
    }

    // Složky

    /// <summary>Poslední stisk myši patřil šipce u složky.</summary>
    private bool _isChevronPressed;

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        _isChevronPressed = false;
        base.OnPreviewMouseDown(e);
    }

    private void OnChevron(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not FolderRow row) return;
        e.Handled = _isChevronPressed = true;
        List.SelectedItem = row;
        SetExpanded(row, !row.IsExpanded);
        FocusSelection();
    }

    private void OnToggle(object sender, RoutedEventArgs e) => Open();

    private void SetExpanded(FolderRow row, bool isExpanded)
    {
        if (row.IsExpanded == isExpanded) return;
        SetExpanded(row.Id, isExpanded);
    }

    private void SetExpanded(Guid folder, bool isExpanded)
    {
        var app = App.Current;
        // Smazané složky se při té příležitosti zapomenou.
        var collapsed = (app.Settings.CollapsedFolders ?? []).Where(id => id != folder && (id == Guid.Empty || app.Folders.Find(id) is not null));
        app.Settings = app.Settings with { CollapsedFolders = isExpanded ? [.. collapsed] : [.. collapsed, folder] };
        Refresh();
    }

    private void OnNewFolder(object sender, RoutedEventArgs e)
    {
        if (NewFolder() is not { } folder) return;
        List.SelectedItem = List.Items.OfType<FolderRow>().FirstOrDefault(row => row.Id == folder);
        List.ScrollIntoView(List.SelectedItem);
        FocusSelection();
    }

    private Guid? NewFolder()
    {
        var editor = new FolderEditor(new(), isNew: true) { Owner = this };
        return editor.ShowDialog() == true ? editor.FolderId : null;
    }

    private void OnListMenuOpened(object sender, RoutedEventArgs e)
    {
        var folder = SelectedFolder;
        static Visibility Visible(bool isVisible) => isVisible ? Visibility.Visible : Visibility.Collapsed;
        ConnectItem.Visibility = MoveItem.Visibility = Visible(folder is null);
        ToggleItem.Visibility = Visible(folder is not null);
        ToggleItem.Header = folder is { IsExpanded: true } ? "S_balit" : "_Rozbalit";
        EditItem.Header = folder is null ? "_Upravit" : "_Upravit složku";
        DeleteItem.Header = folder is null ? "_Smazat" : "_Smazat složku";
        MoveItem.Items.Clear();
        if (Selected?.Profile is not { } profile) return;

        var folders = App.Current.Folders.Folders;
        var current = folders.FirstOrDefault(known => known.Id == profile.Folder);
        foreach (var target in folders)
        {
            // Podtržítko v názvu by nabídka brala jako přístupovou klávesu.
            Add(target.Name.Replace("_", "__"), () => Move(profile, target.Id), target == current, new FolderGlyph { Folder = target, FontSize = 16 });
        }
        if (folders.Count > 0)
        {
            Add("_Bez složky", () => Move(profile, null), current is null, null);
            MoveItem.Items.Add(new Separator());
        }
        Add("_Nová složka…", () => { if (NewFolder() is { } created) Move(profile, created); }, false, null);

        void Add(string title, Action act, bool isCurrent, FolderGlyph? glyph)
        {
            // Zaškrtnutí by místo zabralo ikoně, proto je současná složka jen nedostupná.
            var item = new MenuItem { Header = title, Icon = glyph, IsEnabled = !isCurrent };
            item.Click += (_, _) => act();
            MoveItem.Items.Add(item);
        }
    }

    private void Move(ConnectionProfile profile, Guid? folder) => App.Attempt(this, () => App.Current.Profiles.Save(profile with { Folder = folder }));

    // Export a import

    private void OnMore(object sender, RoutedEventArgs e)
    {
        MoreButton.ContextMenu.PlacementTarget = MoreButton;
        MoreButton.ContextMenu.IsOpen = true;
    }

    private void OnExport(object sender, RoutedEventArgs e) => new ExportWindow { Owner = this }.ShowDialog();

    private void OnImport(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Vyber soubor s připojeními", Filter = $"Připojení RemoteApps|*{ExportFile.Extension}|Všechny soubory|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        ExportFile file;
        try { file = ExportFile.ReadFile(dialog.FileName); }
        catch (Exception error) when (error is ExportException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, "Soubor nejde otevřít", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var (before, wasEmpty) = (List.ItemsSource, !List.HasItems);
        new ImportWindow(file, dialog.SafeFileName) { Owner = this }.ShowDialog();
        if (ReferenceEquals(List.ItemsSource, before)) return;
        // Složky se ukládají dřív než připojení, takže by v dosud prázdném seznamu zůstala vybraná složka.
        if (wasEmpty && List.Items.OfType<ProfileRow>().FirstOrDefault() is { } first) List.SelectedItem = first;
        List.ScrollIntoView(List.SelectedItem);
        FocusSelection();
    }

    // Připojení

    private void OnConnect(object sender, RoutedEventArgs e) => Connect();
    private void OnEdit(object sender, RoutedEventArgs e) => Edit();
    private void OnDelete(object sender, RoutedEventArgs e) => Delete();
    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        AddButton.ContextMenu.PlacementTarget = AddButton;
        AddButton.ContextMenu.IsOpen = true;
    }

    private void OnAddMac(object sender, RoutedEventArgs e) => Add(ProfileKind.MacScreenSharing);
    private void OnAddWindows(object sender, RoutedEventArgs e) => Add(ProfileKind.Windows);
    private void OnAddSsh(object sender, RoutedEventArgs e) => Add(ProfileKind.Ssh);

    private void Add(ProfileKind kind)
    {
        // Kdo stojí na složce, chce nejspíš přidávat do ní; v editoru to jde změnit.
        var editor = new ProfileEditor(ConnectionProfile.Create(kind) with { Folder = SelectedFolder?.Folder?.Id }, isNew: true) { Owner = this };
        if (editor.ShowDialog() != true) return;
        if (App.Current.Find(editor.ProfileId) is { } added && HeaderOf(added, (List<object>)List.ItemsSource) is { } header) SetExpanded(header, true);
        // Připojit se má to, co uživatel právě přidal.
        List.SelectedItem = List.Items.OfType<ProfileRow>().FirstOrDefault(row => row.Profile.Id == editor.ProfileId);
        List.ScrollIntoView(List.SelectedItem);
        FocusSelection();
    }

    private void Connect()
    {
        if (Selected is not { Profile: var profile }) return;
        if (Texts.Limitation(profile) is { } limitation)
            MessageBox.Show(this, limitation, $"{profile.DisplayName} zatím nejde otevřít", MessageBoxButton.OK, MessageBoxImage.Information);
        else App.Current.Open(profile);
    }

    private void Edit()
    {
        if (Selected is { } row) new ProfileEditor(row.Profile, isNew: false) { Owner = this }.ShowDialog();
        else if (SelectedFolder?.Folder is { } folder) new FolderEditor(folder, isNew: false) { Owner = this }.ShowDialog();
    }

    private void Delete()
    {
        if (Selected is { Profile: var profile })
        {
            if (Confirms($"Smazat připojení {profile.DisplayName}?\n\nSmaže se i uložené heslo.", "Smazat připojení")) App.Current.Delete(this, profile);
        }
        else if (SelectedFolder is { Folder: { } folder, Count: var count }
            && Confirms($"Smazat složku {folder.Name}?" + (count == 0 ? "" : "\n\nPřipojení v ní se nesmažou, jen zůstanou bez složky."), "Smazat složku"))
        {
            App.Current.Delete(this, folder);
        }
    }

    private bool Confirms(string question, string title) =>
        MessageBox.Show(this, question, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
}
