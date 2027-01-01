using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Nové připojení nebo úprava stávajícího.</summary>
public partial class ProfileEditor : Dialog
{
    private readonly ConnectionProfile _original;
    private readonly Guid? _copyOf;
    private readonly Choice? _originalFolder;
    private readonly Choice? _originalLogin;
    private string? _icon, _color;
    /// <summary>Sdílená složka; platí, jen když je volba zaškrtnutá.</summary>
    private string? _folder;

    /// <param name="copyOf">Připojení, jehož kopií je <paramref name="profile"/>.</param>
    public ProfileEditor(ConnectionProfile profile, bool isNew, Guid? copyOf = null)
    {
        (_original, _copyOf) = (profile, copyOf);
        InitializeComponent();
        var kind = profile.Kind;
        var isWeb = kind == ProfileKind.Web;
        Title = (isNew, isWeb) switch { (true, true) => "Nový odkaz", (true, _) => "Nové připojení", (_, true) => "Upravit odkaz", _ => "Upravit připojení" };
        (_icon, _color) = (profile.Icon, profile.Color);
        KindIcon.Profile = profile;
        KindTitle.Text = kind.Title();
        HostHint.Text = kind switch
        {
            ProfileKind.Windows => "pc.local nebo 192.168.1.20",
            ProfileKind.Ssh => "server.local nebo 192.168.1.30",
            ProfileKind.Web => "https://nas.local:5001",
            _ => "mac.local nebo 192.168.1.10",
        };
        UsernameHint.Text = kind switch
        {
            ProfileKind.Windows => @"FIRMA\jana nebo e-mail účtu Microsoft",
            ProfileKind.Ssh => "Účet na serveru",
            _ => "Účet na Macu",
        };
        Requirement.Text = kind switch
        {
            ProfileKind.Windows => "Počítač musí mít zapnutou Vzdálenou plochu. Windows Home ji nemá.",
            ProfileKind.MacScreenSharing => "Mac musí mít zapnuté Sdílení obrazovky.",
            ProfileKind.Web => "Otevře se ve výchozím prohlížeči. Heslo vyplní jeho správce hesel.",
            _ => "",
        };
        Help.Text = kind == ProfileKind.Windows
            ? "Vzdálenou plochu zapneš na vzdáleném počítači v Nastavení › Systém › Vzdálená plocha."
            : "Sdílení obrazovky zapneš na Macu v Nastavení › Obecné › Sdílení.";
        ForgetServerItem.Header = kind == ProfileKind.Ssh ? "Klíč _serveru…" : "_Certifikát počítače…";
        AutomationProperties.SetHelpText(Host, $"Například {HostHint.Text}");
        AutomationProperties.SetHelpText(Username, UsernameHint.Text);
        MethodLabel.Target = Keys.Field;
        Show(Requirements, Requirement.Text.Length > 0);
        Show(Help, !isWeb);
        Show(SharesClipboard, kind != ProfileKind.Ssh);
        Show(FolderSection, kind == ProfileKind.Windows);
        Show(TmuxSection, kind == ProfileKind.Ssh);
        Show(TunnelSection, profile.UsesTunnel);
        Show(CheckSection, kind is ProfileKind.Windows or ProfileKind.Ssh);
        Show(Options, !isWeb);
        Show(OptionsLabel, Options.Visibility == Visibility.Visible);
        Show(MethodLabel, kind == ProfileKind.Ssh);
        Show(Keys, kind == ProfileKind.Ssh);
        Show(ForgetPasswordItem, !isWeb && App.Current.Logins.Of(profile) is null);
        Show(ForgetServerItem, kind is ProfileKind.Windows or ProfileKind.Ssh);
        Show(ForgetButton, !isNew && (ForgetPasswordItem.Visibility == Visibility.Visible || ForgetServerItem.Visibility == Visibility.Visible));

        Host.Text = isWeb ? profile.Url : profile.Host;
        Port.Text = profile.Port.ToString(CultureInfo.InvariantCulture);
        ProfileName.Text = profile.Name;
        Username.Text = profile.Username;
        SharesClipboard.IsChecked = profile.SharesClipboard;
        _folder = SharedFolder.Of(profile, App.Current.Settings.SharedFolders)?.Path;
        SharesFolder.IsChecked = _folder is not null;
        ShowFolder();
        UsesTunnel.IsChecked = profile.UsesTunnel;
        IsFavorite.IsChecked = profile.IsFavorite;
        if (kind == ProfileKind.Ssh) Keys.Method = profile.SshLogin;
        SkipsServerCheck.IsChecked = profile.SkipsServerCheck;
        UsesTmux.IsChecked = profile.Tmux is not null;
        TmuxName.Text = profile.Tmux ?? TmuxSession.StandardName;
        Folders.Fill(FolderChoices.Of(App.Current.Library.Tree, "Bez složky"), profile.Folder);
        _originalFolder = Folders.Chosen;
        ShowLogins(profile.Login);
        _originalLogin = Logins.Chosen;
        if (isWeb)
        {
            foreach (var element in new UIElement[] { PortLabel, Port, LoginsLabel, Logins, LoginSummary, OwnLogin }) Show(element, false);
            Grid.SetColumnSpan(Host, 3);
            Grid.SetColumnSpan(HostHint, 3);
        }
        Validate();
        Loaded += (_, _) =>
        {
            ProfileName.Focus();
            if (copyOf is not null) ProfileName.SelectAll();
        };
    }

