using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;

namespace RemoteApps.Win.Views;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        Version.Text = $"Verze {App.Version}";
        Logo.Source = LargestIcon();
    }

    internal static BitmapSource? LargestIcon()
    {
        using var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico");
        return BitmapDecoder.Create(icon!, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.MaxBy(frame => frame.PixelWidth);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape) Close();
    }

    private void OnLink(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (!Platform.Browser.Open(e.Uri)) MessageBox.Show(this, $"Stránku se nepodařilo otevřít:\n{e.Uri.AbsoluteUri}", "O aplikaci", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
