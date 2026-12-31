using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using RemoteApps.Kit;
using RemoteApps.Ssh;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Úprava připojení k Macu, k počítači s Windows nebo k SSH serveru.</summary>
public partial class ProfileEditor : Window
{
    /// <param name="Key">Importovaný klíč, pokud ho tenhle počítač má.</param>
    private sealed record LoginChoice(SshLoginMethod Method, string Title, SshKeyInfo? Key = null)
    {
        /// <summary>Tohle přečte čtečka obrazovky.</summary>
        public override string ToString() => Title;
    }

    private readonly ConnectionProfile _original;

    public ProfileEditor(ConnectionProfile profile, bool isNew)
    {
        _original = profile;
        InitializeComponent();
        var kind = profile.Kind;
        Title = !isNew ? "Upravit připojení" : kind switch
        {
            ProfileKind.Windows => "Nové Windows",
            ProfileKind.Ssh => "Nový SSH server",
            _ => "Nový Mac",
        };
        AddressHint.Text = kind switch
        {
            ProfileKind.Windows => "Například pc.local nebo 192.168.1.20",
            ProfileKind.Ssh => "Například server.local nebo 192.168.1.30",
            _ => "Například mac.local nebo 192.168.1.10",
        };
        UsernameLabel.Content = kind == ProfileKind.MacScreenSharing ? "_Uživatel na Macu" : "_Uživatel";
        UsernameHint.Text = kind switch
        {
            ProfileKind.Windows => @"Jméno účtu, třeba FIRMA\jana, nebo e-mail účtu Microsoft",
            ProfileKind.Ssh => "Jméno účtu na serveru, bez něj připojení nejde uložit",
            _ => "",
        };
        Footer.Text = kind switch
        {
            ProfileKind.Windows => "Ve Windows zapni Nastavení › Systém › Vzdálená plocha. Windows Home ji nemá.",
            ProfileKind.MacScreenSharing =>
                "Na Macu zapni Nastavení › Obecné › Sdílení › Sdílení obrazovky. Kvůli kritické chybě CVE-2026-65400 potřebuje aspoň macOS 26.6.1, 15.7.9 nebo 14.8.9.",
            _ => "",
        };
        ForgetServerButton.Content = kind == ProfileKind.Ssh ? "Zapomenout klíč SSH _serveru…" : "Zapomenout _certifikát počítače…";
        AutomationProperties.SetHelpText(Host, AddressHint.Text);
        AutomationProperties.SetHelpText(Username, UsernameHint.Text);
        Show(UsernameHint, UsernameHint.Text.Length > 0);
        Show(Footer, Footer.Text.Length > 0);
        Show(SharesClipboard, kind != ProfileKind.Ssh);
        Show(TunnelSection, kind == ProfileKind.MacScreenSharing && profile.Tunnel is not null);
        Show(SshSection, kind == ProfileKind.Ssh);
        Show(ForgetSection, !isNew);
        Show(ForgetServerButton, kind is ProfileKind.Windows or ProfileKind.Ssh);

        Host.Text = profile.Host;
        Port.Text = profile.Port.ToString(CultureInfo.InvariantCulture);
        ProfileName.Text = profile.Name;
        Username.Text = profile.Username;
        SharesClipboard.IsChecked = profile.SharesClipboard;
        UsesTunnel.IsChecked = profile.Tunnel is not null;
        if (kind == ProfileKind.Ssh) ShowKeys(profile.SshLogin);
        Validate();
        Loaded += (_, _) => Host.Focus();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Vlastní okno ještě nemusí být na svém místě.
        if (WorkArea(Owner ?? this) is var (top, bottom)) MaxHeight = bottom - top;
    }

