using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Řádek seznamu přístupových údajů.</summary>
public sealed record LoginRow(SharedLogin Login, string Detail, string Usage)
{
    /// <summary>Tohle přečte čtečka obrazovky.</summary>
    public override string ToString() => string.Join(", ", new[] { Login.Name, Detail, Usage }.Where(part => part.Length > 0));
}

/// <summary>Správa přístupových údajů a SSH klíčů.</summary>
public partial class LoginsWindow : Window
{
    public LoginsWindow()
    {
        InitializeComponent();
        ShowLogins(null);
        ShowKeys();
        Loaded += (_, _) => FocusList();
    }

    // Účty

    private SharedLogin? Selected => (List.SelectedItem as LoginRow)?.Login;

    private void ShowLogins(Guid? selected)
    {
        var library = App.Current.Library;
        var rows = library.Logins.Logins.Select(login =>
            new LoginRow(login, $"{login.Username} · {LoginTexts.Method(login)}", library.UsersOf(login) is { IsEmpty: false } users ? LoginTexts.Count(users) : "nepoužívá se")).ToList();
        List.ItemsSource = rows;
        List.SelectedItem = rows.Find(row => row.Login.Id == selected) ?? rows.FirstOrDefault();
        List.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        OnSelectionChanged();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => OnSelectionChanged();
    private void OnSelectionChanged() => EditButton.IsEnabled = DeleteButton.IsEnabled = Selected is not null;

    /// <summary>Šipky mají chodit od vybraného řádku.</summary>
    private void FocusList()
    {
        UpdateLayout();
        List.ScrollIntoView(List.SelectedItem);
        if (List.SelectedItem is { } row && List.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item) item.Focus();
    }

    private void OnAdd(object sender, RoutedEventArgs e) => Edit(new(), isNew: true);
    private void OnEdit(object sender, RoutedEventArgs e) => Edit();
    private void OnDelete(object sender, RoutedEventArgs e) => Delete();

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(List, source) is ListBoxItem) Edit();
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter or Key.F2: Edit(); break;
            case Key.Delete: Delete(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Edit()
    {
        if (Selected is { } login) Edit(login, isNew: false);
    }

    private void Edit(SharedLogin login, bool isNew)
    {
        var editor = new LoginEditor(login, isNew) { Owner = this };
        var isSaved = editor.ShowDialog() == true;
        // Klíče šlo v okně importovat i mazat, i když se údaje nakonec neuložily.
        ShowKeys();
        ShowLogins(isSaved ? editor.LoginId : Selected?.Id);
        FocusList();
    }

    private void Delete()
    {
        if (Selected is not { } login) return;
        var users = App.Current.Library.UsersOf(login);
        var question = $"Smazat přístupové údaje {login.Name}?\n\nSmaže se i uložené heslo."
            + (users.IsEmpty ? "" : $" Zůstane jen jméno účtu {login.Username} a na heslo se aplikace zeptá:\n{LoginTexts.List(users)}");
        if (!Dialog.Confirms(this, question, "Smazat přístupové údaje")) return;
        App.Current.Delete(this, login);
        ShowLogins(null);
        FocusList();
    }

    private void OnTakeover(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<LoginProposal> proposals = [];
        if (!App.Attempt(this, () => proposals = App.Current.Library.ProposeLogins())) return;
        if (proposals.Count == 0)
        {
            MessageBox.Show(this, "Žádné připojení nemá vlastní uložené heslo ani klíč, takže není co převzít.", "Převzít z připojení", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new TakeoverWindow(proposals) { Owner = this }.ShowDialog();
        ShowLogins(Selected?.Id);
        FocusList();
    }

    // SSH klíče

    private void ShowKeys()
    {
        IReadOnlyList<SshKeyInfo> keys = [];
        KeyFace? device = null;
        App.Attempt(this, () =>
        {
            keys = App.Current.Keys.List();
            // Klíč zařízení se tu jen ukazuje; sám od sebe kvůli tomu nevznikne.
            if (App.Current.Keys.LoadDeviceKey() is not null) device = KeyFace.OfDevice();
        });
        Cards.Children.Clear();
        if (device is not null) Add(device, UsersOfDevice());
        foreach (var key in keys) Add(KeyFace.Of(key), LoginTexts.UsersOf(key));
        CreateButton.Visibility = device is null ? Visibility.Visible : Visibility.Collapsed;
        NoKeys.Visibility = Cards.Children.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        var unreadable = App.Current.Keys.UnreadableFiles;
        Unreadable.Text = $"Nešlo načíst: {string.Join(", ", unreadable)}. Soubory zůstaly ve složce {DpapiSshKeyStore.DefaultDirectory}.";
        Unreadable.Visibility = unreadable.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        void Add(KeyFace key, Users users)
        {
            var card = new KeyCard { Margin = new(0, 0, 0, 8) };
            card.Show(key, users.IsEmpty ? "nepoužívá se" : LoginTexts.Count(users));
            card.Deleted += () =>
            {
                ShowKeys();
                ShowLogins(Selected?.Id);
                ImportButton.Focus();
            };
            Cards.Children.Add(card);
        }
    }

    private static Users UsersOfDevice()
    {
        var library = App.Current.Library;
        return new(
            [.. library.Profiles.Profiles.Where(profile => profile.Kind == ProfileKind.Ssh && library.Logins.Of(profile) is null && profile.SshLogin is SshLoginMethod.DeviceKey)], [],
            [.. library.Logins.Logins.Where(login => login.SshLogin is SshLoginMethod.DeviceKey)]);
    }

    private void OnImportKey(object sender, RoutedEventArgs e)
    {
        if (new ImportKeyWindow { Owner = this }.ShowDialog() == true) ShowKeys();
    }

    private void OnCreateKey(object sender, RoutedEventArgs e)
    {
        App.Attempt(this, () => KeyFace.OfDevice());
        ShowKeys();
        ImportButton.Focus();
    }
}
