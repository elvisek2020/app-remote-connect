using System.Windows;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Ikona a barva připojení. Uloží se až s celým připojením.</summary>
public partial class LookWindow : Dialog
{
    public LookWindow(ConnectionProfile profile)
    {
        InitializeComponent();
        Look.Fill(profile.Icon, profile.Color, profile.Kind);
        Loaded += (_, _) => Look.MoveFocus(new(System.Windows.Input.FocusNavigationDirection.First));
    }

    internal string? ChosenIcon => Look.Icon;
    internal string? ChosenColor => Look.Color;

    private void OnUse(object sender, RoutedEventArgs e) => DialogResult = true;
}
