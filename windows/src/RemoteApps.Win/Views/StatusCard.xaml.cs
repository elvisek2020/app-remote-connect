using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Views;

/// <summary>Co se s připojením děje, když zrovna neběží, a otázky, které při něm padnou: heslo, heslo ke klíči a schválení
/// serveru. Není to dialog, aby okno na pozadí nikomu nevzalo klávesnici.</summary>
public partial class StatusCard : UserControl
{
    private const string CertificateCommand =
        @"gci 'Cert:\LocalMachine\Remote Desktop' | % { [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($_.RawData)).Replace('-',':') }";

    private IRemoteConnection? _connection;
    /// <summary>Otázka, která je právě vidět.</summary>
    private SessionPrompt? _prompt;

    public StatusCard()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => Animate();
    }

    /// <summary>Vedle stromu může být na kartu málo místa. Formuláře mají šířku danou, aby se neměnila s textem, takže se v něm zúží.</summary>
    protected override Size MeasureOverride(Size constraint)
    {
        // Okraje a rámeček karty.
        var available = Math.Max(200, constraint.Width - 50);
        foreach (var form in new[] { Status, LoginForm, PassphraseForm }) form.Width = Math.Min(332, available);
        TrustForm.Width = Math.Min(460, available);
        return base.MeasureOverride(constraint);
    }

    /// <summary>Připojit znovu.</summary>
    public event Action? RetryRequested;
    public event Action? CloseRequested;
    /// <summary>Prvek by měl dostat klávesnici, pokud je okno aktivní.</summary>
    public event Action<UIElement>? FocusRequested;

    /// <summary>Karta je vedle posledního výstupu, který by zavření okna zahodilo. Esc pak okno nezavírá: v terminálu se
    /// mačká pořád a přerušené spojení by si ho snadno vyložilo po svém.</summary>
    public bool IsBesideOutput { get; set; }

    /// <summary>Karta patří oknu se soubory, ne terminálu.</summary>
    public bool IsForFiles { get; set; }

    public void Show(IRemoteConnection connection)
    {
        _connection = connection;
        Visibility = Visible(connection.State is not SessionState.Connected);
        if (connection.State is SessionState.Connected)
        {
            Clear();
            StatusTitle.Text = "";
        }
        else if (connection.Login.Pending is not { } prompt)
        {
            Clear();
            ShowStatus(connection.State, connection.Profile.Kind);
        }
        else if (!ReferenceEquals(prompt, _prompt))
        {
            Clear();
            _prompt = prompt;
            // Až otázka zmizí, má se stav znovu ohlásit.
            StatusTitle.Text = "";
            switch (prompt)
            {
                case SessionPrompt.Login login: ShowLogin(login, connection.Profile); break;
                case SessionPrompt.Passphrase passphrase: ShowPassphrase(passphrase, connection.Profile); break;
                case SessionPrompt.Trust trust: ShowTrust(trust, connection.Profile.Kind); break;
            }
        }
    }

    /// <summary>Zahodí otázku i s rozepsaným heslem.</summary>
    public void Clear()
    {
        _prompt = null;
        LoginPassword.Clear();
        Passphrase.Clear();
        Show(Status);
    }

    private void Show(UIElement form)
    {
        foreach (var other in new[] { Status, LoginForm, PassphraseForm, TrustForm }) other.Visibility = Visible(other == form);
        form.UpdateLayout();
    }

    private static Visibility Visible(bool isVisible) => isVisible ? Visibility.Visible : Visibility.Collapsed;

    // Stav

    private void ShowStatus(SessionState state, ProfileKind kind)
    {
        switch (state)
        {
            case SessionState.Connecting connecting:
                ShowStatus(connecting.Phase?.Title(kind) ?? "Připojuji", connecting.Phase?.Advice(kind), close: "Zrušit");
                break;
            case SessionState.Reconnecting reconnecting:
                ShowStatus("Spojení se přerušilo", $"Obnovuji ho, pokus {reconnecting.Attempt}.", close: "Odpojit", interrupts: true);
                break;
            case SessionState.Failed failed:
                ShowStatus(IsForFiles ? failed.Kind.FilesTitle(kind) : failed.Kind.Title(kind), IsForFiles ? failed.Kind.FilesAdvice(kind) : failed.Kind.Advice(kind), failed.Detail, retry: "Zkusit znovu", isWarning: true);
                break;
            case SessionState.Ended ended:
                ShowStatus(ended.Reason.Kind.Title(kind), ended.Reason.Kind.Advice(kind), ended.Reason.Detail, retry: "Připojit znovu");
                break;
            default:
                ShowStatus("Odpojeno", null, retry: "Připojit");
                break;
        }
    }

    /// <summary>Chyba, která není v připojení, třeba chybějící součást Windows.</summary>
    public void ShowProblem(string title, string detail) => ShowStatus(title, null, detail, retry: "Zkusit znovu", isWarning: true);

    /// <param name="retry">Null znamená, že se právě připojuje.</param>
    /// <param name="interrupts">Stav přišel uprostřed práce, takže rozepsané klávesy nepatří jemu.</param>
    private void ShowStatus(string title, string? advice, string? detail = null, string close = "Zavřít", string? retry = null,
        bool isWarning = false, bool interrupts = false)
    {
        CloseButton.IsCancel = !interrupts && !IsBesideOutput;
        var isNew = StatusTitle.Text != title;
        StatusIcon.Visibility = Visible(isWarning);
        StatusProgress.Visibility = Visible(retry is null);
        Animate();
        StatusTitle.Text = title;
        StatusAdvice.Text = advice ?? "";
        StatusAdvice.Visibility = Visible(!string.IsNullOrEmpty(advice));
        StatusDetail.Text = detail ?? "";
        StatusDetail.Visibility = Visible(!string.IsNullOrEmpty(detail));
        CloseButton.Content = close;
        RetryButton.Content = retry;
        RetryButton.Visibility = Visible(retry is not null);
        if (!isNew) return;
        ConnectionWindow.Announce(StatusTitle);
        // Během připojování ne tlačítko: podržený Enter ze seznamu by ho hned stiskl a připojení zrušil.
        if (retry is not null) FocusRequested?.Invoke(RetryButton);
        else if (!interrupts || !IsBesideOutput) FocusRequested?.Invoke(this);
    }

    /// <summary>Neurčitý průběh se animuje, i když není vidět, třeba ve skryté záložce.</summary>
    private void Animate() => StatusProgress.IsIndeterminate = IsVisible && StatusProgress.Visibility == Visibility.Visible;

    private void OnRetry(object sender, RoutedEventArgs e) => RetryRequested?.Invoke();
    private void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    // Heslo k účtu

    private void ShowLogin(SessionPrompt.Login prompt, ConnectionProfile profile)
    {
        var isRetry = prompt.Request.Attempt > 1;
        LoginTitle.Text = profile.DisplayName;
        LoginAccount.Text = profile.Kind switch
        {
            _ when prompt.Shared is { } shared => $"Účet {prompt.Username} z přístupových údajů {shared.Name}",
            ProfileKind.Ssh => $"Účet {prompt.Username} na SSH serveru",
            ProfileKind.Windows => "Účet na vzdáleném počítači s Windows",
            _ => "Účet na vzdáleném Macu",
        };
        LoginHint.Text = "Samotný klíč k přihlášení nestačil. Server ho nejspíš nezná (patří do souboru ~/.ssh/authorized_keys), nebo chce i heslo.";
        LoginHint.Visibility = Visible(!isRetry && App.Current.Logins.Resolve(profile) is { Kind: ProfileKind.Ssh, SshLogin: not SshLoginMethod.Password });
        LoginProblem.Text = profile.Kind switch
        {
            ProfileKind.Ssh => "Jméno nebo heslo nesouhlasí.",
            ProfileKind.Windows => "Jméno nebo heslo nesouhlasí. PIN místo hesla nejde použít.",
            _ => "Jméno nebo heslo nesouhlasí, nebo účet nesmí sdílet obrazovku.",
        };
        LoginProblem.Visibility = Visible(isRetry);
        LoginNameField.Visibility = Visible(prompt.AsksForUsername);
        LoginRemember.Content = prompt.Shared is null ? "U_ložit heslo v tomto počítači" : "U_ložit heslo do přístupových údajů";
        LoginRemember.Visibility = Visible(prompt.CanRemember);
        LoginShared.Visibility = Visible(prompt.Shared is not null);
        if (prompt.Shared is { } login)
        {
            var others = App.Current.Library.UsersOf(login).Profiles.Count(user => user.Id != profile.Id);
            LoginShared.Text = others == 0 ? $"Údaje {login.Name} používá jen tohle připojení." : $"Údaje {login.Name} {(others is > 1 and < 5 ? "používají" : "používá")} i {LoginTexts.Others(others)}.";
        }
        // Po odmítnutí zůstane jméno, které uživatel zadal; opravuje se nejspíš jen heslo.
        if (!isRetry || !prompt.AsksForUsername || LoginName.Text.Length == 0) LoginName.Text = prompt.Username;
        ValidateLogin();
        Show(LoginForm);
        FocusRequested?.Invoke(prompt.AsksForUsername && LoginName.Text.Length == 0 ? LoginName : LoginPassword);
        if (isRetry) ConnectionWindow.Announce(LoginProblem);
    }

    private void OnLoginNameChanged(object sender, TextChangedEventArgs e) => ValidateLogin();
    private void OnLoginPasswordChanged(object sender, RoutedEventArgs e) => ValidateLogin();
    private void ValidateLogin() => LoginButton.IsEnabled = LoginName.Text.Trimmed().Length > 0 && HasText(LoginPassword);

    /// <summary>Délka místo textu: ten by při každém stisku nechal v paměti další kopii hesla.</summary>
    private static bool HasText(PasswordBox box)
    {
        using var password = box.SecurePassword;
        return password.Length > 0;
    }

    private void OnLogin(object sender, RoutedEventArgs e)
    {
        if (_prompt is not SessionPrompt.Login prompt) return;
        var credentials = new Credentials(LoginName.Text.Trimmed(), LoginPassword.Password);
        LoginPassword.Clear();
        _connection?.Login.Answer(prompt, credentials, LoginRemember.IsChecked == true);
    }

    // Heslo ke klíči

    private void ShowPassphrase(SessionPrompt.Passphrase prompt, ConnectionProfile profile)
    {
        var isRetry = prompt.Request.Attempt > 1;
        PassphraseTitle.Text = profile.DisplayName;
        PassphraseKey.Text = $"Klíč {prompt.Request.KeyName}";
        PassphraseProblem.Visibility = Visible(isRetry);
        PassphraseButton.IsEnabled = false;
        Show(PassphraseForm);
        FocusRequested?.Invoke(Passphrase);
        if (isRetry) ConnectionWindow.Announce(PassphraseProblem);
    }

    private void OnPassphraseChanged(object sender, RoutedEventArgs e) => PassphraseButton.IsEnabled = HasText(Passphrase);

    private void OnPassphrase(object sender, RoutedEventArgs e)
    {
        if (_prompt is not SessionPrompt.Passphrase prompt) return;
        var passphrase = Passphrase.Password;
        Passphrase.Clear();
        _connection?.Login.Answer(prompt, passphrase);
    }

    // Totožnost serveru

    private void ShowTrust(SessionPrompt.Trust prompt, ProfileKind kind)
    {
        var request = prompt.Request;
        var isCertificate = kind == ProfileKind.Windows;
        TrustTitle.Text = isCertificate ? "Ověření počítače" : "Ověření serveru";
        TrustServer.Text = request.Server.ToString();
        TrustChanged.Text = isCertificate
            ? "Počítač se prokázal jiným certifikátem než dřív. Windows si ho občas obnoví samy, může to ale být i cizí počítač. Spojení je zablokované a heslo se neodeslalo. Pokud je změna v pořádku, zapomeň starý certifikát v úpravě připojení."
            : "Server se prokázal jiným klíčem než dřív. Může jít o přeinstalovaný počítač, ale i o útok. Spojení je zablokované. Pokud víš, proč se klíč změnil, zapomeň ten starý v úpravě připojení.";
        // Rychlé připojení žádnou úpravu nemá.
        if (_connection!.Login.IsTemporary) TrustChanged.Text += " Když tenhle počítač v seznamu nemáš, nejdřív ho tam přidej.";
        TrustExplanation.Text = isCertificate
            ? "Windows certifikát tohoto počítače neověřily a ty jsi ho zatím neschválil. Počítače si ho většinou vystavují samy, může to ale být i cizí počítač. Heslo se odešle až po schválení."
            : "K tomuto serveru se připojuješ poprvé. Porovnej otisk s tím, který ukáže přímo server. Heslo se odešle až po schválení.";
        TrustPreviousFingerprint.Text = request.PreviousFingerprint ?? "";
        TrustLabel.Content = prompt.IsChanged ? "Nový otisk" : isCertificate ? "Otisk certifikátu" : $"Otisk klíče ({request.Algorithm.Replace("_", "__")})";
        TrustFingerprint.Text = request.Fingerprint;
        TrustHelpText.Text = isCertificate
            ? "Na vzdáleném počítači spusť PowerShell jako správce a v něm tenhle příkaz. Okno certifikátu ve Windows ukazuje jiný, kratší otisk."
            : "Na serveru spusť tenhle příkaz. Vypíše otisky všech jeho klíčů, jeden z nich má být stejný.";
        TrustCommand.Text = isCertificate ? CertificateCommand : "for k in /etc/ssh/ssh_host_*_key.pub; do ssh-keygen -lf $k; done";
        TrustHelp.IsExpanded = false;
        TrustCancelButton.Content = prompt.IsChanged ? "Zavřít" : "Zrušit";
        foreach (var element in new UIElement[] { TrustChanged, TrustPrevious }) element.Visibility = Visible(prompt.IsChanged);
        foreach (var element in new UIElement[] { TrustExplanation, TrustHelp, TrustOnceButton, TrustButton }) element.Visibility = Visible(!prompt.IsChanged);
        Show(TrustForm);
        FocusRequested?.Invoke(prompt.IsChanged ? TrustCancelButton : TrustFingerprint);
    }

    private void OnTrustOnce(object sender, RoutedEventArgs e) => Answer(TrustAnswer.Once);
    private void OnTrust(object sender, RoutedEventArgs e) => Answer(TrustAnswer.Remember);

    private void Answer(TrustAnswer answer)
    {
        if (_prompt is SessionPrompt.Trust prompt) _connection?.Login.Answer(prompt, answer);
    }

    private void OnCancelPrompt(object sender, RoutedEventArgs e)
    {
        switch (_prompt)
        {
            case SessionPrompt.Login login: _connection?.Login.Answer(login, null); break;
            case SessionPrompt.Passphrase passphrase: _connection?.Login.Answer(passphrase, null); break;
            case SessionPrompt.Trust: Answer(TrustAnswer.Refuse); break;
        }
    }
}
