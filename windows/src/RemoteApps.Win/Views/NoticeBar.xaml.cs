using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RemoteApps.Win.Views;

/// <summary>Krátké sdělení, které samo zmizí. Čas běží, jen když je vidět: ve skryté relaci počká, až na ni uživatel přejde.</summary>
public partial class NoticeBar : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(8) };

    public NoticeBar()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Hide();
        IsVisibleChanged += (_, _) => _timer.IsEnabled = IsVisible;
    }

    public void Show(string text)
    {
        Message.Text = text;
        Visibility = Visibility.Visible;
        // Novější sdělení začíná od začátku.
        _timer.Stop();
        _timer.IsEnabled = IsVisible;
        ConnectionWindow.Announce(Message);
    }

    public void Hide()
    {
        _timer.Stop();
        Visibility = Visibility.Collapsed;
    }

    /// <summary>Skryje jen tohle sdělení; novější nechá být.</summary>
    public void Hide(string? text)
    {
        if (Message.Text == text) Hide();
    }

    private void OnDismiss(object sender, RoutedEventArgs e) => Hide();
}
