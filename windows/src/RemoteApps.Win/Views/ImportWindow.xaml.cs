using System.Windows;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Import připojení: heslo, souhrn s volbou a výsledek. Do potvrzení souhrnu se nic neuloží.</summary>
public partial class ImportWindow : Window
{
    private readonly ExportFile _file;
    private readonly CancellationTokenSource _closed = new();
    private bool _isWorking;
    private ImportPlan? _plan;

    /// <param name="file">Soubor, u kterého už prošlo všechno, co jde ověřit bez hesla.</param>
    public ImportWindow(ExportFile file, string name)
    {
        _file = file;
        InitializeComponent();
        FileName.Text = name;
        Loaded += (_, _) => Password.Focus();
        Closed += (_, _) =>
        {
            Password.Clear();
            _closed.Cancel();
        };
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Placement.KeepOnMonitor(this, sizeInfo);
    }

    private static Visibility Visible(bool isVisible) => isVisible ? Visibility.Visible : Visibility.Collapsed;

    private void ShowProblem(string? text)
    {
        Problem.Text = text ?? "";
        Problem.Visibility = Visible(text is not null);
        if (text is not null) ConnectionWindow.Announce(Problem);
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_isWorking) return;
        if (_plan is { } plan) Save(plan); else Open();
    }

    // Heslo

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => ValidatePassword();

    private void ValidatePassword()
    {
        using var password = Password.SecurePassword;
        NextButton.IsEnabled = !_isWorking && password.Length > 0;
    }

    private async void Open()
    {
        ShowProblem(null);
        SetWorking(true);
        string? problem = null;
        try { _plan = await App.Current.OpenImportAsync(_file, Password.Password, _closed.Token); }
        catch (ExportException error) { problem = error.Message; }
        catch (OperationCanceledException) { return; }
        // Otevření trvá a okno mezitím mohl uživatel zavřít.
        if (_closed.IsCancellationRequested) return;
        SetWorking(false);
        if (_plan is null)
        {
            ShowProblem(problem);
            if (IsActive) Password.Focus();
            Password.SelectAll();
            return;
        }
        Password.Clear();
        PasswordForm.Visibility = Visibility.Collapsed;
        Preview.Visibility = Visibility.Visible;
        ExistingChoice.Visibility = Visible(_plan.Existing.Count > 0);
        NextButton.Content = "Importovat";
        ShowPreview();
        ConnectionWindow.Announce(Counts);
        UpdateLayout();
        if (NextButton.IsEnabled) NextButton.Focus(); else CancelButton.Focus();
    }

    private void SetWorking(bool isWorking)
    {
        _isWorking = isWorking;
        PasswordForm.IsEnabled = !isWorking;
        Progress.IsIndeterminate = isWorking;
        Progress.Visibility = Visible(isWorking);
        ValidatePassword();
    }

    // Souhrn

    private void OnChoiceChanged(object sender, RoutedEventArgs e)
    {
        if (_plan is not null) ShowPreview();
    }

    private void ShowPreview()
    {
        var plan = _plan!;
        ImportPreview? preview = null;
        if (!App.Attempt(this, () => preview = plan.Preview(Overwrites.IsChecked == true)))
        {
            NextButton.IsEnabled = false;
            return;
        }
        var saved = plan.New.Count + (Overwrites.IsChecked == true ? plan.Existing.Count : 0);
        Counts.Text = Lines(
            $"Nová připojení: {plan.New.Count}",
            plan.Existing.Count == 0 ? null : $"Už tu jsou: {plan.Existing.Count}",
            Contents(preview!.Folders, preview.Logins, preview.Tunnels, preview.Passwords, preview.Keys),
            WithoutKey(preview.WithoutKey), WithoutLogin(preview.WithoutLogin), Checked(preview.Checked), WithoutTunnel(preview.WithoutTunnel));
        ShowSkipped("Neuloží se", preview.Skipped.OrderBy(skip => skip.Key).Select(skip => skip.Key.Text(skip.Value)));
        NextButton.IsEnabled = saved + preview.Folders + preview.Logins + preview.Tunnels + preview.Keys > 0;
    }

    private static string Contents(int folders, int logins, int tunnels, int passwords, int keys) => Lines(
        $"Složky: {folders}, hesla: {passwords}, SSH klíče: {keys}",
        logins + tunnels == 0 ? null : $"Přístupové údaje: {logins}, SSH tunely: {tunnels}");

    /// <summary>Cizí soubor se nesmí dostat k heslu, které tu už je, takže se od údajů odpojí.</summary>
    private static string? WithoutLogin(int count) => count == 0 ? null : $"Odpojené od přístupových údajů, zůstane jim jen jméno účtu: {count}";
    /// <summary>„Neověřovat server“ soubor zapnout nesmí.</summary>
    private static string? Checked(int count) => count == 0 ? null : $"Server se u nich bude ověřovat, volba Neověřovat server se neimportuje: {count}";
    private static string? WithoutKey(int count) => count == 0 ? null : $"Bez svého SSH klíče, přihlásí se heslem: {count}";
    /// <summary>Tunel, který si uživatel smazal, cizí soubor jeho připojením vrátit nesmí. O tom, že v nich chybí dál, se ale dozvědět musí.</summary>
    private static string? WithoutTunnel(IReadOnlyList<string> names) => names.Count == 0 ? null
        : $"Dál jim chybí tunel: {string.Join(", ", names.Take(5))}{(names.Count > 5 ? $" a další ({names.Count - 5})" : "")}. Ten ze souboru se ukládá jako nový. Pokud souboru věříš, vyber ho v nich v aplikaci pro Apple.";
    private static string Lines(params string?[] lines) => string.Join('\n', lines.OfType<string>());

    private void ShowSkipped(string title, IEnumerable<string> lines)
    {
        SkippedTitle.Text = title;
        Skipped.Text = string.Join('\n', lines);
        SkippedSection.Visibility = Visible(Skipped.Text.Length > 0);
    }

    // Výsledek

    private void Save(ImportPlan plan)
    {
        ImportResult? result = null;
        if (!App.Attempt(this, () => result = plan.Apply(Overwrites.IsChecked == true)) || result is null) return;
        Preview.Visibility = NextButton.Visibility = Visibility.Collapsed;
        Result.Visibility = Visibility.Visible;
        ResultTitle.Text = result.Failures.Count == 0 ? "Import je hotový" : "Něco se nepodařilo uložit";
        ResultCounts.Text = Lines(
            $"Přidaná připojení: {result.Added}",
            result.Overwritten == 0 ? null : $"Přepsaná: {result.Overwritten}",
            result.Kept == 0 ? null : $"Beze změny: {result.Kept}",
            Contents(result.Folders, result.Logins, result.Tunnels, result.Passwords, result.Keys),
            WithoutKey(result.WithoutKey), WithoutLogin(result.WithoutLogin), Checked(result.Checked), WithoutTunnel(result.WithoutTunnel));
        ShowSkipped("Nepodařilo se uložit", result.Failures);
        CancelButton.Content = "Zavřít";
        CancelButton.IsDefault = true;
        CancelButton.Focus();
        ConnectionWindow.Announce(ResultTitle);
    }
}
