using System.Diagnostics;
using System.IO;
using System.Security;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;
using RemoteApps.Win.Views;

namespace RemoteApps.Win;

/// <summary>Co jde v pruhu udělat.</summary>
internal enum UpdateStep
{
    /// <summary>Nic, je to jen sdělení.</summary>
    Message,
    /// <summary>Otevřít stránku vydání, do složky programu aplikace zapisovat nesmí.</summary>
    Browser,
    /// <summary>Stáhnout novou verzi.</summary>
    Offer,
    /// <summary>Stahuje se, jde to zrušit.</summary>
    Downloading,
    /// <summary>Stažená a ověřená čeká na restart.</summary>
    Ready,
    /// <summary>Vyměňuje se program, teď už jen počkat.</summary>
    Replacing,
}

/// <summary>Co ukazuje pruh v seznamu připojení.</summary>
/// <param name="Percent">Kolik je staženo.</param>
internal sealed record UpdateNews(string Text, UpdateStep Step = UpdateStep.Message, int Percent = 0);

/// <summary>Hledá na GitHubu novější verzi, a když uživatel chce, stáhne ji, ověří podpis autora a vymění za ni tuhle. Bez kliknutí
/// nic nestahuje ani neinstaluje.</summary>
internal sealed class Updates(App app)
{
    /// <summary>Jak dlouho má nová verze na to, aby naběhla. Antivirus si ji napřed celou přečte.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private static NamedWaitHandleOptions OnlyThisUser => new() { CurrentUserOnly = true, CurrentSessionOnly = true };

    private readonly ProgramSwap _swap = new(Installation.Own);
    /// <summary>Běží kontrola, stahování nebo výměna.</summary>
    private bool _isBusy;
    /// <summary>Nepovedený pokus se neukládá, bez internetu se ale nemá zkoušet při každém přepnutí do aplikace.</summary>
    private DateTimeOffset? _lastAttempt;
    /// <summary>Novější vydání, které pruh nabízí.</summary>
    private Release? _release;
    private CancellationTokenSource? _cancel;
    /// <summary>Stahování <see cref="_release"/>. Hotové čeká na restart, i když uživatel pruh zavřel.</summary>
    private Task<PreparedProgram>? _download;
    /// <summary>Kdy stahování skončilo. Tlačítko pro restart se objeví tam, kde bylo Zrušit, a pozdní kliknutí mu nepatří.</summary>
    private long _downloadedAt;
    private Task? _replacement;
    /// <summary>Po dobu výměny se nesmí instalovat ani odinstalovat. Pustí to až konec procesu.</summary>
    private IDisposable? _installation;

    /// <summary>Null, když není co říct.</summary>
    public UpdateNews? News
    {
        get;
        private set
        {
            field = value;
            Changed?.Invoke();
        }
    }

    public event Action? Changed;

    public void Dismiss() => News = null;

    // Hledání

    /// <summary>Nejvýš jednou denně, bez hlášek o chybě.</summary>
    public async void CheckAutomatically()
    {
        if (!IsDue) return;
        // Ne hned při spuštění, kdy má uživatel jinou práci.
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (IsDue) await CheckAsync(isAutomatic: true);
    }

    private bool IsDue => app.Settings.ChecksForUpdates && !_isBusy && !app.Lock.IsLocked && ReleaseVersion.Parse(App.Version) is not null
        && Release.IsCheckDue(app.Settings.LastUpdateCheck, DateTimeOffset.Now)
        && (_lastAttempt is not { } attempt || (DateTimeOffset.Now - attempt).Duration() > TimeSpan.FromHours(1));

    public async Task CheckAsync(bool isAutomatic)
    {
        if (_isBusy) return;
        if (ReleaseVersion.Parse(App.Version) is not { } current)
        {
            News = new("Tahle kopie je z vývoje, nová verze se pro ni nehledá.");
            return;
        }
        _isBusy = true;
        _lastAttempt = DateTimeOffset.Now;
        if (!isAutomatic) News = new("Zjišťuji, jestli je nová verze…");
        try
        {
            var release = await Release.FetchLatestAsync(current);
            app.Settings = app.Settings with { LastUpdateCheck = DateTimeOffset.Now };
            // Stažená verze, kterou autor mezitím nahradil nebo stáhl, už se nainstalovat nesmí.
            if (release.Tag != _release?.Tag || release.Version.CompareTo(_release.Version) != 0) Discard();
            if (release.Version.CompareTo(current) > 0)
            {
                _release = release;
                News = _download is null ? await OfferAsync(release, current) : Ready;
            }
            else if (!isAutomatic) News = new($"Máš nejnovější verzi {current}.");
        }
        catch (UpdateException error)
        {
            if (error.IsAnswer) app.Settings = app.Settings with { LastUpdateCheck = DateTimeOffset.Now };
            if (!isAutomatic) News = new(error.Message);
        }
        finally { _isBusy = false; }
    }