    internal Guid ProfileId => _original.Id;

    /// <summary>Nečitelný port je 0, takže profil nejde uložit.</summary>
    private ushort EnteredPort => ushort.TryParse(Port.Text.Trimmed(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : (ushort)0;

    private SharedLogin? SharedLogin => Logins.Chosen?.Value is Guid id ? App.Current.Logins.Find(id) : null;

    private bool IsWeb => _original.Kind == ProfileKind.Web;

    private ConnectionProfile Edited
    {
        get
        {
            if (IsWeb)
                return (_original with
                {
                    Url = WebLink.Complete(Host.Text), Name = ProfileName.Text, IsFavorite = IsFavorite.IsChecked == true, Icon = _icon, Color = _color,
                    Folder = Folders.Chosen == _originalFolder ? _original.Folder : Folders.Chosen?.Value as Guid?,
                }).Trimmed();
            var edited = _original with
            {
                Host = Host.Text,
                Port = EnteredPort,
                Name = ProfileName.Text,
                Username = Username.Text,
                SharesClipboard = SharesClipboard.IsChecked == true,
                IsFavorite = IsFavorite.IsChecked == true,
                Icon = _icon,
                Color = _color,
                SkipsServerCheck = SkipsServerCheck.IsChecked == true,
                // Složka a přístupové údaje, které v tomhle počítači nejsou, se bez zásahu uživatele nemažou.
                Folder = Folders.Chosen == _originalFolder ? _original.Folder : Folders.Chosen?.Value as Guid?,
                Login = Equals(Logins.Chosen?.Value, _originalLogin?.Value) ? _original.Login : Logins.Chosen?.Value as Guid?,
                Tunnel = UsesTunnel.IsChecked == true ? _original.Tunnel : null,
                SshTunnel = UsesTunnel.IsChecked == true ? _original.SshTunnel : null,
            };
            return (_original.Kind == ProfileKind.Ssh ? edited with { SshLogin = Keys.Method, Tmux = UsesTmux.IsChecked == true ? TmuxName.Text.Trimmed() : null } : edited).Trimmed();
        }
    }

    private void OnChanged(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        // Volá se i během konstruktoru, dřív než jsou vyplněná všechna pole.
        var edited = Edited;
        AddressProblem.Text = IsWeb ? "Adresa odkazu začíná http:// nebo https:// a nepatří do ní jméno ani heslo." : "Port musí být číslo od 1 do 65535.";
        Show(AddressProblem, IsWeb ? Host.Text.Trimmed().Length > 0 && !edited.IsComplete : EnteredPort == 0 && Port.Text.Length > 0);
        Show(HostHint, Host.Text.Length == 0);
        Show(UsernameHint, Username.Text.Length == 0);
        Show(NameHint, ProfileName.Text.Length == 0);
        NameHint.Text = (IsWeb ? WebLink.Parse(edited.Url)?.DnsSafeHost : Host.Text.Trimmed()) is { Length: > 0 } host ? host : "Nemusíš vyplnit";
        var isTmuxValid = edited.Tmux is null || TmuxSession.IsValid(edited.Tmux);
        Show(TmuxDetails, UsesTmux.IsChecked == true);
        // Vysvětlení jen u toho, co je zapnuté, aby se okno vešlo i na malý monitor.
        Show(TmuxHelp, UsesTmux.IsChecked == true);
        Show(CheckWarning, SkipsServerCheck.IsChecked == true);
        CheckWarning.Text = Texts.SkippedServerCheck(sharesFolder: SharesFolder.IsChecked == true);
        Show(TmuxProblem, !isTmuxValid);
        TmuxProblem.Text = $"Název má nejvýš {TmuxSession.LongestName} znaků a smí v něm být jen písmena bez diakritiky, číslice, - a _.";
        // Odkaz na údaje, které tu nejsou, jméno účtu nedoplní.
        SaveButton.IsEnabled = edited.IsComplete && isTmuxValid && (edited.Kind != ProfileKind.Ssh || edited.Username.Length > 0 || SharedLogin is not null);
    }

    private void OnTmuxChanged(object sender, RoutedEventArgs e)
    {
        Validate();
        if (UsesTmux.IsChecked != true) return;
        UpdateLayout();
        TmuxName.Focus();
        TmuxName.SelectAll();
    }

    private void OnServerCheckChanged(object sender, RoutedEventArgs e)
    {
        Validate();
        if (SkipsServerCheck.IsChecked == true) ConnectionWindow.Announce(CheckWarning);
    }

    private void OnLook(object sender, RoutedEventArgs e)
    {
        var window = new LookWindow(_original with { Icon = _icon, Color = _color }) { Owner = this };
        if (window.ShowDialog() != true) return;
        (_icon, _color) = (window.ChosenIcon, window.ChosenColor);
        KindIcon.Profile = Edited;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var profile = Edited;
        if (!App.Attempt(this, () =>
        {
            if (_copyOf is { } original) App.Current.Library.SaveCopy(profile, original); else App.Current.Library.Save(profile);
        })) return;
        App.Current.Settings = App.Current.Settings.WithSharedFolder(profile, SharesFolder.IsChecked == true ? _folder : null);
        if (!App.Current.IsSettingsSaved && SharesFolder.IsChecked == true)
            MessageBox.Show(this, "Sdílenou složku se nepodařilo uložit na disk, takže platí jen do ukončení aplikace.", "Něco se nepovedlo", MessageBoxButton.OK, MessageBoxImage.Warning);
        DialogResult = true;
    }

    // Sdílená složka

    private void ShowFolder()
    {
        Show(FolderDetails, SharesFolder.IsChecked == true);
        // Zmiňuje i sdílenou složku.
        Validate();
        FolderPath.Text = _folder ?? "";
        FolderPath.ToolTip = _folder;
    }

    private void OnFolderChanged(object sender, RoutedEventArgs e)
    {
        if (SharesFolder.IsChecked == true && _folder is null) PickFolder();
        // Bez složky není co sdílet.
        if (_folder is null) SharesFolder.IsChecked = false;
        ShowFolder();
    }

    private void OnPickFolder(object sender, RoutedEventArgs e)
    {
        PickFolder();
        ShowFolder();
    }

    private void PickFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Složka pro vzdálený počítač", InitialDirectory = _folder ?? "" };
        if (dialog.ShowDialog(this) != true) return;
        if (SharedFolder.IsSupported(dialog.FolderName)) _folder = dialog.FolderName;
        else MessageBox.Show(this, "Sdílet jde jen složka na disku s písmenem. Síťovou složku napřed připoj v Průzkumníku jako síťovou jednotku.", "Sdílená složka", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // Přihlášení

    private void ShowLogins(Guid? selected) => Logins.Fill(
    [
        new(null, "Vlastní"),
        .. App.Current.Logins.Logins.Select(login => new Choice(login.Id, login.Name, Detail: login.Username)),
        new(null, "Nové…", IsAction: true),
    ], selected);

    private void OnLoginChanged(object sender, SelectionChangedEventArgs e)
    {
        var shared = SharedLogin;
        Show(OwnLogin, shared is null);
        Show(LoginSummary, shared is not null);
        if (shared is not null) LoginSummary.Text = $"Účet {shared.Username}, {LoginTexts.Method(shared, withKey: _original.Kind == ProfileKind.Ssh)}.";
        Validate();
    }

    private void OnNewLogin()
    {
        // Co už je tady napsané, nemusí uživatel psát znovu.
        var editor = new LoginEditor(new() { Username = Username.Text.Trimmed(), SshLogin = _original.Kind == ProfileKind.Ssh ? Keys.Method : new SshLoginMethod.Password() }, isNew: true) { Owner = this };
        if (editor.ShowDialog() == true) ShowLogins(editor.LoginId);
        // V okně údajů šlo klíče importovat i mazat.
        if (_original.Kind == ProfileKind.Ssh) Keys.Reload();
        Logins.Focus();
    }

    // Zapomínání

    private void OnForget(object sender, RoutedEventArgs e)
    {
        ForgetButton.ContextMenu.PlacementTarget = ForgetButton;
        ForgetButton.ContextMenu.IsOpen = true;
    }

    private void OnForgetPassword(object sender, RoutedEventArgs e)
    {
        var question = "Zapomenout uložené heslo?\n\nPři dalším připojení ho zadáš znovu."
            + (_original.Kind == ProfileKind.Ssh ? " Heslo uložené s importovaným klíčem zůstane, odstraníš ho smazáním klíče." : "");
        if (Confirms(this, question, "Zapomenout heslo") && App.Current.ForgetPassword(this, _original)) ShowForgotten(ForgetPasswordItem, "Heslo je zapomenuté");
    }

    private void OnForgetServer(object sender, RoutedEventArgs e)
    {
        if (_original.IdentityServer is not { } server) return;
        var (question, done) = _original.Kind == ProfileKind.Ssh
            ? ("Zapomenout klíč SSH serveru?\n\nPři dalším připojení ověříš otisk klíče znovu.", "Klíč serveru je zapomenutý")
            : ("Zapomenout certifikát počítače?\n\nPři dalším připojení ověříš otisk certifikátu znovu.", "Certifikát je zapomenutý");
        if (Confirms(this, $"{question} Pokud je soubor se známými servery poškozený, zapomenou se klíče všech počítačů.", "Zapomenout")
            && App.Current.ForgetServer(this, server)) ShowForgotten(ForgetServerItem, done);
    }

    private void ShowForgotten(MenuItem item, string done)
    {
        item.IsEnabled = false;
        Forgotten.Text = done;
        ConnectionWindow.Announce(Forgotten);
    }
}
