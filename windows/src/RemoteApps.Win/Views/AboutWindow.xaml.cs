using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace RemoteApps.Win.Views;

/// <summary>Verze a licence cizích součástí. Text vyrábí Licenses/generate.py.</summary>
public partial class AboutWindow : Window
{
    /// <summary>Licence po součástech; celý text najednou by se zobrazoval několik vteřin.</summary>
    private readonly List<string> _licenses;

    public AboutWindow()
    {
        InitializeComponent();
        var assembly = Assembly.GetExecutingAssembly();
        Version.Text = $"Verze {assembly.GetName().Version?.ToString(3)}";
        using (var icon = assembly.GetManifestResourceStream("app.ico"))
            Logo.Source = BitmapDecoder.Create(icon!, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.MaxBy(frame => frame.PixelWidth);
        using var licenses = new StreamReader(assembly.GetManifestResourceStream("licenses.txt")!);
        _licenses = [.. licenses.ReadToEnd().Split('\f')];
        Components.ItemsSource = _licenses.Select(license => license[..license.IndexOf('\n')]).ToList();
        Components.SelectedIndex = 0;
    }

    private void OnSelected(object sender, SelectionChangedEventArgs e)
    {
        // Ctrl+klepnutí výběr zruší.
        if (Components.SelectedIndex < 0) return;
        License.Text = _licenses[Components.SelectedIndex];
        License.ScrollToHome();
    }
}
