using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Připojení na adresu, která není v seznamu.</summary>
public partial class QuickConnectWindow : Dialog
{
    private QuickAddress? _address;
    /// <summary>Poslední odhad podle adresy. Volbu uživatele přebije, jen když se změní.</summary>
    private ProfileKind? _guess;

    public QuickConnectWindow(string address)
    {
        InitializeComponent();
        Address.Text = address;
        Validate();
        Loaded += (_, _) =>
        {
            Address.Focus();
            Address.CaretIndex = Address.Text.Length;
        };
    }

    /// <summary>Dočasné připojení, až ho uživatel potvrdí.</summary>
    internal ConnectionProfile? Target { get; private set; }

    private ProfileKind? Kind => Windows.IsChecked == true ? ProfileKind.Windows : Mac.IsChecked == true ? ProfileKind.MacScreenSharing : Ssh.IsChecked == true ? ProfileKind.Ssh : null;

    private void OnAddressChanged(object sender, TextChangedEventArgs e)
    {
        var guess = QuickAddress.Parse(Address.Text).Address?.Kind;
        if (guess is not null && guess != _guess) (guess switch { ProfileKind.Windows => Windows, ProfileKind.Ssh => Ssh, _ => Mac }).IsChecked = true;
        _guess = guess;
        Validate();
    }

    private void OnKindChosen(object sender, RoutedEventArgs e) => Validate();

    private void Validate()
    {
        (_address, var problem) = QuickAddress.Parse(Address.Text);
        // Terminál se bez účtu nepřihlásí a nezeptá se na něj.
        var needsAccount = _address is { Username.Length: 0 } && Kind == ProfileKind.Ssh;
        if (needsAccount) problem = $"Pro SSH napiš i účet, třeba jana@{_address!.Host}.";
        else if (_address is not null && Kind is null) problem = "Vyber, čím se připojit.";
        AddressHint.Visibility = Address.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Problem.Text = problem ?? "";
        Show(Problem, problem is not null);
        ConnectButton.IsEnabled = _address is not null && Kind is not null && !needsAccount;
    }

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        if (_address is null || Kind is not { } kind) return;
        Target = _address.Profile(kind);
        DialogResult = true;
    }
}
