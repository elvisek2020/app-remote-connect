using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Nabídka instalace před startem aplikace. Nic z dat v ní být nesmí, zámek aplikace v tu chvíli ještě neplatí.</summary>
public partial class InstallWindow : Dialog
{
    private readonly string? _file;
    private readonly bool _isRequested;
    private InstallOffer _offer;
    /// <summary>Instalace běží, nebo čeká na zavření aplikace.</summary>
    private CancellationTokenSource? _work;

    /// <param name="file">Soubor s připojeními, který se má otevřít.</param>
    /// <param name="isRequested">Okno si uživatel otevřel v Nastavení a tam běží i aplikace, takže ji nemá smysl pouštět podruhé.</param>
    internal InstallWindow(string? file, bool isRequested)
    {
        (_file, _isRequested) = (file, isRequested);
        InitializeComponent();
        Logo.Source = AboutWindow.LargestIcon();
        VersionText.Text = $"Verze {App.Version}";
        Show(DataNote, Installation.HasData);
        Show(ElevatedNote, Installation.IsElevated);
        try { OpensFiles.IsChecked = FileAssociation.Of(Installation.Own) != FileAssociation.State.Off; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        ShowOffer();
        Loaded += (_, _) => MainButton.Focus();
    }

    /// <summary>Uživatel chce tuhle kopii pustit bez instalace.</summary>
    internal bool IsPortable { get; private set; }
    /// <summary>Platí to i příště.</summary>
    internal bool IsPortableForGood => IsPortable && _offer == InstallOffer.Install;

    private Button MainButton => OpenButton.Visibility == Visibility.Visible ? OpenButton : InstallButton;

    private void ShowOffer()
    {
        _offer = Installation.Offer(isDeclined: false, isRequested: true);
        var installed = Installation.InstalledVersion;
        (Heading.Text, Message.Text, InstallButton.Content) = _offer switch
        {
            InstallOffer.Update => ("Aktualizovat RemoteApps?", $"Nainstalovaná je verze {installed}, tenhle soubor má novější.", "Aktualizovat"),
            InstallOffer.Same => ("RemoteApps už je nainstalovaná", "Nainstalovaná je stejná verze, jako má tenhle soubor. Soubor můžeš smazat.", "O_pravit instalaci"),
            InstallOffer.Newer => ("RemoteApps už je nainstalovaná", $"Nainstalovaná je novější verze {installed}. Tenhle starší soubor můžeš smazat.", ""),
            _ => ("Nainstalovat RemoteApps?", "Nainstaluje se jen do tvého účtu a práva správce nepotřebuje. Najdeš ji v nabídce Start a soubor, který teď běží, pak můžeš smazat.", "Nainstalovat"),
        };
        var isOpening = _offer is InstallOffer.Same or InstallOffer.Newer;
        Show(OpenButton, isOpening);
        Show(InstallButton, _offer != InstallOffer.Newer);
        Show(PortableButton, !isOpening && !_isRequested);
        Show(Wishes, _offer == InstallOffer.Install);
        Show(OldFileNote, _offer == InstallOffer.Install && Installation.HasData);
        OpenButton.IsDefault = isOpening;
        InstallButton.IsDefault = !isOpening;
        if (isOpening) InstallButton.ClearValue(StyleProperty);
        else InstallButton.SetResourceReference(StyleProperty, "AccentButtonStyle");
    }

    private async void OnPortable(object sender, RoutedEventArgs e)
    {
        using var work = new CancellationTokenSource();
        _work = work;
        ShowWork(true);
        try
        {
            // Dokud běží jiná kopie, tahle by jen ukázala její okno a skončila.
            (await SingleInstance.HoldAsync(() => ShowStatus("RemoteApps ještě běží. Zavři ji a tahle verze se spustí."), work.Token)).Dispose();
            IsPortable = true;
        }
        catch (OperationCanceledException) { }
        finally
        {
            _work = null;
            ShowWork(false);
        }
        if (IsPortable) Close(); else PortableButton.Focus();
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Installation.IsElevated) throw new UpdateException("Odsud by se otevřela jako správce. Otevři ji z nabídky Start.");
            Installation.Start(Installation.Program, _file is null ? [] : [_file]);
            Close();
        }
        catch (UpdateException error) { ShowProblem(error.Message); }
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        using var only = SingleInstance.TryHoldInstallation();
        if (only is null)
        {
            ShowProblem("Instalace nebo odinstalace už běží v jiném okně.");
            return;
        }
        if (Installation.Offer(isDeclined: false, isRequested: true) != _offer)
        {
            // Mezitím ji nainstaloval někdo jiný, třeba druhé okno. Ať uživatel vidí, co teď tlačítko udělá.
            ShowOffer();
            MainButton.Focus();
            return;
        }
        using var work = new CancellationTokenSource();
        _work = work;
        ShowWork(true);
        string? problem = null;
        try
        {
            var missing = await Installation.InstallAsync(OnDesktop.IsChecked == true && _offer == InstallOffer.Install, OpensFiles.IsChecked == true && _offer == InstallOffer.Install,
                _file, () => ClosedAsync(work.Token), work.Token);
            if (missing is not null || Installation.IsElevated)
                MessageBox.Show(this, $"RemoteApps je nainstalovaná{(Installation.IsElevated ? ". Otevři ji z nabídky Start." : " a běží.")}\n\n{missing}".TrimEnd(), "Instalace RemoteApps",
                    MessageBoxButton.OK, missing is null ? MessageBoxImage.Information : MessageBoxImage.Warning);
            _work = null;
            Close();
            return;
        }
        catch (OperationCanceledException) { }
        catch (UpdateException error) { problem = error.Message; }
        finally
        {
            _work = null;
            ShowWork(false);
        }
        // Nainstalovaná verze se mezitím mohla změnit.
        ShowOffer();
        ShowProblem(problem);
        MainButton.Focus();
    }

    private async Task<SingleInstance> ClosedAsync(CancellationToken cancellation)
    {
        var hold = await SingleInstance.HoldAsync(() => ShowStatus("RemoteApps ještě běží. Zavři ji a instalace bude sama pokračovat."), cancellation);
        ShowStatus("Instaluji…");
        return hold;
    }

    private void ShowStatus(string text)
    {
        if (Status.Text == text) return;
        Status.Text = text;
        ConnectionWindow.Announce(Status);
    }

    private void ShowWork(bool isWorking)
    {
        ShowProblem(null);
        Status.Text = "";
        Show(Work, isWorking);
        Wishes.IsEnabled = OpenButton.IsEnabled = InstallButton.IsEnabled = PortableButton.IsEnabled = !isWorking;
        if (isWorking) CancelButton.Focus();
    }

    private void ShowProblem(string? text)
    {
        Problem.Text = text ?? "";
        Show(Problem, text is not null);
        if (text is not null) ConnectionWindow.Announce(Problem);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    /// <summary>Rozdělaná instalace se jen přeruší a okno zůstane. Samotnou výměnu souborů už přerušit nejde, trvá chvilku.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_work is not { } work || App.Current.IsEnding) return;
        e.Cancel = true;
        work.Cancel();
    }
}
