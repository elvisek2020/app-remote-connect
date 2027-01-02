using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Soubory na serveru SSH: procházení, úpravy a přenosy.</summary>
public partial class FilesContent : ConnectionContent
{
    /// <summary>Null jen do konce konstruktoru.</summary>
    private FilesController _controller = null!;
    private readonly ObservableCollection<TransferRow> _transfers = [];
    /// <summary>Průběh se neohlašuje, obsah si ho čte sám, dokud je vidět.</summary>
    private readonly DispatcherTimer _progress = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _willShowTransfers, _isWorking, _wasShown;
    /// <summary>Jaký stav po poslední změně přenosů zná strom. Ohlašuje se jen změna, souborů můžou být tisíce.</summary>
    private TabStatus _toldStatus;
    /// <summary>Kam se odsud stahovalo naposled.</summary>
    private string? _downloads;
    /// <summary>Co má být po načtení složky vybrané: nová složka, přejmenovaný soubor, nebo odkud se uživatel vrátil.</summary>
    private string? _nameToSelect;
    private RemoteFolder? _shown;

    internal FilesContent(ConnectionProfile profile)
    {
        InitializeComponent();
        HiddenButton.IsChecked = App.Current.Settings.ShowsHiddenFiles;
        Transfers.ItemsSource = _transfers;
        Card.IsForFiles = true;
        _progress.Tick += (_, _) => { foreach (var row in _transfers.Where(row => row.Item.State == TransferState.Running)) row.Update(); };
        Start(profile, Card, Notice, SaveButton, PlaceButton, Unchecked, List);
    }

    private protected override TabKind Kind => TabKind.Files;
    internal override Size UsualSize => new(860, 620);
    internal override Size SmallestSize => new(600, 420);

    internal bool IsTransferring => _controller.Queue.IsActive;
    /// <summary>Otevřená složka není práce, o kterou by uživatel přišel.</summary>
    internal override bool HasWork => IsTransferring;

    // Připojení

    private protected override IRemoteConnection Open(ConnectionProfile profile)
    {
        var previous = _controller;
        var wasTransferring = previous?.Queue.IsActive == true;
        var controller = _controller = App.Current.CreateFiles(profile, previous);
        controller.FolderChanged += () =>
        {
            if (controller != _controller) return;
            ShowFolder();
            if (controller is { IsListing: false, Folder: not null, Problem: { } problem }) Notice.Show(problem);
        };
        if (controller.Queue != previous?.Queue)
        {
            controller.Queue.Changed += ShowTransfersSoon;
            if (wasTransferring) Notice.Show("Připojení teď vede jinam, takže se zbylé přenosy zrušily.");
            if (previous is not null) ShowTransfersSoon();
        }
        return controller;
    }

    private protected override void ShowState()
    {
        Card.IsBesideOutput = _controller.Folder is not null || IsTransferring;
        base.ShowState();
        SetTitle($"Soubory: {Profile.DisplayName}");
        DisconnectButton.IsEnabled = IsBusy;
        ShowActions();
    }

    private protected override void OnStateChanged(SessionState state)
    {
        base.OnStateChanged(state);
        if (state is SessionState.Connected) FocusWhenActive(List);
    }

    private protected override void GiveFocus(UIElement element)
    {
        // Šipky mají chodit od vybraného řádku.
        if (element == List && List.SelectedItem is { } row && List.ItemContainerGenerator.ContainerFromItem(row) is ListViewItem item) item.Focus();
        else base.GiveFocus(element);
    }

    private void OnDisconnect(object sender, RoutedEventArgs e) => App.Current.Close(_controller);

    /// <summary>O co by uživatel zavřením přišel.</summary>
    internal string Unfinished =>
        "Některé soubory se ještě nepřenesly." + string.Concat(_controller.Queue.Items.Select(item => item.Backup).OfType<RemoteBackup>().Select(backup => $"\n\n{backup.Text()}"));

    /// <summary>Totéž pro otázku, která se týká víc připojení najednou.</summary>
    internal static string UnfinishedIn(IEnumerable<ConnectionContent> contents) =>
        string.Concat(contents.OfType<FilesContent>().Where(files => files.IsTransferring).Select(files => $"\n\n{files.Profile.DisplayName}: {files.Unfinished}"));

    // V zamčené aplikaci se na ukončení ptá zamčené okno.
    internal override bool AsksToClose => IsTransferring && !App.Current.IsEnding && !App.Current.Lock.IsLocked;

