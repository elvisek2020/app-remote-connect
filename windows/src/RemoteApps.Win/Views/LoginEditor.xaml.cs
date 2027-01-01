using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Nové přístupové údaje nebo úprava stávajících.</summary>
public partial class LoginEditor : Dialog
{
    private enum PasswordChange { Keep, Change, Remove }

    private readonly SharedLogin _original;
    private PasswordChange _password;

    public LoginEditor(SharedLogin login, bool isNew)
    {
        _original = login;
        InitializeComponent();
        Title = isNew ? "Nové přístupové údaje" : "Upravit přístupové údaje";
        KeyLabel.Target = Keys.Field;
        LoginName.Text = login.Name;
        Username.Text = login.Username;
        Keys.Method = login.SshLogin;
        var hasPassword = false;
        if (!isNew) App.Attempt(this, () => hasPassword = App.Current.Logins.HasPassword(login));
        Show(KeepButton, hasPassword);
        ShowPassword(hasPassword ? PasswordChange.Keep : PasswordChange.Change);
        var users = App.Current.Library.UsersOf(login);
        Note.Text = "Klíč se použije jen u Terminal / SSH, jinde heslo."
            + (users.IsEmpty ? "" : $"\nZměna platí všude, kde se údaje používají ({LoginTexts.Count(users)}).");
        Validate();
        Loaded += (_, _) => LoginName.Focus();
        Closed += (_, _) => Password.Clear();
    }

    internal Guid LoginId => _original.Id;

    private SharedLogin Edited
    {
        get
        {
            var edited = (_original with { Name = LoginName.Text, Username = Username.Text, SshLogin = Keys.Method }).Trimmed();
            return edited.Name.Length > 0 ? edited : edited with { Name = edited.Username };
        }
    }

    private void OnChanged(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        var edited = Edited;
        SaveButton.IsEnabled = edited.IsComplete;
        Show(NameHint, LoginName.Text.Length == 0);
        NameHint.Text = edited.Username.Length > 0 ? edited.Username : "Třeba Domácí servery";
        // Platné jméno účtu a přesto to nejde: zbývá název.
        Show(Problem, edited.Username.Length > 0 && !edited.IsComplete && (edited with { Name = "x" }).IsComplete);
    }

    private void ShowPassword(PasswordChange change)
    {
        _password = change;
        Password.Clear();
        Show(SavedPassword, change == PasswordChange.Keep);
        Show(NewPassword, change != PasswordChange.Keep);
        Show(Password, change == PasswordChange.Change);
        Show(PasswordHint, change == PasswordChange.Change);
        Show(Removed, change == PasswordChange.Remove);
        PasswordLabel.Target = change switch { PasswordChange.Keep => ChangeButton, PasswordChange.Change => Password, _ => KeepButton };
    }

    private void OnPasswordTyped(object sender, RoutedEventArgs e)
    {
        using var password = Password.SecurePassword;
        Show(PasswordHint, _password == PasswordChange.Change && password.Length == 0);
    }

    private void OnChangePassword(object sender, RoutedEventArgs e)
    {
        ShowPassword(PasswordChange.Change);
        UpdateLayout();
        Password.Focus();
    }

    private void OnRemovePassword(object sender, RoutedEventArgs e)
    {
        ShowPassword(PasswordChange.Remove);
        UpdateLayout();
        KeepButton.Focus();
    }

    private void OnKeepPassword(object sender, RoutedEventArgs e)
    {
        ShowPassword(PasswordChange.Keep);
        UpdateLayout();
        ChangeButton.Focus();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // Prázdné pole po „Změnit“ není přání heslo smazat, na to je „Odebrat“.
        var password = _password switch
        {
            PasswordChange.Remove => "",
            PasswordChange.Change when Password.Password is { Length: > 0 } entered => entered,
            _ => null,
        };
        if (App.Current.Save(this, Edited, password)) DialogResult = true;
    }
}