    /// <summary>Okno po výběru klíče povyroste. Zůstane uprostřed, ale celé na monitoru, hlavně titulek, za který se dá
    /// přetáhnout. Na malém monitoru se místo toho posouvá obsah.</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (!IsLoaded) return;
        var centered = Top - (sizeInfo.NewSize.Height - sizeInfo.PreviousSize.Height) / 2;
        if (WorkArea(this) is var (top, bottom))
        {
            // Okno mohl uživatel přetáhnout na jiný monitor.
            MaxHeight = bottom - top;
            centered = Math.Max(top, Math.Min(centered, bottom - sizeInfo.NewSize.Height));
        }
        Top = centered;
    }

    /// <summary>Svislý rozsah monitoru s oknem bez hlavního panelu, v jednotkách WPF.</summary>
    private static (double Top, double Bottom)? WorkArea(Window window)
    {
        var info = new Native.MonitorInfo { Size = (uint)Marshal.SizeOf<Native.MonitorInfo>() };
        var monitor = Native.MonitorFromWindow(new WindowInteropHelper(window).Handle, Native.MonitorNearest);
        if (!Native.GetMonitorInfo(monitor, ref info)) return null;
        var scale = VisualTreeHelper.GetDpi(window).DpiScaleY;
        return (info.Work.Top / scale, info.Work.Bottom / scale);
    }

    internal Guid ProfileId => _original.Id;

    private static void Show(UIElement element, bool isVisible) => element.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Nečitelný port je 0, takže profil nejde uložit.</summary>
    private ushort EnteredPort => ushort.TryParse(Port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : (ushort)0;

    private ConnectionProfile Edited
    {
        get
        {
            var edited = _original with
            {
                Host = Host.Text,
                Port = EnteredPort,
                Name = ProfileName.Text,
                Username = Username.Text,
                SharesClipboard = SharesClipboard.IsChecked == true,
                Tunnel = UsesTunnel.IsChecked == true ? _original.Tunnel : null,
            };
            return (SelectedLogin is { } login ? edited with { SshLogin = login.Method } : edited).Trimmed();
        }
    }

    private void OnChanged(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        // Volá se i během konstruktoru, dřív než jsou vyplněná všechna pole.
        Show(PortProblem, EnteredPort == 0 && Port.Text.Length > 0);
        SaveButton.IsEnabled = Edited.IsComplete;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var profile = Edited;
        if (profile.IsComplete && App.Attempt(this, () => App.Current.Profiles.Save(profile))) DialogResult = true;
    }

    // Přihlášení k SSH

    private LoginChoice? SelectedLogin => LoginMethod.SelectedItem as LoginChoice;

    private void ShowKeys(SshLoginMethod selected)
    {
        IReadOnlyList<SshKeyInfo> keys = [];
        App.Attempt(this, () => keys = App.Current.Keys.List());
        List<LoginChoice> choices =
        [
            new(new SshLoginMethod.Password(), "Heslem"),
            new(new SshLoginMethod.DeviceKey(), "Klíčem tohoto počítače"),
            .. keys.Select(key => new LoginChoice(new SshLoginMethod.ImportedKey(key.Id), key.Name, key)),
        ];
        if (!choices.Exists(choice => choice.Method == selected)) choices.Add(new(selected, "Klíč už tu není"));
        LoginMethod.ItemsSource = choices;
        LoginMethod.SelectedItem = choices.Find(choice => choice.Method == selected);
        var unreadable = App.Current.Keys.UnreadableFiles;
        UnreadableKeys.Text = $"Nešlo načíst klíče: {string.Join(", ", unreadable)}. Soubory zůstaly ve složce {Platform.DpapiSshKeyStore.DefaultDirectory}.";
        Show(UnreadableKeys, unreadable.Count > 0);
    }

    private void OnLoginMethodChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedLogin is not { } login) return;
        string? line = null;
        if (login.Method is SshLoginMethod.DeviceKey)
            App.Attempt(this, () => line = SshKeyFiles.DeviceKeyLine(App.Current.Keys, $"RemoteApps-{Environment.MachineName}"));
        else line = login.Key?.AuthorizedKeysLine();

        PublicKey.Text = line ?? "";
        KeyFingerprint.Text = login.Key?.Fingerprint() ?? "";
        CopyKeyButton.Content = "_Zkopírovat veřejný klíč";
        LoginMethodHint.Text = login.Method switch
        {
            SshLoginMethod.DeviceKey =>
                "Klíč vznikl v tomhle počítači a jeho tajná část ho neopustí. Veřejný klíč přidej na serveru jako řádek do souboru ~/.ssh/authorized_keys. Dokud tam nebude, zeptá se aplikace na heslo.",
            SshLoginMethod.ImportedKey => "Klíč je jen v tomhle počítači, zašifrovaný pro tvůj účet Windows. Když ho server nepřijme, zeptá se aplikace na heslo.",
            _ => "Klíč, který už na serveru používáš, můžeš importovat.",
        };
        Show(KeySection, line is not null);
        Show(FingerprintSection, login.Key is not null);
        Show(DeleteKeyButton, login.Key is not null);
        Show(ForgetHint, login.Key is not null);
        Validate();
    }

    private void OnImportKey(object sender, RoutedEventArgs e)
    {
        var import = new ImportKeyWindow { Owner = this };
        if (import.ShowDialog() == true) ShowKeys(new SshLoginMethod.ImportedKey(import.ImportedKey!.Id));
    }

    private void OnCopyKey(object sender, RoutedEventArgs e) =>
        CopyKeyButton.Content = App.Current.TryCopy(PublicKey.Text) ? "Zkopírováno" : "Schránka je obsazená, zkus to znovu";

    private void OnDeleteKey(object sender, RoutedEventArgs e)
    {
        if (SelectedLogin?.Key is not { } key) return;
        var users = App.Current.ProfilesUsing(key).Select(profile => profile.DisplayName).ToList();
        var question = $"Smazat klíč {key.Name}?\n\nZ tohoto počítače ho nepůjde obnovit. Původní soubor ani servery se nezmění."
            + (users.Count == 0 ? "" : $"\n\nNa heslo se přepnou připojení: {string.Join(", ", users)}.");
        if (Confirms(question, "Smazat klíč") && App.Current.DeleteKey(this, key)) ShowKeys(new SshLoginMethod.Password());
    }

    private bool Confirms(string question, string title) =>
        MessageBox.Show(this, question, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    // Zapomínání

    private void OnForgetPassword(object sender, RoutedEventArgs e)
    {
        if (!App.Current.ForgetPassword(this, _original)) return;
        ForgetPasswordButton.IsEnabled = false;
        ForgetPasswordButton.Content = "Heslo je zapomenuté";
    }

    private void OnForgetServer(object sender, RoutedEventArgs e)
    {
        if (_original.IdentityServer is not { } server) return;
        var (question, done) = _original.Kind == ProfileKind.Ssh
            ? ("Zapomenout klíč SSH serveru?\n\nPři dalším připojení ověříš otisk klíče znovu.", "Klíč serveru je zapomenutý")
            : ("Zapomenout certifikát počítače?\n\nPři dalším připojení ověříš otisk certifikátu znovu.", "Certifikát je zapomenutý");
        if (!Confirms($"{question} Pokud je soubor se známými servery poškozený, zapomenou se klíče všech počítačů.", "Zapomenout")
            || !App.Current.ForgetServer(this, server)) return;
        ForgetServerButton.IsEnabled = false;
        ForgetServerButton.Content = done;
    }
}
