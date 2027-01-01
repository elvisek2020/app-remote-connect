using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using RemoteApps.Kit;
using RemoteApps.Ssh;

namespace RemoteApps.Win.Views;

/// <summary>Veřejné údaje klíče k ukázání. Tajná část tu není.</summary>
/// <param name="Line">Řádek do `~/.ssh/authorized_keys`.</param>
/// <param name="Imported">Null je klíč zařízení, ten smazat nejde.</param>
internal sealed record KeyFace(string Name, string Algorithm, string Fingerprint, string Line, SshKeyInfo? Imported)
{
    public static KeyFace Of(SshKeyInfo key) => new(key.Name, TitleOf(key.Algorithm), key.Fingerprint(), key.AuthorizedKeysLine(), key);

    /// <summary>Klíč zařízení; poprvé ho vytvoří.</summary>
    /// <exception cref="SecretStoreException"/>
    public static KeyFace OfDevice()
    {
        var line = SshKeyFiles.DeviceKeyLine(App.Current.Keys, $"RemoteApps-{Environment.MachineName}");
        var parts = line.Split(' ');
        return new("Klíč zařízení", TitleOf(parts[0]), SshKeys.Fingerprint(Convert.FromBase64String(parts[1])), line, null);
    }

    /// <summary>Druh a začátek a konec otisku, podle kterých se klíč pozná.</summary>
    public string Summary => $"{Algorithm} · {Fingerprint[..15]}…{Fingerprint[^4..]}";

    private static string TitleOf(string algorithm) => algorithm switch
    {
        "ssh-ed25519" => "Ed25519",
        "ssh-rsa" => "RSA",
        _ when algorithm.StartsWith("ecdsa-", StringComparison.Ordinal) => "ECDSA",
        _ => algorithm,
    };
}

public partial class KeyCard : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private KeyFace? _key;
    private string _summary = "";

    public KeyCard()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => ShowSummary();
        Unloaded += (_, _) => _timer.Stop();
    }

    /// <summary>Uživatel klíč smazal.</summary>
    public event Action? Deleted;

    /// <param name="note">Dodatek za otiskem.</param>
    internal void Show(KeyFace key, string? note = null)
    {
        var isSame = _key?.Fingerprint == key.Fingerprint;
        _key = key;
        KeyName.Text = key.Name;
        _summary = note is null ? key.Summary : $"{key.Summary} · {note}";
        FullFingerprint.Text = key.Fingerprint;
        AutomationProperties.SetName(MoreButton, $"Možnosti klíče {key.Name}");
        DeleteItem.Visibility = DeleteSeparator.Visibility = key.Imported is null ? Visibility.Collapsed : Visibility.Visible;
        if (!isSame) FullFingerprint.Visibility = Visibility.Collapsed;
        ShowSummary();
    }

    private void ShowSummary()
    {
        _timer.Stop();
        Detail.Text = _summary;
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        FingerprintItem.Header = FullFingerprint.IsVisible ? "Skrýt celý _otisk" : "Zobrazit celý _otisk";
        MoreButton.ContextMenu.PlacementTarget = MoreButton;
        MoreButton.ContextMenu.IsOpen = true;
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        Detail.Text = App.Current.TryCopy(_key!.Line) ? "Veřejný klíč je ve schránce" : App.ClipboardIsBusy;
        ConnectionWindow.Announce(Detail);
        _timer.Stop();
        _timer.Start();
    }

    private void OnFingerprint(object sender, RoutedEventArgs e) =>
        FullFingerprint.Visibility = FullFingerprint.IsVisible ? Visibility.Collapsed : Visibility.Visible;

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this)!;
        if (_key?.Imported is not { } key) return;
        var users = LoginTexts.UsersOf(key);
        var question = $"Smazat klíč {key.Name}?\n\nZ tohoto počítače ho nepůjde obnovit. Původní soubor ani servery se nezmění."
            + (users.IsEmpty ? "" : $"\n\nMísto klíče se bude používat heslo:\n{LoginTexts.List(users)}");
        if (Dialog.Confirms(window, question, "Smazat klíč") && App.Current.DeleteKey(window, key)) Deleted?.Invoke();
    }
}