    internal override bool MayClose() => !AsksToClose || Dialog.Confirms(HostWindow, $"{Unfinished}\n\nZavřít soubory a přenosy zrušit?", "Zavřít soubory");

    internal override void End()
    {
        _progress.Stop();
        _controller.Queue.CancelAll();
        base.End();
    }

    private protected override void OnPlaced()
    {
        if (_wasShown == IsShown) return;
        _wasShown = IsShown;
        // Ve skrytém obsahu se průběh nekreslil.
        ShowFolder();
        ShowTransfersSoon();
    }

    // Složka

    private bool IsConnected => _controller.State is SessionState.Connected;
    private IReadOnlyList<RemoteItem> Chosen => [.. List.SelectedItems.OfType<FileRow>().Select(row => row.Item)];

    private void ShowFolder()
    {
        var folder = _controller.Folder;
        var isBusy = _controller.IsListing || _isWorking;
        Progress.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        // Neurčitý průběh se animuje, i když není vidět.
        Progress.IsIndeterminate = isBusy && IsShown;
        if (!ReferenceEquals(folder, _shown)) ShowItems();
        // Rozepsanou cestu obnovení výpisu nesmaže.
        if (!PathField.IsKeyboardFocused) ShowPath();
        EmptyText.Text = isBusy || List.HasItems ? "" : folder is null ? _controller.Problem ?? "" : folder.Items.Count == 0 ? "Složka je prázdná" : "Jsou tu jen skryté soubory";
        ShowActions();
    }

    private void ShowItems()
    {
        var folder = _controller.Folder;
        var isSamePlace = folder?.Path == _shown?.Path;
        var hadFocus = List.IsKeyboardFocusWithin;
        var selected = isSamePlace ? Chosen.Select(item => item.Entry.Name).ToHashSet() : [];
        // Po cestě nahoru má být vybraná složka, ze které uživatel přišel.
        if (_nameToSelect is { } wanted) selected = [wanted];
        else if (!isSamePlace && folder is not null && _shown is { } left && RemotePath.Parent(left.Path) == folder.Path) selected = [left.Path[(left.Path.LastIndexOf('/') + 1)..]];
        _nameToSelect = null;
        _shown = folder;
        var showsHidden = HiddenButton.IsChecked == true;
        List<FileRow> rows = [.. (folder?.Items ?? []).Where(item => showsHidden || !item.IsHidden).Select(item => new FileRow(item))];
        List.ItemsSource = rows;
        foreach (var row in rows.Where(row => selected.Contains(row.Item.Entry.Name))) List.SelectedItems.Add(row);
        if (List.SelectedItem is null && rows.Count > 0 && !isSamePlace) List.SelectedIndex = 0;
        if (List.SelectedItem is { } first) List.ScrollIntoView(first); else if (rows.Count > 0) List.ScrollIntoView(rows[0]);
        if (hadFocus)
        {
            List.UpdateLayout();
            FocusWhenActive(List);
        }
        ShowSummary();
    }

    private void ShowPath() => PathField.Text = _controller.Folder is { } folder ? RemoteName.Shown(folder.Path) : "";

    private void ShowSummary()
    {
        var chosen = Chosen;
        var hidden = _shown is null ? 0 : _shown.Items.Count - List.Items.Count;
        Summary.Text = _shown is null ? "" : string.Join(" · ", new[]
        {
            $"Položky: {List.Items.Count}",
            hidden > 0 ? $"skryté: {hidden}" : "",
            _shown.Rejected > 0 ? $"s názvem, se kterým aplikace nepracuje: {_shown.Rejected}" : "",
            _shown.IsCut ? "složka má víc položek, než aplikace načte" : "",
            chosen.Count > 1 ? $"vybrané: {chosen.Count}, {Texts.Bytes(chosen.Where(item => item.Kind == RemoteKind.File).Sum(item => item.Entry.Size))}" : "",
        }.Where(part => part.Length > 0));
    }

    private void ShowActions()
    {
        var (isReady, chosen) = (IsConnected && _shown is not null, List.SelectedItems.Count);
        List.IsEnabled = IsConnected;
        UploadButton.IsEnabled = isReady;
        NewFolderButton.IsEnabled = isReady && !_isWorking;
        DownloadButton.IsEnabled = isReady && Chosen.Any(CanDownload);
        RenameButton.IsEnabled = isReady && !_isWorking && chosen == 1;
        DeleteButton.IsEnabled = isReady && !_isWorking && chosen > 0;
        BackButton.IsEnabled = IsConnected && _controller.CanGoBack;
        UpButton.IsEnabled = IsConnected && _controller.CanGoUp;
        PathField.IsEnabled = RefreshButton.IsEnabled = IsConnected;
    }

