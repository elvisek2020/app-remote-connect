using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

// Přehled: co je ve složce vybrané ve stromu. Řádek má vlastní výběr, strom se za ním nehýbe.
public partial class LibraryWindow
{
    /// <summary>V užším přehledu sloupec chybí, aby zbylo místo na název.</summary>
    private const double WidthForState = 460, WidthForAccount = 640, WidthForKind = 860;

    private Place _place;

    private object? TableRow => Table.SelectedItem;

    private void ShowOverview(LibraryTree tree)
    {
        // Smazanou složku zastoupí kořen.
        if (_place.Folder is { } folder && tree.Find(folder) is null || _place.Section == SectionKind.Favorites && tree.Favorites.Count == 0) _place = default;
        var rows = LibraryRows.Of(App.Current, tree, _place);
        if (Table.ItemsSource is not List<object> old || !old.SequenceEqual(rows))
        {
            var hadFocus = Table.IsKeyboardFocusWithin;
            var selected = Same(Table.SelectedItem, rows);
            Table.ItemsSource = rows;
            Table.SelectedItem = selected;
            if (hadFocus) FocusOverview();
        }
        PlaceTitle.Text = LibraryRows.Title(tree, _place);
        ShowPath(tree);
        NothingHere.Text = rows.Count == 0 && _place != default ? "Prázdná složka" : "";
        ShowActions();
    }

    /// <summary>Cesta od kořene, po které jde vrátit se výš.</summary>
    private void ShowPath(LibraryTree tree)
    {
        PlacePath.Inlines.Clear();
        foreach (var above in LibraryRows.Above(tree, _place))
        {
            if (PlacePath.Inlines.Count > 0) PlacePath.Inlines.Add(new Run("  ›  "));
            var link = new Hyperlink(new Run(above == default ? "Připojení" : LibraryRows.Title(tree, above))) { TextDecorations = null };
            link.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
            link.Click += (_, _) => GoTo(above);
            PlacePath.Inlines.Add(link);
        }
        Show(PlacePath, PlacePath.Inlines.Count > 0);
    }

    /// <summary>Ukáže jiné místo a vybere ho i ve stromu.</summary>
    private void GoTo(Place place)
    {
        var tree = App.Current.Library.Tree;
        var left = _place;
        if (place.Folder is { } folder && List.Items.Count > 0 && !IsSearching && !App.Current.Settings.ShowsOnlyFavorites) Uncover(tree.Find(folder)?.Parent, keepsPlace: true);
        _isRefreshing = true;
        List.SelectedItem = Rows.Find(row => row is HeaderRow header && header.Folder?.Id == place.Folder && (place.Section ?? SectionKind.Folder) == header.Kind && place != default);
        if (List.SelectedItem is { } shown) List.ScrollIntoView(shown);
        _isRefreshing = false;
        _place = place;
        ShowOverview(tree);
        // Po cestě nahoru má být vybraná složka, ze které uživatel přišel.
        Table.SelectedItem = ((List<object>)Table.ItemsSource).Find(row => row is HeaderRow { Folder: { } inner } && inner.Id == left.Folder) ?? (Table.HasItems ? Table.Items[0] : null);
        FocusOverview();
    }

    private void FocusOverview()
    {
        if (Empty.IsVisible)
        {
            FirstTile.Focus();
            return;
        }
        if (Table.SelectedItem is null && Table.HasItems) Table.SelectedIndex = 0;
        FocusRow(Table);
    }

    private void OnTableSelectionChanged(object sender, SelectionChangedEventArgs e) => ShowActions();

    /// <summary>Tlačítka nad tabulkou patří vybranému řádku, a když žádný není, zobrazené složce.</summary>
    private object? ActionRow => TableRow ?? (_place.Folder is { } folder ? Rows.Find(row => row is HeaderRow { Folder: { } known } && known.Id == folder) : null);

    private void ShowActions()
    {
        var row = ActionRow;
        ConnectButton.Content = TableRow is HeaderRow ? "_Otevřít" : OpenTitle((TableRow as ProfileRow)?.Profile);
        ConnectButton.IsEnabled = TableRow is not null;
        EditButton.IsEnabled = DeleteButton.IsEnabled = row is ProfileRow or HeaderRow { Folder: not null };
        var what = row is HeaderRow ? "složku" : "připojení";
        AutomationProperties.SetName(EditButton, $"Upravit {what}");
        AutomationProperties.SetName(DeleteButton, $"Smazat {what}");
    }

    private void OnConnect(object sender, RoutedEventArgs e) => OpenTableRow();
    private void OnEdit(object sender, RoutedEventArgs e) => Edit(ActionRow);
    private void OnDelete(object sender, RoutedEventArgs e) => Delete(ActionRow);

    private void OpenTableRow()
    {
        if (TableRow is HeaderRow { Folder: { } folder }) GoTo(Place.In(folder.Id)); else Connect(TableRow as ProfileRow);
    }

    private void OnTableDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Table, source) is ListViewItem) OpenTableRow();
    }

    private void OnTablePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ShiftsRow(e, TableRow)) return;
        if (e.Key != Key.Back || Keyboard.Modifiers != ModifierKeys.None || _place == default) return;
        GoTo(LibraryRows.Above(App.Current.Library.Tree, _place)[^1]);
        e.Handled = true;
    }

    private void OnTableResized(object sender, SizeChangedEventArgs e)
    {
        var columns = ((GridView)Table.View).Columns;
        GridViewColumn[] wanted = [NameColumn, AddressColumn,
            .. Wide(AccountColumn, WidthForAccount), .. Wide(KindColumn, WidthForKind), .. Wide(StateColumn, WidthForState)];
        if (!columns.SequenceEqual(wanted))
        {
            columns.Clear();
            foreach (var column in wanted) columns.Add(column);
        }
        AddressColumn.Width = Math.Clamp(Math.Round(e.NewSize.Width * 0.25), 130, 280);
        // Název dostane, co zbude. Navíc je místo na posuvník a okraje řádku.
        NameColumn.Width = Math.Max(120, e.NewSize.Width - wanted.Skip(1).Sum(column => column.Width) - 40);

        IEnumerable<GridViewColumn> Wide(GridViewColumn column, double width) => e.NewSize.Width >= width ? [column] : [];
    }
}