    private static UpdateNews Offer(Release release, ReleaseVersion current) => new($"Je nová verze {release.Version}, teď máš {current}.", UpdateStep.Offer);

    private async Task<UpdateNews> OfferAsync(Release release, ReleaseVersion current)
    {
        // Autor podepisuje každé vydání. Kdyby aplikace tohle nabídla aspoň ke stažení, stačilo by podpis vynechat a nic by se neověřilo.
        if (!release.IsSigned) return new($"Na GitHubu je verze {release.Version}, ale chybí u ní podpis autora. Nestahuj ji, nemusí být od něj.");
        var offer = Offer(release, current);
        // Složka může být na síti, která zrovna neodpovídá.
        return await Task.Run(_swap.CanWrite) ? offer
            : new($"{offer.Text} Do složky, kde je program, nejde zapisovat, takže si ji stáhni v prohlížeči.", UpdateStep.Browser);
    }

    /// <summary>Otevře stránku vydání, když je podepsané. Adresu si aplikace skládá sama, viz <see cref="Release"/>.</summary>
    public async void OpenPage()
    {
        if (_isBusy || app.Lock.IsLocked || _release is not { } release || ReleaseVersion.Parse(App.Version) is not { } current) return;
        _isBusy = true;
        News = new("Ověřuji podpis nové verze…");
        try
        {
            await new UpdateDownload(release, current, _swap).CheckSignatureAsync();
            News = new(Browser.Open(release.Page)
                ? $"Stáhni z otevřené stránky {Release.ProgramName}. Pak zavři RemoteApps a spusť stažený soubor místo téhle verze."
                : $"Stránku se nepodařilo otevřít. Novou verzi najdeš na {release.Page.AbsoluteUri}");
        }
        catch (UpdateException error) { News = new(error.Message, UpdateStep.Browser); }
        finally { _isBusy = false; }
    }

    // Stažení

    private static UpdateNews Ready => new("Nová verze je stažená. RemoteApps se zavře a znovu otevře.", UpdateStep.Ready);

    public async void Download()
    {
        if (_isBusy || app.Lock.IsLocked || _release is not { } release || ReleaseVersion.Parse(App.Version) is not { } current) return;
        _isBusy = true;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        News = new($"Stahuji verzi {release.Version}…", UpdateStep.Downloading);
        var progress = new Progress<int>(percent => { if (News is { Step: UpdateStep.Downloading } news) News = news with { Percent = percent }; });
        try
        {
            _download = Task.Run(() => new UpdateDownload(release, current, _swap).RunAsync(progress, cancel.Token));
            await _download;
            _downloadedAt = Environment.TickCount64;
            News = Ready;
        }
        catch (Exception error) when (error is OperationCanceledException or UpdateException)
        {
            _download = null;
            News = error is UpdateException ? new(error.Message, UpdateStep.Offer) : Offer(release, current);
        }
        finally
        {
            _cancel = null;
            _isBusy = false;
        }
    }

    public void CancelDownload() => _cancel?.Cancel();

    /// <summary>Smaže staženou verzi, která se nepoužila.</summary>
    private void Discard()
    {
        if (_download is { IsCompletedSuccessfully: true } done) done.Result.Discard();
        _download = null;
    }

    /// <summary>Konec aplikace.</summary>
    public void End()
    {
        // Uprostřed výměny by ve složce nezbyl žádný program. Když se povede, příště se spustí už nová verze.
        if (_replacement is { } replacement) Task.WaitAny([replacement], TimeSpan.FromSeconds(15));
        CancelDownload();
        // Nedokončený soubor po sobě smaže samo stahování, jen to musí stihnout.
        if (_download is { } download) Task.WaitAny([download], TimeSpan.FromSeconds(2));
        Discard();
    }

    // Výměna

    /// <summary>Vymění program za staženou verzi a aplikaci předá jí.</summary>
    public async void Restart(Window owner)
    {
        if (_isBusy || app.Lock.IsLocked || Environment.TickCount64 - _downloadedAt < 1000 || _download is not { IsCompletedSuccessfully: true, Result: var fresh }) return;
        _isBusy = true;
        try
        {
            if (!app.ConfirmsRestart(owner)) return;
            _installation = SingleInstance.TryHoldInstallation();
            if (_installation is null)
            {
                News = Ready with { Text = "V jiném okně běží instalace nebo odinstalace RemoteApps. Dokonči ji a zkus to znovu." };
                return;
            }
            News = new("Připravuji novou verzi…", UpdateStep.Replacing);
            try
            {
                _replacement = Task.Run(async () =>
                {
                    Installation.LoadWholeProgram();
                    await _swap.ReplaceAsync(fresh);
                });
                await _replacement;
            }
            catch (UpdateException error)
            {
                _installation.Dispose();
                // Poškozený soubor už je smazaný a musí se stáhnout znovu.
                if (!File.Exists(fresh.Path)) _download = null;
                News = new(error.Message, _download is null ? UpdateStep.Offer : UpdateStep.Ready);
                return;
            }
            _download = null;
            await HandOverAsync();
        }
        finally { _isBusy = false; }
    }

