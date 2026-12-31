using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Úprava připojení k Macu. Ostatní druhy profilů se tu neotevírají.</summary>
public partial class ProfileEditor : Window
{
    private readonly ConnectionProfile _original;

    public ProfileEditor(ConnectionProfile profile, bool isNew)
    {
        _original = profile;
        InitializeComponent();
        Title = isNew ? "Nový Mac" : "Upravit připojení";
        Host.Text = profile.Host;
        Port.Text = profile.Port.ToString(CultureInfo.InvariantCulture);
        ProfileName.Text = profile.Name;
        Username.Text = profile.Username;
        SharesClipboard.IsChecked = profile.SharesClipboard;
        UsesTunnel.IsChecked = profile.Tunnel is not null;
        TunnelSection.Visibility = profile.Tunnel is null ? Visibility.Collapsed : Visibility.Visible;
        ForgetButton.Visibility = isNew ? Visibility.Collapsed : Visibility.Visible;
        Validate();
        Loaded += (_, _) => Host.Focus();
    }

    internal Guid ProfileId => _original.Id;

    /// <summary>Nečitelný port je 0, takže profil nejde uložit.</summary>
    private ushort EnteredPort => ushort.TryParse(Port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : (ushort)0;

    private ConnectionProfile Edited => (_original with
    {
        Host = Host.Text,
        Port = EnteredPort,
        Name = ProfileName.Text,
        Username = Username.Text,
        SharesClipboard = SharesClipboard.IsChecked == true,
        Tunnel = UsesTunnel.IsChecked == true ? _original.Tunnel : null,
    }).Trimmed();

    private void OnChanged(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        // Volá se i během konstruktoru, dřív než jsou vyplněná všechna pole.
        PortProblem.Visibility = EnteredPort == 0 && Port.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = Edited.IsComplete;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var profile = Edited;
        if (profile.IsComplete && App.Attempt(this, () => App.Current.Profiles.Save(profile))) DialogResult = true;
    }

    private void OnForget(object sender, RoutedEventArgs e)
    {
        if (!App.Current.ForgetPassword(this, _original)) return;
        ForgetButton.IsEnabled = false;
        ForgetButton.Content = "Heslo je zapomenuté";
    }
}
