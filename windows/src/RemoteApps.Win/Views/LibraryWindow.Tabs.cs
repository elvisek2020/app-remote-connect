using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

// Záložky a obsah pod nimi. Co je otevřené, v jakém pořadí a co je vidět, určuje App.Current.Tabs; tady se to jen ukazuje.
public partial class LibraryWindow : IConnectionHost
{
    /// <summary>Přehled je vždycky první.</summary>
    private readonly ObservableCollection<TabHead> _heads = [new(null)];
    private readonly FullScreen _fullScreen;
    private bool _isFullScreen, _isGone;
    /// <summary>Řada záložek se právě srovnává se stavem, takže změna výběru není od uživatele.</summary>
    private bool _isShowingTabs;
    /// <summary>Zavřel se obsah, který měl klávesnici, takže ji dostane ten, co se ukáže místo něj.</summary>
    private bool _passesFocus;
    /// <summary>Uživatel drží Ctrl a přepíná Tabulátorem. Klávesnici dostane až obsah, u kterého ho pustí: relace by si další Ctrl+Tab vzala pro sebe.</summary>
    private bool _isCycling;

    private static SessionTabs Tabs => App.Current.Tabs;
    private static ConnectionContent? ActiveContent => Tabs.Active is { } id ? App.Current.Content(id) : null;
    private IEnumerable<ConnectionContent> Opened => Contents.Children.OfType<ConnectionContent>();

    // Hostitel

    HostWindow IConnectionHost.Window => this;

    void IConnectionHost.Take(ConnectionContent content)
    {
        content.Changed += ShowTabs;
        Contents.Children.Add(content);
        content.Enter(this);
    }

    void IConnectionHost.Release(ConnectionContent content)
    {
        _passesFocus |= content.HasKeyboard;
        content.Leave();
        content.Changed -= ShowTabs;
        Contents.Children.Remove(content);
    }

    void IConnectionHost.Reveal(ConnectionContent content)
    {
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
        _followTimer.Stop();
        Tabs.Select(content.Id);
        content.TakeFocus();
    }

    void IConnectionHost.SetFullScreen(ConnectionContent content, bool isOn)
    {
        if (_isGone) return;
        _isFullScreen = isOn;
        ShowLayout();
        _fullScreen.Set(isOn);
    }

    // Řada záložek

    /// <summary>Změnilo se, co je otevřené nebo co z toho je vidět.</summary>
    private void OnTabsChanged()
    {
        // Strom měl ukázat, co je v něm vybrané, ale novější volba platí.
        _followTimer.Stop();
        foreach (var content in Opened) content.IsShown = Tabs.Active == content.Id;
        Show(Overview, Tabs.Active is null);
        ShowTabs();
        TabRow.UpdateLayout();
        (TabRow.ItemContainerGenerator.ContainerFromItem(TabRow.SelectedItem) as FrameworkElement)?.BringIntoView();
        if (!_passesFocus) return;
        _passesFocus = false;
        // Až doběhne zavírání a případné nové vlastní okno.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (!_isGone && IsActive && Keyboard.FocusedElement is null or Window) FocusActive(); });
    }

    /// <summary>Srovná řadu záložek s tím, co je otevřené, a na každé ukáže současný název a stav.</summary>
    private void ShowTabs()
    {
        if (_isGone) return;
        _isShowingTabs = true;
        foreach (var gone in _heads.Skip(1).Where(head => !Tabs.Tabs.Contains(head.Id!.Value)).ToList()) _heads.Remove(gone);
        for (var index = 0; index < Tabs.Tabs.Count; index++)
        {
            var id = Tabs.Tabs[index];
            var known = _heads.FirstOrDefault(head => head.Id == id);
            if (known is null) _heads.Insert(index + 1, known = new(id));
            else if (_heads[index + 1] != known) _heads.Move(_heads.IndexOf(known), index + 1);
            if (App.Current.Content(id) is { } content) known.Show(content, App.Current.Find(id.Connection) ?? content.Profile);
        }
        TabRow.SelectedItem = _heads.First(head => head.Id == Tabs.Active);
        _isShowingTabs = false;
        Title = ActiveContent is { } active ? $"{active.Title} – RemoteApps" : "RemoteApps";
    }

