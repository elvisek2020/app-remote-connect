using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace RemoteApps.Win.Views;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var assembly = Assembly.GetExecutingAssembly();
        Version.Text = $"Verze {assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}";
        using var icon = assembly.GetManifestResourceStream("app.ico");
        Logo.Source = BitmapDecoder.Create(icon!, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.MaxBy(frame => frame.PixelWidth);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape) Close();
    }

    /// <summary>Licence musí jít s programem, který je jediný soubor. Uloží se proto vedle nastavení a otevřou jako obyčejný
    /// text, protože program pro Markdown ve Windows být nemusí.</summary>
    private void OnLicenses(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "licence.txt");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var text = Assembly.GetExecutingAssembly().GetManifestResourceStream("THIRD_PARTY_LICENSES.md")!)
            using (var file = File.Create(path))
            {
                // Bez značky UTF-8 by starší Poznámkový blok zkomolil diakritiku.
                file.Write(Encoding.UTF8.Preamble);
                text.CopyTo(file);
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            MessageBox.Show(this, $"Soubor s licencemi se nepodařilo otevřít:\n{path}", "O aplikaci", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
