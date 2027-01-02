namespace RemoteApps.Kit;

/// <summary>Co program po spuštění nabídne místo toho, aby rovnou běžel.</summary>
public enum InstallOffer
{
    /// <summary>Nic, program má prostě běžet.</summary>
    None,
    Install,
    /// <summary>Nainstalovaná je starší verze.</summary>
    Update,
    /// <summary>Stejná verze už nainstalovaná je: otevřít ji, nebo opravit.</summary>
    Same,
    /// <summary>Nainstalovaná je novější verze. Starší ji nahradit nesmí, mohla by nerozumět jejím datům.</summary>
    Newer,
}

public static class InstallChoice
{
    /// <param name="running">Verze běžícího programu. Null je kopie z vývoje a ta se neinstaluje.</param>
    /// <param name="isInstalled">Běží přímo nainstalovaný program.</param>
    /// <param name="installed">Verze nainstalovaného programu. Null, když žádný není nebo je poškozený.</param>
    /// <param name="isDeclined">Uživatel dřív vybral Spustit bez instalace. Platí, jen dokud nic nainstalované není: jinak by se
    /// stažená nová verze tiše pustila vedle té staré.</param>
    /// <param name="isRequested">O instalaci si uživatel řekl v Nastavení.</param>
    public static InstallOffer Of(ReleaseVersion? running, bool isInstalled, ReleaseVersion? installed, bool isDeclined, bool isRequested)
    {
        if (running is null || isInstalled) return InstallOffer.None;
        if (installed is null) return isDeclined && !isRequested ? InstallOffer.None : InstallOffer.Install;
        return running.CompareTo(installed) switch { > 0 => InstallOffer.Update, 0 => InstallOffer.Same, _ => InstallOffer.Newer };
    }
}