    /// <summary>Kam vede odkaz, zjistí až přenos.</summary>
    private static bool CanDownload(RemoteItem item) => item.Kind is RemoteKind.File or RemoteKind.Link;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowSummary();
        ShowActions();
    }

    private void OnListResized(object sender, SizeChangedEventArgs e)
    {
        // Vedle stromu může být místa jen na dva sloupce.
        var columns = ((GridView)List.View).Columns;
        var showsModified = e.NewSize.Width >= 500;
        if (showsModified != columns.Contains(ModifiedColumn)) { if (showsModified) columns.Add(ModifiedColumn); else columns.Remove(ModifiedColumn); }
        var others = columns.Where(column => column != NameColumn).Sum(column => column.ActualWidth);
        // Místo na posuvník a okraje řádku.
        NameColumn.Width = Math.Max(160, e.NewSize.Width - others - 48);
    }

    private void OnHidden(object sender, RoutedEventArgs e)
    {
        App.Current.Settings = App.Current.Settings with { ShowsHiddenFiles = HiddenButton.IsChecked == true };
        ShowItems();
        ShowFolder();
    }

    // Pohyb

    private void OnBack(object sender, RoutedEventArgs e) => _controller.Back();
    private void OnUp(object sender, RoutedEventArgs e) => _controller.Up();
    private void OnRefresh(object sender, RoutedEventArgs e) => _controller.Refresh();

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(List, source) is ListViewItem) Activate(Chosen);
    }

    /// <summary>Složku otevře, soubor nabídne ke stažení. Stažené soubory se samy neotevírají.</summary>
    private async void Activate(IReadOnlyList<RemoteItem> items)
    {
        if (!IsConnected) return;
        if (items is not [var item])
        {
            Download();
            return;
        }
        var kind = item.Kind;
        if (kind == RemoteKind.Link)
        {
            RemoteEntry? target = null;
            if (!await AttemptAsync(async () => target = await _controller.FollowAsync(item))) return;
            if (target is null)
            {
                Notice.Show($"Odkaz {item.Title} nikam nevede.");
                return;
            }
            kind = target.Kind;
        }
        if (kind == RemoteKind.Folder) _controller.Open(item.Path); else Download();
    }

    private void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        var (text, shown) = (PathField.Text, _controller.Folder is { } folder ? RemoteName.Shown(folder.Path) : "");
        List.Focus();
        ShowPath();
        if (e.Key == Key.Escape) return;
        // V ukázané cestě můžou být nahrazené znaky, takže nezměněnou nejde poslat zpátky.
        if (text == shown) _controller.Refresh(); else _controller.GoTo(text);
    }

    internal override void PreviewKey(KeyEventArgs e)
    {
        if (!IsConnected) return;
        switch (e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers)
        {
            case (Key.Left, ModifierKeys.Alt): _controller.Back(); break;
            case (Key.Up, ModifierKeys.Alt): _controller.Up(); break;
            case (Key.F5, ModifierKeys.None): _controller.Refresh(); break;
            case (Key.L, ModifierKeys.Control):
                PathField.Focus();
                PathField.SelectAll();
                break;
            case (Key.S, ModifierKeys.Control): Download(); break;
            case (Key.N, ModifierKeys.Control | ModifierKeys.Shift): NewFolder(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Enter when List.SelectedItems.Count > 0: Activate(Chosen); break;
            case Key.Back: _controller.Up(); break;
            case Key.F2: Rename(); break;
            case Key.Delete: Delete(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var isOnRow = e.CursorLeft < 0 || e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(List, source) is ListViewItem;
        var chosen = isOnRow ? Chosen : [];
        var menu = List.ContextMenu.Items;
        menu.Clear();
        if (chosen is [{ Kind: RemoteKind.Folder or RemoteKind.Link }]) menu.Add(Item("_Otevřít", () => Activate(chosen), "Enter"));
        if (chosen.Any(CanDownload)) menu.Add(Item("S_táhnout…", Download, "Ctrl+S"));
        if (chosen.Count == 1) menu.Add(Item("_Přejmenovat…", Rename, "F2", !_isWorking));
        if (chosen.Count > 0)
        {
            menu.Add(Item("_Smazat…", Delete, "Delete", !_isWorking));
            menu.Add(new Separator());
        }
        menu.Add(Item("N_ahrát…", Upload));
        menu.Add(Item("_Nová složka…", NewFolder, "Ctrl+Shift+N", !_isWorking));
        menu.Add(Item("O_bnovit", _controller.Refresh, "F5"));
    }

    private static MenuItem Item(string header, Action act, string gesture = "", bool isEnabled = true)
    {
        var item = new MenuItem { Header = header, InputGestureText = gesture, IsEnabled = isEnabled };
        item.Click += (_, _) => act();
        return item;
    }

    // Úpravy

    /// <summary>Provede práci na serveru a případnou chybu ukáže v okně.</summary>
    private async Task<bool> AttemptAsync(Func<Task> work)
    {
        _isWorking = true;
        ShowFolder();
        string? problem = null;
        try { await work(); }
        catch (RemoteFileException error) { problem = error.Message; }
        _isWorking = false;
        if (HasEnded) return false;
        ShowFolder();
        if (problem is not null) Notice.Show(problem);
        return problem is null;
    }

    private void OnNewFolder(object sender, RoutedEventArgs e) => NewFolder();
    private void OnRename(object sender, RoutedEventArgs e) => Rename();
    private void OnDelete(object sender, RoutedEventArgs e) => Delete();

    private async void NewFolder()
    {
        if (!NewFolderButton.IsEnabled) return;
        var window = new FileNameWindow("Nová složka", "Vytvořit", "") { Owner = HostWindow };
        if (window.ShowDialog() != true) return;
        _nameToSelect = window.ChosenName;
        if (!await AttemptAsync(() => _controller.CreateFolderAsync(window.ChosenName))) _nameToSelect = null;
    }

    private async void Rename()
    {
        if (!RenameButton.IsEnabled || Chosen is not [var item]) return;
        var window = new FileNameWindow("Přejmenovat", "Přejmenovat", item.Entry.Name) { Owner = HostWindow };
        if (window.ShowDialog() != true || window.ChosenName == item.Entry.Name) return;
        _nameToSelect = window.ChosenName;
        if (!await AttemptAsync(() => _controller.RenameAsync(item, window.ChosenName))) _nameToSelect = null;
    }

    private async void Delete()
    {
        if (!DeleteButton.IsEnabled) return;
        var items = Chosen;
        List<RemoteItem> full = [];
        if (items.Any(item => item.Kind == RemoteKind.Folder) && !await AttemptAsync(async () =>
        {
            foreach (var folder in items.Where(item => item.Kind == RemoteKind.Folder)) if (!await _controller.IsEmptyAsync(folder)) full.Add(folder);
        })) return;
        var what = items switch
        {
            [{ Kind: RemoteKind.Folder } item] => $"Smazat složku {item.Title}?",
            [{ Kind: RemoteKind.Link } item] => $"Smazat odkaz {item.Title}? To, kam vede, zůstane.",
            [var item] => $"Smazat soubor {item.Title}?",
            _ => $"Smazat vybrané položky ({items.Count})?",
        };
        var contents = full switch
        {
            [] => "",
            [_] when items.Count == 1 => "\n\nSložka není prázdná. Smaže se i všechno, co v ní je.",
            _ => $"\n\nNěkteré složky nejsou prázdné a smaže se i všechno, co v nich je: {string.Join(", ", full.Take(5).Select(item => item.Title))}{(full.Count > 5 ? $" a další ({full.Count - 5})" : "")}.",
        };
        if (!Dialog.Confirms(HostWindow, $"{what}{contents}\n\nZe serveru to zmizí natrvalo.", "Smazat ze serveru")) return;
        await AttemptAsync(() => _controller.DeleteAsync(items, withContents: full.Count > 0));
    }

    // Přenosy

    private void OnUpload(object sender, RoutedEventArgs e) => Upload();
    private void OnDownload(object sender, RoutedEventArgs e) => Download();

    private void Upload()
    {
        if (_shown is not { } folder) return;
        var dialog = new OpenFileDialog { Title = "Vyber soubory k nahrání", Multiselect = true };
        if (dialog.ShowDialog(HostWindow) == true) _controller.Queue.Upload(dialog.FileNames, folder.Path);
    }

    private void Download()
    {
        List<RemoteItem> items = [.. Chosen.Where(CanDownload)];
        if (items.Count == 0) return;
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var dialog = new OpenFolderDialog { Title = "Kam soubory uložit" };
        if (_downloads is not null || Directory.Exists(standard)) dialog.InitialDirectory = _downloads ?? standard;
        if (dialog.ShowDialog(HostWindow) != true) return;
        _downloads = dialog.FolderName;
        _controller.Queue.Download(items, dialog.FolderName);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = IsConnected && _shown is not null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (IsConnected && _shown is { } folder && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths) _controller.Queue.Upload(paths, folder.Path);
    }

    /// <summary>U malých souborů se fronta mění mnohokrát za sebou, překreslit ji stačí jednou.</summary>
    private void ShowTransfersSoon()
    {
        if (_willShowTransfers) return;
        _willShowTransfers = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _willShowTransfers = false;
            if (HasEnded) return;
            // Na otázku, co s existujícím souborem, upozorní i skrytá záložka.
            TellChanged();
            if (_toldStatus != Status)
            {
                _toldStatus = Status;
                App.Current.TellSessionsChanged();
            }
            if (IsShown) ShowTransfers(); else _progress.Stop();
        });
    }

    private void ShowTransfers()
    {
        var queue = _controller.Queue;
        if (!queue.Items.SequenceEqual(_transfers.Select(row => row.Item)))
        {
            var known = _transfers.ToDictionary(row => row.Item);
            _transfers.Clear();
            foreach (var item in queue.Items) _transfers.Add(known.GetValueOrDefault(item) ?? new(item));
        }
        foreach (var row in _transfers) row.Update();
        _progress.IsEnabled = queue.IsActive;
        TransferPanel.Visibility = queue.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var (done, failed) = (queue.Items.Count(item => item.State == TransferState.Done), queue.Items.Count(item => item.State == TransferState.Failed));
        TransferSummary.Text = $"{(queue.IsActive ? "Přenáším" : "Přenosy")}: hotovo {done} z {queue.Items.Count}{(failed > 0 ? $", nepovedlo se {failed}" : "")}";
        CancelAllButton.Visibility = queue.IsActive ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = queue.Items.Any(item => item.IsFinished);
        ShowConflict(queue.Conflict);
        if (queue.Items.FirstOrDefault(item => item.State is TransferState.Running or TransferState.Asking) is { } current) Transfers.ScrollIntoView(_transfers.First(row => row.Item == current));
    }

    private void ShowConflict(TransferConflict? conflict)
    {
        var isNew = conflict is not null && !ReferenceEquals(ConflictBar.Tag, conflict);
        ConflictBar.Tag = conflict;
        ConflictBar.Visibility = conflict is null ? Visibility.Collapsed : Visibility.Visible;
        if (conflict is null || !isNew) return;
        var where = conflict.Transfer.IsUpload ? "Na serveru" : "V cílové složce";
        ConflictText.Text = conflict.CanReplace ? $"{where} už soubor {conflict.Transfer.Title} je. Co s ním?" : $"{where} už je složka s názvem {conflict.Transfer.Title}. Přepsat ji souborem nejde.";
        ReplaceButton.Visibility = conflict.CanReplace ? Visibility.Visible : Visibility.Collapsed;
        ForAll.IsChecked = false;
        ConnectionWindow.Announce(ConflictText);
    }

    private void OnReplace(object sender, RoutedEventArgs e) => Answer(ConflictAnswer.Replace);
    private void OnKeepBoth(object sender, RoutedEventArgs e) => Answer(ConflictAnswer.KeepBoth);
    private void OnSkip(object sender, RoutedEventArgs e) => Answer(ConflictAnswer.Skip);

    private void Answer(ConflictAnswer answer)
    {
        if (ConflictBar.Tag is TransferConflict conflict) _controller.Queue.Answer(conflict, answer, ForAll.IsChecked == true);
    }

    private void OnTransferAction(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not TransferRow { Item: var item }) return;
        if (item.CanRetry) _controller.Queue.Retry(item); else _controller.Queue.Cancel(item);
    }

    private void OnCancelAll(object sender, RoutedEventArgs e) => _controller.Queue.CancelAll();
    private void OnClear(object sender, RoutedEventArgs e) => _controller.Queue.RemoveFinished();
}
