using System.IO;
using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;
using RemoteApps.Rdp;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Nastavení, která platí jen v tomhle počítači. Všechno platí hned, není co ukládat.</summary>
public partial class SettingsWindow : Dialog
{
    /// <summary>Výběry se právě plní, takže změna není od uživatele.</summary>
    private bool _isFilling;

    public SettingsWindow()
    {
        InitializeComponent();
        ShowOpening();
        ShowLock();
        ShowPicture();
        ShowInstallation();
        Updates.IsChecked = App.Current.Settings.ChecksForUpdates;
        ShowFiles();
        Loaded += (_, _) => Opening.Focus();
    }

    private static void ShowProblem(TextBlock problem, string? text)
    {
        problem.Text = text ?? "";
        Show(problem, text is not null);
        if (text is not null) ConnectionWindow.Announce(problem);
    }

    // Připojení

    private void ShowOpening()
    {
        _isFilling = true;
        Opening.Fill([new(false, "V záložce"), new(true, "Ve vlastním okně")], App.Current.Settings.OpensInWindow);
        _isFilling = false;
    }

    private void OnOpeningChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isFilling) App.Current.Settings = App.Current.Settings with { OpensInWindow = Opening.Chosen?.Value is true };
    }

    // Zámek

    private void ShowLock()
    {
        var options = App.Current.Lock.Options;
        _isFilling = true;
        Locks.IsChecked = options.IsOn;
        LockTimes.IsEnabled = options.IsOn;
        Leaving.Fill(LockOptions.LeavingMinutes.Select(minutes => new Choice(minutes, minutes == 0 ? "Hned" : Minutes(minutes))), (int)options.AfterLeaving.TotalMinutes);
        Idle.Fill([new(null, "Nikdy"), .. LockOptions.IdleMinutes.Select(minutes => new Choice(minutes, Minutes(minutes)))], (int?)options.WhenIdle?.TotalMinutes);
        _isFilling = false;
    }

    private static string Minutes(int count) => count switch { 1 => "1 minuta", < 5 => $"{count} minuty", _ => $"{count} minut" };

    private void OnLocks(object sender, RoutedEventArgs e) => ChangeLock();

    private void OnTimeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isFilling) ChangeLock();
    }

    private async void ChangeLock()
    {
        ShowProblem(LockProblem, null);
        // Fokus by z vypnutého prvku spadl na začátek okna.
        var focused = System.Windows.Input.Keyboard.FocusedElement;
        LockSection.IsEnabled = false;
        var result = await App.Current.ChangeLockAsync(LockOptions.Of(Locks.IsChecked == true, Leaving.Chosen?.Value as int? ?? LockOptions.StandardLeavingMinutes, Idle.Chosen?.Value as int?));
        LockSection.IsEnabled = true;
        // Bez ověření se vrátí, co platilo.
        ShowLock();
        if (IsActive) focused?.Focus();
        ShowProblem(LockProblem, result.Advice() ?? (App.Current.IsSettingsSaved ? null : "Volbu se nepodařilo uložit na disk, takže platí jen do ukončení aplikace."));
    }

    // Obraz

    private void ShowPicture()
    {
        _isFilling = true;
        Graphics.Fill([new(RdpGraphics.Classic, "Běžný"), new(RdpGraphics.Pipeline, "Plynulejší"), new(RdpGraphics.H264, "Plynulejší s H.264")], App.Current.Settings.DesktopPicture);
        _isFilling = false;
        Measurement.IsChecked = App.Current.Settings.ShowsMeasurement;
        CheckH264();
    }

    private void OnGraphicsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isFilling) return;
        App.Current.Settings = App.Current.Settings with { DesktopPicture = Graphics.Chosen?.Value as RdpGraphics? ?? RdpGraphics.Classic };
        CheckH264();
    }

    private async void CheckH264()
    {
        Show(GraphicsNote, false);
        if (!UsesH264() || await RdpConnector.IsH264AvailableAsync() || !UsesH264()) return;
        Show(GraphicsNote, true);
        ConnectionWindow.Announce(GraphicsNote);

        static bool UsesH264() => App.Current.Settings.DesktopPicture == RdpGraphics.H264;
    }

    private void OnMeasurement(object sender, RoutedEventArgs e) => App.Current.Settings = App.Current.Settings with { ShowsMeasurement = Measurement.IsChecked == true };

    // Instalace

    private void ShowInstallation()
    {
        // Kopie z vývoje se neinstaluje.
        Show(InstallSection, Installation.IsInstalled || ReleaseVersion.Parse(App.Version) is not null);
        (InstallExplanation.Text, InstallButton.Content) = Installation.IsInstalled
            ? ("RemoteApps je nainstalovaná ve tvém účtu. Při odinstalaci si vybereš, jestli mají připojení a hesla v počítači zůstat.", "Od_instalovat…")
            : ("Tahle kopie běží bez instalace. Nainstalovaná bude v nabídce Start a připojení i nastavení jí zůstanou.", "Na_instalovat…");
    }

    /// <summary>Okno je v dalším procesu a samo požádá o zavření aplikace.</summary>
    private void OnInstall(object sender, RoutedEventArgs e)
    {
        ShowProblem(InstallProblem, null);
        try { Installation.Start(Installation.Own, new LaunchArguments(Installation.IsInstalled ? LaunchKind.Uninstall : LaunchKind.Install).ToArguments()); }
        catch (UpdateException error) { ShowProblem(InstallProblem, error.Message); }
    }

    // Aktualizace

    private void OnUpdates(object sender, RoutedEventArgs e) => App.Current.Settings = App.Current.Settings with { ChecksForUpdates = Updates.IsChecked == true };

    // Soubory

    private void ShowFiles()
    {
        var state = FileAssociation.State.Off;
        string? problem = null;
        try { state = FileAssociation.Of(Installation.Own); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { problem = error.Message; }
        FilesExplanation.Text = state switch
        {
            FileAssociation.State.On => "Soubor s připojeními otevřeš dvojklikem. Heslo a souhrn uvidíš před importem jako vždycky.",
            FileAssociation.State.OtherCopy => "Soubory teď otevírá jiná kopie programu, nejspíš starší verze. Tlačítkem je převezme tahle.",
            _ => "Soubor s připojeními půjde otevřít dvojklikem v Průzkumníku. Zapíše se to jen do tvého účtu ve Windows a jde to zase zrušit.",
        };
        Show(RegisterButton, state != FileAssociation.State.On);
        Show(RemoveButton, state != FileAssociation.State.Off);
        ShowProblem(FilesProblem, problem);
    }

    private void OnRegister(object sender, RoutedEventArgs e) => ChangeFiles(() => FileAssociation.Register(Installation.Own), RemoveButton);
    private void OnRemove(object sender, RoutedEventArgs e) => ChangeFiles(FileAssociation.Remove, RegisterButton);

    private void ChangeFiles(Action change, Button next)
    {
        string? problem = null;
        try { change(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { problem = $"Windows změnu nedovolily. {error.Message}"; }
        ShowFiles();
        if (problem is not null) ShowProblem(FilesProblem, problem);
        // Stisknuté tlačítko zmizelo.
        else if (next.IsVisible) next.Focus();
    }
}
