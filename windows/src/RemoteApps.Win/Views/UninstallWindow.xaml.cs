using System.ComponentModel;
using System.Windows;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Odinstalace, kterou spouští Nastavení Windows nebo Nastavení aplikace.</summary>
public partial class UninstallWindow : Dialog
{
    /// <summary>Odinstalace běží, nebo čeká na zavření aplikace.</summary>
    private CancellationTokenSource? _work;
    /// <summary>Co na konci říct o datech. I když se jejich mazání nebo odinstalace po něm nepovede napoprvé, musí to být pravda.</summary>
    private string _dataEnd = "Připojení, hesla a nastavení v počítači zůstaly.";

    public UninstallWindow()
    {
        InitializeComponent();
        Logo.Source = AboutWindow.LargestIcon();
        if (!Installation.IsPresent) ShowEnd("RemoteApps tu nainstalovaná není", "Není co odebrat.");
        Loaded += (_, _) => CancelButton.Focus();
    }

    /// <summary>Program, který se má smazat po konci tohohle procesu, viz <see cref="Installation.FinishRemoval"/>.</summary>
    internal string? Aside { get; private set; }

    private void OnData(object sender, RoutedEventArgs e)
    {
        Show(DataWarning, RemovesData.IsChecked == true);
        Show(Message, RemovesData.IsChecked != true);
        if (RemovesData.IsChecked == true) ConnectionWindow.Announce(DataWarning);
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        using var only = SingleInstance.TryHoldInstallation();
        if (only is null)
        {
            ShowProblem("Instalace nebo odinstalace už běží v jiném okně.");
            return;
        }
        using var work = new CancellationTokenSource();
        _work = work;
        ShowWork(true);
        var removesData = RemovesData.IsChecked == true;
        string? problem = null;
        try
        {
            using var hold = await ClosedAsync(work.Token);
            problem = removesData ? await CheckOwnerAsync() : null;
            if (problem is null)
            {
                if (removesData) await RemoveDataAsync();
                Aside = await Installation.RemoveAsync();
            }
        }
        catch (OperationCanceledException) { problem = ""; }
        catch (UpdateException error) { problem = error.Message; }
        finally
        {
            _work = null;
            ShowWork(false);
        }
        if (problem is null)
            ShowEnd("RemoteApps je odinstalovaná", _dataEnd);
        else if (problem.Length > 0) ShowProblem(problem);
        CancelButton.Focus();
    }

    private async Task RemoveDataAsync()
    {
        (_dataEnd, Message.Text) = ("Část připojení, hesel a SSH klíčů je smazaná, zbytek v počítači zůstal.", "Část připojení, hesel a SSH klíčů už je smazaná, zbytek v počítači zůstane.");
        await Installation.RemoveDataAsync();
        (_dataEnd, Message.Text) = ("Smazaná jsou i připojení, hesla, SSH klíče a nastavení.", "Připojení, hesla, SSH klíče a nastavení už jsou smazané. Zbývá odebrat program.");
        RemovesData.IsChecked = false;
        Show(Wishes, false);
        Show(DataWarning, false);
        Show(Message, true);
    }

    /// <summary>Zámek nesmí jít obejít tím, že někdo odinstaluje aplikaci i s daty. Nastavení se čte až po zavření aplikace, zámek v ní
    /// mohl uživatel zrovna zapnout.</summary>
    /// <returns>Null, když se smí mazat. Jinak co napsat uživateli.</returns>
    private static async Task<string?> CheckOwnerAsync()
    {
        // Z nečitelného souboru se nepozná, jestli zámek platí.
        var isLocked = Settings.Peek().LocksApplication;
        if (!isLocked && Settings.Problem == SettingsProblem.None) return null;
        var result = await new WindowsHello().VerifyAsync("Smazat připojení, hesla a SSH klíče");
        var reason = isLocked ? "Aplikace má zapnutý zámek" : "Nastavení nejde přečíst a aplikace může mít zapnutý zámek";
        return result == OwnerCheck.Verified ? null : $"{result.Advice()} {reason}, takže bez ověření se data nesmažou. Nic se neodebralo, odinstalovat ji jde i bez mazání dat.".TrimStart();
    }

    private async Task<SingleInstance> ClosedAsync(CancellationToken cancellation)
    {
        var hold = await SingleInstance.HoldAsync(() => ShowStatus("RemoteApps ještě běží. Zavři ji a odinstalace bude sama pokračovat."), cancellation);
        ShowStatus("Odinstaluji…");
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
        Wishes.IsEnabled = RemoveButton.IsEnabled = !isWorking;
        if (isWorking) CancelButton.Focus();
    }

    private void ShowProblem(string? text)
    {
        Problem.Text = text ?? "";
        Show(Problem, text is not null);
        if (text is not null) ConnectionWindow.Announce(Problem);
    }

    private void ShowEnd(string heading, string message)
    {
        (Heading.Text, Message.Text, CancelButton.Content) = (heading, message, "Zavřít");
        Show(Message, true);
        Show(Wishes, false);
        Show(RemoveButton, false);
        ConnectionWindow.Announce(Message);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    /// <summary>Rozdělané mazání se nepřerušuje, čekání na zavření aplikace ano. Okno v obou případech zůstane.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_work is not { } work || App.Current.IsEnding) return;
        e.Cancel = true;
        work.Cancel();
    }
}
