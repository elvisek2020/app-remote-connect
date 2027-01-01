using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Připojení, kterému se údaje nastaví, pokud ho uživatel nechá zaškrtnuté.</summary>
/// <param name="path">Podsložka, ve které je; prázdná, když je přímo ve složce.</param>
public sealed class AssignedRow(ConnectionProfile profile, string path)
{
    internal Guid Id => profile.Id;
    public bool IsChosen { get; set; } = true;
    public string Title { get; } = path.Length == 0 ? profile.DisplayName : $"{profile.DisplayName} · {path}";
    /// <summary>I s obvyklým portem: tady se rozhoduje, kam půjde heslo.</summary>
    public string Address { get; } = $"{profile.Kind.Title()}, {profile.Endpoint}{(profile.UsesTunnel ? " přes SSH tunel" : "")}";
    public string Current { get; } = App.Current.Logins.Of(profile) is { } login ? $"Teď má údaje {login.Name}" : profile.Username.Length > 0 ? $"Teď má vlastní účet {profile.Username}" : "Teď nemá žádný účet";
    public string Spoken => $"{Title}, {Address}, {Current}";
}

/// <summary>Nastavení přístupových údajů všem připojením ve složce naráz. Složka si nic nepamatuje, údaje dostane každé připojení.</summary>
public partial class FolderLoginWindow : Dialog
{
    /// <summary>„Bez společných údajů“. Null je ve výběru „ještě nevybráno“.</summary>
    private static readonly Guid None = Guid.Empty;

    private readonly List<AssignedRow> _rows;

    public FolderLoginWindow(Folder folder)
    {
        InitializeComponent();
        FolderTitle.Text = folder.Name;
        var tree = App.Current.Library.Tree;
        List<ConnectionProfile> profiles = [.. tree.Find(folder.Id)?.AllProfiles.Where(profile => profile.Kind != ProfileKind.Web) ?? []];
        _rows = [.. profiles.Select(profile => new AssignedRow(profile, tree.FolderOf(profile) is { } node && node.Folder.Id != folder.Id ? node.Folder.Name : ""))];
        List.ItemsSource = _rows;
        // Předvybrané jsou jen údaje, které mají všechna. Jinak musí vybrat uživatel.
        var logins = profiles.Select(profile => App.Current.Logins.Of(profile)?.Id).Distinct().ToList();
        ShowLogins(logins.Count == 1 ? logins[0] : null);
        Loaded += (_, _) => Logins.Focus();
    }

    private void ShowLogins(Guid? selected) => Logins.Fill(
    [
        new(null, "Vyber údaje"),
        .. App.Current.Logins.Logins.Select(login => new Choice(login.Id, login.Name, Detail: login.Username)),
        new(None, "Bez společných údajů"),
        new(null, "Nové…", IsAction: true),
    ], selected);

    private SharedLogin? Login => Logins.Chosen?.Value is Guid id ? App.Current.Logins.Find(id) : null;

    private void OnLoginChanged(object sender, SelectionChangedEventArgs e) => Validate();
    private void OnChosen(object sender, RoutedEventArgs e) => Validate();

    private void Validate()
    {
        var login = Login;
        Explanation.Text = login is not null ? $"Účet {login.Username}, {LoginTexts.Method(login)}. Heslo k němu se bude posílat všem zaškrtnutým serverům."
            : Logins.Chosen?.Value is Guid ? "Zaškrtnutým připojením zůstane jméno účtu a na heslo se zeptají. Která už mají vlastní účet, zůstanou beze změny."
            : "Vyber, čím se mají připojení v téhle složce a jejích podsložkách přihlašovat.";
        SaveButton.IsEnabled = Logins.Chosen?.Value is Guid && _rows.Exists(row => row.IsChosen);
    }

    private void OnNewLogin()
    {
        var editor = new LoginEditor(new(), isNew: true) { Owner = this };
        if (editor.ShowDialog() == true) ShowLogins(editor.LoginId);
        Logins.Focus();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (Logins.Chosen?.Value is not Guid id || id != None && Login is null) return;
        var failures = App.Current.Library.Assign(Login, _rows.Where(row => row.IsChosen).Select(row => row.Id));
        if (failures.Count > 0) MessageBox.Show(this, string.Join('\n', failures), "Něco se nepodařilo nastavit", MessageBoxButton.OK, MessageBoxImage.Warning);
        DialogResult = true;
    }
}