    private void OnTabSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_isShowingTabs) return;
        // Klepnutí s Ctrl by výběr zrušilo, některá záložka je ale vidět vždycky.
        if (TabRow.SelectedItem is TabHead head) Tabs.Select(head.Id); else ShowTabs();
    }

    /// <summary>Klávesnici dostane to, co je zrovna vidět.</summary>
    private void FocusActive()
    {
        if (ActiveContent is { } content) content.TakeFocus(); else FocusOverview();
    }

    private void FocusTabs()
    {
        TabRow.UpdateLayout();
        (TabRow.ItemContainerGenerator.ContainerFromItem(TabRow.SelectedItem) as ListBoxItem ?? (UIElement)TabRow).Focus();
    }

    /// <summary>Zavře záložku, a na Přehledu celé okno.</summary>
    private void CloseActive()
    {
        if (ActiveContent is { } content) App.Current.Close(content); else Close();
    }

    private void OnCloseTab(object sender, RoutedEventArgs e) => CloseTab(((FrameworkElement)sender).DataContext as TabHead);

    private void CloseTab(TabHead? head)
    {
        if (head?.Id is { } id && App.Current.Content(id) is { } content) App.Current.Close(content);
    }

    // Myš na záložkách

    /// <summary>Záložka pod stisknutým tlačítkem; až se myš pohne dál, je to tažení.</summary>
    private TabHead? _pressedTab;
    private double _pressedTabAt;
    private bool _isDraggingTab;

    private void OnTabPressed(object sender, MouseButtonEventArgs e)
    {
        // Křížek si stisk nechá pro sebe.
        _pressedTab = Within<Button>(e.OriginalSource) ? null : HeadUnder(e);
        _pressedTabAt = e.GetPosition(TabRow).X;
    }

    private static bool Within<T>(object source) where T : DependencyObject
    {
        for (var at = source as DependencyObject; at is not null and not ListBoxItem; at = at is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(at) : LogicalTreeHelper.GetParent(at))
            if (at is T) return true;
        return false;
    }

    private TabHead? HeadUnder(RoutedEventArgs e) =>
        e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(TabRow, source) is ListBoxItem item ? item.DataContext as TabHead : null;

    /// <summary>Záložka se posouvá rovnou, takže značka, kam by spadla, není potřeba.</summary>
    private void OnTabMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressedTab is not { Id: { } id } || e.LeftButton != MouseButtonState.Pressed) return;
        // Přejetím myši by si jinak řada vybírala další záložky.
        e.Handled = true;
        var x = e.GetPosition(TabRow).X;
        if (!_isDraggingTab && Math.Abs(x - _pressedTabAt) < SystemParameters.MinimumHorizontalDragDistance * 2) return;
        if (!_isDraggingTab)
        {
            _isDraggingTab = true;
            TabRow.CaptureMouse();
        }
        // Až za půlku sousední záložky, jinak by se dvě různě široké pod myší střídaly.
        var from = Tabs.Tabs.ToList().IndexOf(id);
        var to = from;
        while (to > 0 && x < MiddleOf(to - 1)) to--;
        while (to < Tabs.Tabs.Count - 1 && x > MiddleOf(to + 1)) to++;
        if (to != from) Tabs.Move(id, to);

        double MiddleOf(int index) => TabRow.ItemContainerGenerator.ContainerFromIndex(index + 1) is FrameworkElement tab
            ? tab.TranslatePoint(new(tab.ActualWidth / 2, 0), TabRow).X : double.NaN;
    }

    private void OnTabReleased(object sender, MouseButtonEventArgs e)
    {
        var (pressed, wasDragged) = (_pressedTab, _isDraggingTab);
        EndTabDrag();
        // Kdo na záložku klepl, chce pracovat v ní.
        if (pressed is not null && (wasDragged || pressed == HeadUnder(e))) Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusActive);
    }

    private void OnTabCaptureLost(object sender, MouseEventArgs e)
    {
        if (_isDraggingTab && Mouse.Captured != TabRow) EndTabDrag();
    }

    private void EndTabDrag()
    {
        _pressedTab = null;
        if (!_isDraggingTab) return;
        _isDraggingTab = false;
        TabRow.ReleaseMouseCapture();
    }

    private void OnTabAnyPressed(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        e.Handled = true;
        CloseTab(HeadUnder(e));
    }

    /// <summary>Pravé tlačítko jen otevře nabídku, na záložku nepřepne.</summary>
    private void OnTabRightPressed(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnTabWheel(object sender, MouseWheelEventArgs e)
    {
        if (Scroller(TabRow) is not { } scroller) return;
        scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset - e.Delta / 2.0);
        e.Handled = true;
    }

    private void OnTabsScrolled(object sender, ScrollChangedEventArgs e) => Show(AllTabsButton, e.ExtentWidth > e.ViewportWidth + (AllTabsButton.IsVisible ? AllTabsButton.ActualWidth + 10 : 0) + 0.5);

    // Nabídky a klávesy záložek

    private void OnTabMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var head = e.CursorLeft < 0 ? TabRow.SelectedItem as TabHead : HeadUnder(e);
        var menu = TabRow.ContextMenu.Items;
        menu.Clear();
        if (head?.Id is not { } id || App.Current.Content(id) is not { } content)
        {
            e.Handled = true;
            return;
        }
        var index = Tabs.Tabs.ToList().IndexOf(id);
        menu.Add(Item("_Do vlastního okna", () => App.Current.MoveToWindow(content)));
        menu.Add(new Separator());
        menu.Add(Item("Posunout v_levo", () => Tabs.Move(id, index - 1), "Ctrl+Shift+←", index > 0));
        menu.Add(Item("Posunout v_pravo", () => Tabs.Move(id, index + 1), "Ctrl+Shift+→", index < Tabs.Tabs.Count - 1));
        menu.Add(new Separator());
        menu.Add(Item("_Zavřít záložku", () => App.Current.Close(content), "Ctrl+W"));
    }

    private void OnTabKeyDown(object sender, KeyEventArgs e)
    {
        if (TabRow.SelectedItem is not TabHead head) return;
        switch (e.Key, Keyboard.Modifiers)
        {
            case (Key.Enter or Key.Space, ModifierKeys.None): FocusActive(); break;
            case (Key.Delete, ModifierKeys.None):
                CloseTab(head);
                FocusTabs();
                break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Ctrl+Shift+šipky posunou záložku. Řada by si je jinak vzala na výběr.</summary>
    private bool ShiftTab(Key key)
    {
        if (!TabRow.IsKeyboardFocusWithin || Tabs.Active is not { } id || key is not (Key.Left or Key.Right)) return false;
        Tabs.Move(id, Tabs.Tabs.ToList().IndexOf(id) + (key == Key.Left ? -1 : 1));
        FocusTabs();
        return true;
    }

    private void OnAllTabs(object sender, RoutedEventArgs e)
    {
        var menu = AllTabsButton.ContextMenu;
        menu.Items.Clear();
        foreach (var head in _heads)
        {
            // Text místo řetězce: podtržítko v názvu by nabídka brala jako přístupovou klávesu.
            var item = Item(new TextBlock { Text = head.ToString() }, () =>
            {
                Tabs.Select(head.Id);
                Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusActive);
            });
            item.IsChecked = head.Id == Tabs.Active;
            menu.Items.Add(item);
        }
        menu.PlacementTarget = AllTabsButton;
        menu.IsOpen = true;
    }

    private void Cycle(int by)
    {
        _followTimer.Stop();
        Tabs.Step(by);
        _isCycling = true;
        FocusTabs();
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        if (!_isCycling || e.Key is not (Key.LeftCtrl or Key.RightCtrl)) return;
        _isCycling = false;
        // Uvolněná klávesa nemá dojít až do relace.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusActive);
    }

    // Konec okna

    private static int RunningTabs => Tabs.CountConnections(id => App.Current.Content(id)?.IsRunning == true);

    // V zamčené aplikaci se na ukončení ptá zamčené okno.
    protected override bool AsksToClose => !App.Current.IsEnding && !App.Current.Lock.IsLocked && RunningTabs > 0;

    protected override bool ConfirmsClosing()
    {
        var transfers = string.Concat(Opened.OfType<FilesContent>().Where(files => files.IsTransferring).Select(files => $"\n\n{files.Profile.DisplayName}: {files.Unfinished}"));
        var question = new ConfirmWindow($"Odpojit {RunningTabs} připojení?", $"Zavřením okna se zavřou i jeho záložky. Samostatná okna běží dál.{transfers}", "Odpojit") { Owner = this };
        return question.ShowDialog() == true;
    }

    protected override void OnGone()
    {
        _isGone = true;
        _dragTimer.Stop();
        _followTimer.Stop();
        App.Current.Profiles.Changed -= Refresh;
        App.Current.Folders.Changed -= Refresh;
        App.Current.Logins.Changed -= Refresh;
        App.Current.SessionsChanged -= Refresh;
        App.Current.Updates.Changed -= ShowUpdate;
        Tabs.Changed -= OnTabsChanged;
        App.Current.TabHost = null;
        App.Current.EndTabs();
    }
}
