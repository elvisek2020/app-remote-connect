using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using RemoteApps.Kit;
using RemoteApps.Ssh;

namespace RemoteApps.Win.Views;

/// <summary>Import soukromého SSH klíče ze souboru nebo ze schránky.</summary>
public partial class ImportKeyWindow : Window
{
    private SshKeyFile? _file;
    private bool _isWorking;

    public ImportKeyWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => FileButton.Focus();
        Closed += (_, _) => Passphrase.Clear();
    }

    /// <summary>Klíč, který se podařilo uložit.</summary>
    internal SshKeyInfo? ImportedKey { get; private set; }

    /// <summary>Rozběhlý import klíč uloží, i kdyby okno mezitím zmizelo.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = _isWorking;
        base.OnClosing(e);
    }

    private static Visibility Visible(bool isVisible) => isVisible ? Visibility.Visible : Visibility.Collapsed;

    private void ShowProblem(string? text)
    {
        Problem.Text = text ?? "";
        Problem.Visibility = Visible(text is not null);
        if (text is not null) ConnectionWindow.Announce(Problem);
    }

    // Odkud

    private void OnFile(object sender, RoutedEventArgs e)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var dialog = new OpenFileDialog { Title = "Vyber soukromý klíč", Filter = "Všechny soubory|*.*" };
        if (Directory.Exists(folder)) dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(this) == true) Load(() => SshKeyFiles.ReadFile(dialog.FileName), dialog.SafeFileName, isFromClipboard: false);
    }

    private void OnClipboard(object sender, RoutedEventArgs e)
    {
        if (App.Current.TryPaste(out var text)) Load(() => SshKeyFiles.Parse(Encoding.UTF8.GetBytes(text ?? "")), "", isFromClipboard: true);
        else ShowProblem(App.ClipboardIsBusy);
    }

    private void Load(Func<SshKeyFile> read, string name, bool isFromClipboard)
    {
        try { _file = read(); }
        catch (SshKeyImportException error)
        {
            ShowProblem(error.Message);
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowProblem($"Soubor nejde přečíst. {error.Message}");
            return;
        }
        ShowProblem(null);
        KeyName.Text = name;
        PassphraseSection.Visibility = Visible(_file.IsEncrypted);
        ClipboardWarning.Visibility = Visible(isFromClipboard);
        Source.Visibility = Visibility.Collapsed;
        Details.Visibility = Visibility.Visible;
        Validate();
        UpdateLayout();
        if (_file.IsEncrypted) Passphrase.Focus(); else KeyName.Focus();
    }

    // Klíč

    private void OnPassphraseChanged(object sender, RoutedEventArgs e) => Validate();

    private void Validate()
    {
        using var passphrase = Passphrase.SecurePassword;
        ImportButton.IsEnabled = !_isWorking && _file is not null && (!_file.IsEncrypted || passphrase.Length > 0);
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        if (_isWorking || _file is not { } file) return;
        ShowProblem(null);
        SetWorking(true);
        string? problem = null;
        try
        {
            ImportedKey = await SshKeyFiles.ImportAsync(
                App.Current.Keys, file, KeyName.Text, file.IsEncrypted ? Passphrase.Password : null, SavesPassphrase.IsChecked == true);
        }
        catch (Exception error) when (error is SshKeyImportException or SecretStoreException) { problem = error.Message; }
        finally { SetWorking(false); }
        if (problem is null)
        {
            DialogResult = true;
            return;
        }
        ShowProblem(problem);
        if (file.IsEncrypted)
        {
            // Otevření klíče trvá a uživatel mezitím mohl přejít jinam.
            if (IsActive) Passphrase.Focus();
            Passphrase.SelectAll();
        }
    }

    private void SetWorking(bool isWorking)
    {
        _isWorking = isWorking;
        Details.IsEnabled = CancelButton.IsEnabled = !isWorking;
        Progress.IsIndeterminate = isWorking;
        Progress.Visibility = Visible(isWorking);
        Validate();
    }
}
