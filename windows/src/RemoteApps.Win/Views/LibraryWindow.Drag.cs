using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

// Přetahování řádků myší. Celé se odehrává v okně, takže stačí zachycená myš a přetahování Windows (OLE) není potřeba.
// Totéž jde i bez myši: místní nabídkou a Alt+šipkami.
public partial class LibraryWindow
{
    /// <summary>Kam by položka spadla.</summary>
    /// <param name="Row">Číslo řádku, u kterého je značka.</param>
    /// <param name="Edge">Null je rámeček kolem řádku, jinak čára nad ním (false), nebo pod ním (true).</param>
    /// <param name="Indent">Odsazení čáry podle úrovně.</param>
    /// <param name="Hint">Co se stane, slovy; bez <paramref name="Drop"/> proč to nejde.</param>
    /// <param name="Expands">Sbalená složka, která se po chvíli rozbalí.</param>
    private sealed record Spot(int Row, bool? Edge, double Indent, string Hint, Action? Drop, HeaderRow? Expands = null);

    /// <summary>Jak blízko u kraje se seznam začne posouvat.</summary>
    private const double ScrollZone = 28;
    private static readonly TimeSpan ExpandsAfter = TimeSpan.FromMilliseconds(800);

    private readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    /// <summary>Řádek pod stisknutým tlačítkem, dokud se neví, jestli jde o tažení.</summary>
    private object? _pressed;
    private Point _pressedAt;
    private object? _dragged;
    private Spot? _spot;
    /// <summary>Nad kterou složkou myš stojí a odkdy.</summary>
    private (Guid Folder, DateTime Since)? _hovered;

    /// <summary>Kde na řádku začíná ikona, takže je z čáry vidět, na kterou úroveň položka spadne.</summary>
    private double IndentOf(object row) => 8 + (row is HeaderRow header ? header.Depth : ((ProfileRow)row).Depth) * List.Step;

