using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Uložení všech připojení do souboru zašifrovaného heslem.</summary>
public partial class ExportWindow : Window
{
    private bool _isWorking;

    public ExportWindow()
    {
        InitializeComponent();
        ShowWarning();
        Loaded += (_, _) => Password.Focus();
        Closed += (_, _) => Forget();
    }

    /// <summary>Rozběhlý export soubor uloží, i kdyby okno mezitím zmizelo.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = _isWorking;
        base.OnClosing(e);
    }

    private void Forget()
    {
        Password.Clear();
        Repeated.Clear();
    }

    private static Visibility Visible(bool isVisible) => isVisible ? Visibility.Visible : Visibility.Collapsed;

    private void OnSecretsChanged(object sender, RoutedEventArgs e) => ShowWarning();

    private void ShowWarning() => Warning.Text = "Bez hesla soubor nikdo neotevře, ani ty. " + (IncludesSecrets.IsChecked == true
        ? "Kdo má soubor i heslo k němu, dostane se do tvých počítačů."
        : "Kdo má soubor i heslo k němu, uvidí adresy počítačů a jména účtů.");

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => Validate();

    /// <summary>Délku a shodu ověří až tlačítko: text hesla by při každém stisku nechal v paměti další kopii.</summary>
    private void Validate()
    {
        using var first = Password.SecurePassword;
        using var second = Repeated.SecurePassword;
        ExportButton.IsEnabled = !_isWorking && first.Length > 0 && second.Length > 0;
    }

    private void ShowProblem(string? text, PasswordBox? field = null)
    {
        Problem.Text = text ?? "";
        Problem.Visibility = Visible(text is not null);
        if (text is not null) ConnectionWindow.Announce(Problem);
        field?.Focus();
        field?.SelectAll();
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_isWorking) return;
        var password = Password.Password;
        if (!ExportFile.IsLongEnough(password))
        {
            ShowProblem($"Heslo musí mít aspoň {ExportFile.ShortestPassword} znaků.", Password);
            return;
        }
        if (password != Repeated.Password)
        {
            ShowProblem("Hesla nejsou stejná.", Repeated);
            return;
        }
        ShowProblem(null);
        var dialog = new SaveFileDialog
        {
            Title = "Uložit připojení", Filter = $"Připojení RemoteApps|*{ExportFile.Extension}", DefaultExt = ExportFile.Extension, FileName = $"RemoteApps {DateTime.Now:yyyy-MM-dd}",
        };
        if (dialog.ShowDialog(this) != true) return;

        SetWorking(true);
        string? problem = null;
        IReadOnlyList<string> missing = [];
        try
        {
            (var file, missing) = await App.Current.ExportAsync(IncludesSecrets.IsChecked == true, password);
            await Task.Run(() => AtomicFile.Write(dialog.FileName, file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecretStoreException or ExportException) { problem = error.Message; }
        finally { SetWorking(false); }
        if (problem is not null)
        {
            ShowProblem($"Soubor se nepodařilo uložit. {problem}");
            return;
        }

        Forget();
        DonePath.Text = dialog.FileName;
        Missing.Text = $"V souboru chybí:\n{string.Join('\n', missing)}";
        Missing.Visibility = Visible(missing.Count > 0);
        Form.Visibility = ExportButton.Visibility = Visibility.Collapsed;
        Done.Visibility = Visibility.Visible;
        CancelButton.Content = "Zavřít";
        CancelButton.IsDefault = true;
        CancelButton.Focus();
        ConnectionWindow.Announce(DoneTitle);
    }

    private void SetWorking(bool isWorking)
    {
        _isWorking = isWorking;
        Form.IsEnabled = CancelButton.IsEnabled = !isWorking;
        Progress.IsIndeterminate = isWorking;
        Progress.Visibility = Visible(isWorking);
        Validate();
    }
}
