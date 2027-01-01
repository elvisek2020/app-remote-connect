using RemoteApps.Kit;

namespace RemoteApps.Win;

/// <summary>Co ukazuje pruh v seznamu připojení.</summary>
/// <param name="Release">Novější vydání, které jde stáhnout.</param>
internal sealed record UpdateNews(string Text, Release? Release = null);

/// <summary>Zjišťuje, jestli na GitHubu není novější verze. Nic nestahuje ani neinstaluje: program není podepsaný, takže by nebylo
/// jak ověřit, že je od stejného autora.</summary>
internal sealed class Updates(App app)
{
    private bool _isBusy;
    /// <summary>Nepovedený pokus se neukládá, bez internetu se ale nemá zkoušet při každém přepnutí do aplikace.</summary>
    private DateTimeOffset? _lastAttempt;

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

    /// <summary>Otevře stránku vydání. Adresu si aplikace skládá sama, viz <see cref="Release"/>.</summary>
    public void Download()
    {
        if (News?.Release is not { } release) return;
        News = new(Platform.Browser.Open(release.Page)
            ? $"Stáhni z otevřené stránky {Release.ProgramName}. Pak zavři RemoteApps a spusť stažený soubor místo téhle verze."
            : $"Stránku se nepodařilo otevřít. Novou verzi najdeš na {release.Page.AbsoluteUri}");
    }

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
            if (release.Version.CompareTo(current) > 0) News = new($"Je nová verze {release.Version}, teď máš {current}.", release);
            else if (!isAutomatic) News = new($"Máš nejnovější verzi {current}.");
        }
        catch (UpdateException error)
        {
            if (error.IsAnswer) app.Settings = app.Settings with { LastUpdateCheck = DateTimeOffset.Now };
            if (!isAutomatic) News = new(error.Message);
        }
        finally { _isBusy = false; }
    }
}