    private void OnListPressed(object sender, MouseButtonEventArgs e)
    {
        var row = e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(List, source) is ListBoxItem item ? item.DataContext : null;
        // Filtr i hledání ukazují připojení podle názvu, takže v nich pořadí měnit nejde.
        _pressed = !App.Current.Settings.ShowsOnlyFavorites && !IsSearching && row is ProfileRow or HeaderRow { Folder: not null } ? row : null;
        _pressedAt = e.GetPosition(List);
    }

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressed is not { } row) return;
        if (e.LeftButton != MouseButtonState.Pressed || _isChevronPressed)
        {
            _pressed = null;
            return;
        }
        var moved = e.GetPosition(List) - _pressedAt;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        BeginDrag(row);
        e.Handled = true;
    }

    private void BeginDrag(object row)
    {
        _pressed = null;
        _hovered = null;
        // Seznam by při tažení posouval výběr; zachycením myši jinde o ni přijde.
        List.SelectedItem = row;
        DragTitle.Text = row is ProfileRow profile ? profile.Title : ((HeaderRow)row).Title;
        DropLayer.Visibility = Visibility.Visible;
        if (!DropLayer.CaptureMouse())
        {
            DropLayer.Visibility = Visibility.Collapsed;
            return;
        }
        _dragged = row;
        PreviewKeyDown += OnDragKeyDown;
        _dragTimer.Start();
        ShowSpot();
    }

    private void EndDrag()
    {
        if (_dragged is null) return;
        _dragged = null;
        _spot = null;
        _dragTimer.Stop();
        PreviewKeyDown -= OnDragKeyDown;
        DropLayer.Visibility = Visibility.Collapsed;
        Mouse.OverrideCursor = null;
        DropLayer.ReleaseMouseCapture();
    }

    private void OnDragKeyDown(object sender, KeyEventArgs e)
    {
        // Esc tažení zruší a ostatní klávesy by zatím měnily seznam pod rukama.
        e.Handled = true;
        if (e.Key == Key.Escape) EndDrag();
    }

    private void FinishDrag()
    {
        var spot = _spot;
        EndDrag();
        if (spot?.Drop is not { } drop) return;
        App.Attempt(this, drop);
        Select(null);
    }

    /// <summary>U kraje se seznam posouvá, nad sbalenou složkou se po chvíli rozbalí.</summary>
    private void OnDragTick(object? sender, EventArgs e)
    {
        var y = Mouse.GetPosition(List).Y;
        if (Scroller(List) is { } scroller)
        {
            if (y < ScrollZone && scroller.VerticalOffset > 0) scroller.LineUp();
            else if (y > List.ActualHeight - ScrollZone && scroller.VerticalOffset < scroller.ScrollableHeight) scroller.LineDown();
        }
        var target = _spot?.Expands;
        if (target?.Folder is not { } folder) _hovered = null;
        else if (_hovered is not { } hovered || hovered.Folder != folder.Id) _hovered = (folder.Id, DateTime.UtcNow);
        else if (DateTime.UtcNow - hovered.Since > ExpandsAfter)
        {
            _hovered = null;
            SetExpanded(target, true);
        }
        List.UpdateLayout();
        ShowSpot();
    }

    private static ScrollViewer? Scroller(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if ((child as ScrollViewer ?? Scroller(child)) is { } found) return found;
        }
        return null;
    }

    // Značka

    private void ShowSpot()
    {
        if (_dragged is null) return;
        var mouse = Mouse.GetPosition(DropLayer);
        _spot = SpotUnder(mouse.Y);
        Mouse.OverrideCursor = _spot?.Drop is null ? Cursors.No : Cursors.Hand;
        DropFrame.Visibility = _spot is { Drop: not null, Edge: null } ? Visibility.Visible : Visibility.Hidden;
        DropLine.Visibility = _spot is { Drop: not null, Edge: not null } ? Visibility.Visible : Visibility.Hidden;
        if (_spot is { Drop: not null } spot && BoundsOf(spot.Row) is { } bounds)
        {
            var mark = spot.Edge is null ? DropFrame : DropLine;
            Canvas.SetLeft(mark, bounds.Left + spot.Indent);
            mark.Width = Math.Max(0, bounds.Width - spot.Indent);
            if (spot.Edge is { } isBelow) Canvas.SetTop(mark, Math.Clamp((isBelow ? bounds.Bottom : bounds.Top) - mark.Height / 2, 0, DropLayer.ActualHeight - mark.Height));
            else
            {
                Canvas.SetTop(mark, bounds.Top);
                mark.Height = bounds.Height;
            }
        }
        DragHint.Text = _spot?.Hint ?? "";
        Show(DragHint, _spot is not null);
        DragLabel.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(DragLabel, Math.Clamp(mouse.X + 16, 0, Math.Max(0, DropLayer.ActualWidth - DragLabel.DesiredSize.Width)));
        // U spodního kraje je popisek nad myší, aby nezakrýval cíl.
        var top = mouse.Y + 20;
        Canvas.SetTop(DragLabel, top + DragLabel.DesiredSize.Height > DropLayer.ActualHeight ? mouse.Y - DragLabel.DesiredSize.Height - 12 : top);
    }

    /// <summary>Kde je řádek vidět, nebo null.</summary>
    private Rect? BoundsOf(int row) => List.ItemContainerGenerator.ContainerFromIndex(row) is ListBoxItem { IsVisible: true } item
        ? item.TransformToVisual(DropLayer).TransformBounds(new(item.RenderSize)) : null;

    private Spot? SpotUnder(double y)
    {
        var rows = Rows;
        for (var index = 0; index < rows.Count; index++)
        {
            if (BoundsOf(index) is not { } bounds || y > bounds.Bottom) continue;
            return SpotAt(index, Math.Clamp((y - bounds.Top) / Math.Max(1, bounds.Height), 0, 1));
        }
        // Prázdné místo pod seznamem je konec nejvyšší úrovně.
        return _dragged is HeaderRow ? TopLevelEnd() : rows.Count == 0 ? null : Into(null, rows.Count - 1, isLine: true);
    }

    /// <param name="part">Výška v řádku, 0 nahoře a 1 dole.</param>
    private Spot? SpotAt(int index, double part) => (_dragged, Rows[index]) switch
    {
        (ProfileRow, HeaderRow { Kind: SectionKind.Favorites } or ProfileRow { IsInFavorites: true }) => IntoFavorites(),
        (ProfileRow, HeaderRow { Folder.Id: var folder }) => Into(folder, index),
        (ProfileRow, EmptyRow { Folder: var folder }) => Into(folder, index),
        (ProfileRow dragged, ProfileRow target) => Beside(dragged, target, index, isBelow: part >= 0.5),
        (HeaderRow, HeaderRow { Kind: SectionKind.Folder } header) => At(header, index, part),
        (HeaderRow, ProfileRow { IsInFavorites: false, Folder: { } folder }) => FolderInto(folder),
        (HeaderRow, EmptyRow { Folder: var folder }) => FolderInto(folder),
        (HeaderRow, ProfileRow { IsInFavorites: false }) => TopLevelEnd(),
        _ => null,
    };

    // Připojení

    private Spot? IntoFavorites()
    {
        var profile = ((ProfileRow)_dragged!).Profile;
        return profile.IsFavorite ? null : new(0, null, 0, "Přidat do oblíbených", () => App.Current.Library.Save((App.Current.Find(profile.Id) ?? profile) with { IsFavorite = true }));
    }

    private Spot? Into(Guid? folder, int index, bool isLine = false)
    {
        var row = (ProfileRow)_dragged!;
        // Ve své složce se jen přesune na konec.
        void Drop()
        {
            if (row.Folder == folder) App.Current.Library.Place(row.Profile, folder, null); else App.Current.Library.Move(row.Profile, folder);
        }
        var name = folder is { } id ? $"Do složky {App.Current.Folders.Find(id)?.Name}" : "Bez složky";
        return new(index, isLine ? true : null, 0, row.Folder == folder ? "Na konec" : name, Drop, Rows[index] as HeaderRow is { IsExpanded: false } header ? header : null);
    }

    private Spot? Beside(ProfileRow dragged, ProfileRow target, int index, bool isBelow)
    {
        if (!App.Current.Library.Tree.CanPlace(dragged.Profile, target.Profile, isBelow, out var before)) return null;
        return new(index, isBelow, IndentOf(target), isBelow ? $"Za {target.Title}" : $"Před {target.Title}", () => App.Current.Library.Place(dragged.Profile, target.Folder, before));
    }

    // Složky

    private Folder DraggedFolder => ((HeaderRow)_dragged!).Folder!;

    private static Spot TooDeep => new(0, null, 0, $"Složky mají nejvýš {LibraryTree.DeepestLevel} úrovní", null);

    /// <summary>Jestli je cíl uvnitř přetahované složky.</summary>
    private bool IsInside(LibraryTree tree, Guid folder)
    {
        for (var node = tree.Find(folder); node?.Parent is { } parent; node = tree.Find(parent)) if (parent == DraggedFolder.Id) return true;
        return false;
    }

    private bool CanBeIn(LibraryTree tree, Guid? parent) => tree.Find(DraggedFolder.Id)?.Parent == parent || tree.CanMove(DraggedFolder.Id, parent);

    private Spot? At(HeaderRow target, int index, double part)
    {
        var tree = App.Current.Library.Tree;
        var folder = target.Folder!;
        if (folder.Id == DraggedFolder.Id) return null;
        var fitsInto = tree.CanMove(DraggedFolder.Id, folder.Id);
        // Pod rozbalenou složkou je její obsah, i kdyby to byl jen řádek „Prázdná složka“, takže „za ni“ tam nejde ukázat.
        var (above, below) = fitsInto ? (0.25, target.IsExpanded ? 2 : 0.75) : (0.5, target.IsExpanded ? 2 : 0.5);
        if (part < above || part >= below)
        {
            if (!CanBeIn(tree, target.Parent)) return IsInside(tree, folder.Id) ? null : TooDeep;
            var isBelow = part >= below;
            var siblings = tree.FoldersIn(target.Parent).Select(node => node.Folder.Id).ToList();
            var next = siblings.IndexOf(folder.Id) + 1;
            var before = !isBelow ? folder.Id : next < siblings.Count ? siblings[next] : (Guid?)null;
            var dragged = DraggedFolder;
            return new(index, isBelow, IndentOf(target), isBelow ? $"Za složku {folder.Name}" : $"Před složku {folder.Name}", () => App.Current.Library.Place(dragged, target.Parent, before));
        }
        return FolderInto(folder.Id);
    }

    private Spot? FolderInto(Guid folder)
    {
        var tree = App.Current.Library.Tree;
        var index = Rows.FindIndex(row => row is HeaderRow { Folder: { } known } && known.Id == folder);
        if (index < 0 || folder == DraggedFolder.Id) return null;
        if (!CanBeIn(tree, folder)) return IsInside(tree, folder) ? null : TooDeep;
        var dragged = DraggedFolder;
        var isHere = tree.Find(dragged.Id)?.Parent == folder;
        return new(index, null, 0, isHere ? "Na konec podsložek" : $"Do složky {tree.Find(folder)!.Folder.Name}",
            () => { if (isHere) App.Current.Library.Place(dragged, folder, null); else App.Current.Library.Move(dragged, folder); },
            Rows[index] is HeaderRow { IsExpanded: false } header ? header : null);
    }

    /// <summary>Za poslední složku nejvyšší úrovně, tedy nad připojení bez složky.</summary>
    private Spot? TopLevelEnd()
    {
        var rest = Rows.FindIndex(row => row is ProfileRow { IsInFavorites: false, Folder: null });
        var dragged = DraggedFolder;
        return new(rest < 0 ? Rows.Count - 1 : rest, rest < 0, 0, ((HeaderRow)_dragged!).Parent is null ? "Na konec složek" : "Na nejvyšší úroveň", () => App.Current.Library.Place(dragged, null, null));
    }
}
