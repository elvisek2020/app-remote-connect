using System.Windows;

namespace RemoteApps.Win.Views;

/// <summary>Otázka, na které tlačítko říká, co udělá. Výchozí je Zrušit.</summary>
public partial class ConfirmWindow : Dialog
{
    public ConfirmWindow(string question, string message, string action)
    {
        InitializeComponent();
        (Title, Message.Text, AcceptButton.Content) = (question, message, action);
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
