using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Řádek seznamu připojení.</summary>
public sealed record ProfileRow(ConnectionProfile Profile, bool IsConnected)
{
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
    /// <summary>Seznam se obnovil, když bylo okno na pozadí; fokus dostane až s návratem uživatele.</summary>
    private bool _needsFocus;

    public LibraryWindow()
    {
        InitializeComponent();
        Refresh();
        App.Current.Profiles.Changed += Refresh;
        App.Current.SessionsChanged += Refresh;
        Closed += (_, _) =>
        {
            App.Current.Profiles.Changed -= Refresh;
            App.Current.SessionsChanged -= Refresh;
        };
        Loaded += (_, _) => FocusSelection();
        Activated += (_, _) => { if (_needsFocus) FocusSelection(); };
    }

    private ProfileRow? Selected => List.SelectedItem as ProfileRow;

    private void Refresh()
    {
        var app = App.Current;
        List<ProfileRow> rows = [.. app.Profiles.Profiles.Select(profile => new ProfileRow(profile, app.IsConnected(profile.Id)))];
        if (List.ItemsSource is not List<ProfileRow> old || !old.SequenceEqual(rows))
        {
            var selected = Selected?.Profile.Id;
            // Fokus okna, ne klávesnice: ta je v okně relace, ale po návratu mají šipky fungovat dál.
            var hadFocus = _needsFocus || FocusManager.GetFocusedElement(this) is ListBoxItem;
            List.ItemsSource = rows;
            List.SelectedItem = rows.Find(row => row.Profile.Id == selected) ?? rows.FirstOrDefault();
            EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            List.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            // Prázdný seznam změnu výběru neohlásí.
            ShowSelection();
            if (hadFocus && IsActive) FocusSelection(); else _needsFocus = hadFocus;
        }
        var unreadable = app.Profiles.UnreadableFiles;
        Unreadable.Text = unreadable.Count == 0 ? "" : $"Nešlo načíst: {string.Join(", ", unreadable)}";
    }

    /// <summary>Šipky mají chodit od vybraného řádku, ne od začátku seznamu.</summary>
    private void FocusSelection()
    {
        _needsFocus = false;
        if (!List.IsVisible)
        {
            AddButton.Focus();
            return;
        }
        List.UpdateLayout();
        if (List.ItemContainerGenerator.ContainerFromItem(List.SelectedItem) is ListBoxItem item) item.Focus(); else List.Focus();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSelection();

    private void ShowSelection() =>
        EditButton.IsEnabled = EditItem.IsEnabled = DeleteButton.IsEnabled = DeleteItem.IsEnabled = ConnectButton.IsEnabled = Selected is not null;

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(List, source) is ListBoxItem) Connect();
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: Connect(); break;
            case Key.F2: Edit(); break;
            case Key.Delete: Delete(); break;
            default: return;
        }
        e.Handled = true;
    }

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
        var editor = new ProfileEditor(ConnectionProfile.Create(kind), isNew: true) { Owner = this };
        if (editor.ShowDialog() != true) return;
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
    }

    private void Delete()
    {
        if (Selected is not { Profile: var profile }) return;
        var answer = MessageBox.Show(this, $"Smazat připojení {profile.DisplayName}?\n\nSmaže se i uložené heslo.", "Smazat připojení", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) App.Current.Delete(this, profile);
    }
}
