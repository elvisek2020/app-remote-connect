using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

public partial class KeyPicker : UserControl
{
    private const string AboutDeviceKey =
        "Klíč zařízení vznikl v tomhle počítači a jeho tajná část ho neopustí. Veřejný klíč zkopíruj z nabídky u klíče a na serveru ho přidej jako řádek do souboru ~/.ssh/authorized_keys. Dokud tam nebude, zeptá se aplikace na heslo.";
    private const string AboutImportedKey =
        "Importovaný klíč je jen v tomhle počítači, zašifrovaný pro tvůj účet Windows. Když ho server nepřijme, zeptá se aplikace na heslo.";
    private const string AboutKeys =
        "Klíč zařízení vznikne v tomhle počítači a neopustí ho. Klíč, který už na serveru používáš, můžeš importovat ze souboru nebo ze schránky.";

    /// <summary>Klíče, které tu už jednou byly. Který z nich zmizel, ten uživatel smazal.</summary>
    private readonly HashSet<Guid> _seen = [];
    private IReadOnlyList<SshKeyInfo> _keys = [];

    public KeyPicker() => InitializeComponent();

    /// <summary>Prvek, na který patří popisek.</summary>
    public UIElement Field => Methods;

    /// <summary>Vybírá se klíč k přístupovým údajům, ne způsob přihlášení připojení.</summary>
    public bool IsKeyOnly { get; set; }

    internal SshLoginMethod Method
    {
        get => Methods.Chosen?.Value as SshLoginMethod ?? new SshLoginMethod.Password();
        set => Fill(value);
    }

    /// <summary>Klíče se mohly změnit v jiném okně.</summary>
    internal void Reload() => Fill(Method);

    private void Fill(SshLoginMethod selected)
    {
        _keys = [];
        App.Attempt(Window.GetWindow(this)!, () => _keys = App.Current.Keys.List());
        if (selected is SshLoginMethod.ImportedKey(var id) && _seen.Contains(id) && !_keys.Any(key => key.Id == id)) selected = new SshLoginMethod.Password();
        _seen.UnionWith(_keys.Select(key => key.Id));
        List<Choice> choices =
        [
            new(new SshLoginMethod.Password(), IsKeyOnly ? "Žádný" : "Heslem"),
            new(new SshLoginMethod.DeviceKey(), IsKeyOnly ? "Klíč zařízení" : "Klíčem zařízení"),
            .. _keys.Select(key => new Choice(new SshLoginMethod.ImportedKey(key.Id), key.Name)),
        ];
        // Klíč z jiného zařízení. Volba zůstane, dokud ji uživatel nezmění.
        if (!choices.Exists(choice => Equals(choice.Value, selected))) choices.Add(new(selected, "Klíč, který tu není"));
        Methods.Fill([.. choices, new(null, "Importovat klíč…", IsAction: true)], selected);
        var unreadable = App.Current.Keys.UnreadableFiles;
        Unreadable.Text = $"Nešlo načíst klíče: {string.Join(", ", unreadable)}. Soubory zůstaly ve složce {DpapiSshKeyStore.DefaultDirectory}.";
        Unreadable.Visibility = unreadable.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMethodChanged(object sender, SelectionChangedEventArgs e)
    {
        KeyFace? face = null;
        if (Method is SshLoginMethod.DeviceKey) App.Attempt(Window.GetWindow(this)!, () => face = KeyFace.OfDevice());
        else if (Method is SshLoginMethod.ImportedKey(var id) && _keys.FirstOrDefault(key => key.Id == id) is { } key) face = KeyFace.Of(key);
        if (face is not null) Card.Show(face);
        Card.Visibility = face is null ? Visibility.Collapsed : Visibility.Visible;
        Help.Text = Method switch
        {
            SshLoginMethod.DeviceKey => AboutDeviceKey,
            SshLoginMethod.ImportedKey => AboutImportedKey,
            _ => AboutKeys,
        };
    }

    private void OnImport()
    {
        var import = new ImportKeyWindow { Owner = Window.GetWindow(this) };
        if (import.ShowDialog() == true) Fill(new SshLoginMethod.ImportedKey(import.ImportedKey!.Id));
        Methods.Focus();
    }

    private void OnDeleted()
    {
        Fill(new SshLoginMethod.Password());
        Methods.Focus();
    }
}