    /// <summary>Zavře aplikaci a spustí novou verzi. Když nenaběhne, vrátí a spustí původní. Tenhle proces pak v každém případě skončí.</summary>
    private async Task HandOverAsync()
    {
        try
        {
            new RestartWindow().Show();
            app.MakeWay();
            // Ať je okno vykreslené, než antivirus začne číst nový program.
            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            var isUp = false;
            try { isUp = await StartsAsync(); }
            // Ať se stalo cokoli, uživatel nesmí zůstat bez aplikace.
            catch (Exception error) { ErrorLog.Write(error); }
            if (isUp) return;
            await Task.Run(_swap.RollBackAsync);
            Installation.Start(Installation.Own, new LaunchArguments(LaunchKind.UpdateFailed).ToArguments());
        }
        catch (UpdateException error)
        {
            MessageBox.Show($"Nová verze se nespustila. {error.Message}\n\nRemoteApps se teď zavře. Zkus ji pak spustit znovu.", "Aktualizace RemoteApps", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { app.Shutdown(); }
    }

    /// <summary>Spustí nový program a počká, až ohlásí, že naběhl (<see cref="TellUp"/>).</summary>
    /// <returns>False, když skončil nebo se neozval.</returns>
    /// <exception cref="UpdateException">Windows ho nespustily.</exception>
    private static async Task<bool> StartsAsync()
    {
        var name = LaunchArguments.NewSignal();
        using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, name, OnlyThisUser);
        // Stranou, antivirus může spuštění několik vteřin držet a okno by zamrzlo.
        using var process = await Task.Run(() => Installation.Launch(Installation.Own, new LaunchArguments(LaunchKind.AfterUpdate, Environment.ProcessId, name).ToArguments()));
        // Nové okno se má ukázat v popředí, a to smí povolit jen program, který v něm je teď.
        Native.AllowSetForegroundWindow((uint)process.Id);
        var isUp = await Task.Run(() =>
        {
            for (var waiting = Stopwatch.StartNew(); waiting.Elapsed < Patience;)
            {
                if (signal.WaitOne(200)) return true;
                if (process.HasExited) return signal.WaitOne(0);
            }
            return false;
        });
        if (isUp || process.HasExited) return isUp;
        // Zaseknutá nová verze by držela místo té původní. Uživatel v ní ještě nic mít nemůže, neukázala ani okno.
        process.Kill();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(limit.Token);
        return false;
    }

    // Po restartu

    /// <summary>Ohlásí staré verzi, která čeká s výměnou zpátky, že tahle běží.</summary>
    public static void TellUp(string signal)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(signal, OnlyThisUser, out var waiting)) return;
            using (waiting) waiting.Set();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Stará verze pak vrátí původní program. */ }
    }

    /// <summary>Po spuštění řekne, jak dopadla aktualizace, a uklidí po ní.</summary>
    public async void Start()
    {
        // Číslo verze v seznamu aplikací Windows. Při každém spuštění, protože po výměně se aplikace nemusela stihnout restartovat.
        try { if (Installation.IsInstalled) Installation.WriteEntry(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { /* Aplikace na něm nezávisí. */ }
        if (app.Launch.Kind == LaunchKind.UpdateFailed)
            News = new($"Aktualizace se nepovedla, nová verze se nespustila. Dál máš původní verzi {App.Version}. Možná ji zablokoval antivirus. Zkus to později znovu v ⋯ › Zkontrolovat aktualizace.");
        if (app.Launch is { Kind: LaunchKind.AfterUpdate, OldProcess: { } old })
        {
            News = new($"Aktualizováno na verzi {App.Version}.");
            await ExitAsync(old);
        }
        // Instalace v jiném procesu si odkládá soubory vedle stejného programu, a co se právě stahuje, se smazat také nesmí.
        if (_isBusy || _download is not null || SingleInstance.TryHoldInstallation() is not { } only) return;
        using (only)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await Task.Run(() => _swap.CleanUpAsync(limit.Token)); }
            catch (OperationCanceledException) { /* Dokončí se při příštím spuštění. */ }
        }
    }

    /// <summary>Počká na konec staré verze, do té doby její soubor smazat nejde.</summary>
    private static async Task ExitAsync(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            using var limit = new CancellationTokenSource(Patience);
            await process.WaitForExitAsync(limit.Token);
        }
        // Už skončila, nebo se jí nejde zeptat.
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
    }
}
