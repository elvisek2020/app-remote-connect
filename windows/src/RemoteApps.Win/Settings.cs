using RemoteApps.Kit;
using RemoteApps.Rdp;
using RemoteApps.Win.Terminal;

namespace RemoteApps.Win;

/// <summary>Volby společné pro všechna připojení na tomto počítači.</summary>
internal sealed record Settings
{
    private static readonly SettingsFile Store =
        new(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "settings.json"));

    /// <summary>Meze hlídá až <see cref="TerminalView.TextSize"/>.</summary>
    public double TerminalTextSize { get; init; } = TerminalView.StandardTextSize;
    public bool ReadsTerminalAloud { get; init; }

    /// <summary>Složky, které jsou v seznamu připojení sbalené.</summary>
    public IReadOnlyList<Guid>? CollapsedFolders { get; init; }
    /// <summary>Oddíl Oblíbené je sbalený.</summary>
    public bool HidesFavorites { get; init; }
    /// <summary>Filtr „Jen oblíbené“.</summary>
    public bool ShowsOnlyFavorites { get; init; }

    /// <summary>Nová připojení se otevírají ve vlastním okně místo v záložce.</summary>
    public bool OpensInWindow { get; init; }
    /// <summary>Panel se stromem připojení je sbalený.</summary>
    public bool HidesPanel { get; init; }
    /// <summary>Šířka panelu se stromem. Meze hlídá hlavní okno.</summary>
    public double PanelWidth { get; init; } = 250;

    /// <summary>V okně se soubory jsou vidět i ty, které začínají tečkou.</summary>
    public bool ShowsHiddenFiles { get; init; }

    /// <summary>Obraz vzdálené plochy.</summary>
    public RdpGraphics DesktopPicture { get; init; }
    /// <summary>V rohu relace je měření obrazu.</summary>
    public bool ShowsMeasurement { get; init; }
    /// <summary>Sdílené složky podle čísla připojení.</summary>
    public IReadOnlyDictionary<Guid, SharedFolder>? SharedFolders { get; init; }

    public bool LocksApplication { get; init; }
    /// <summary>V minutách. Meze hlídá <see cref="LockOptions.Of"/>.</summary>
    public int LocksAfterLeaving { get; init; } = LockOptions.StandardLeavingMinutes;
    /// <summary>V minutách, null znamená nikdy.</summary>
    public int? LocksWhenIdle { get; init; }

    /// <summary>Uživatel vybral Spustit bez instalace, takže se na ni aplikace po spuštění neptá.</summary>
    public bool RunsWithoutInstall { get; init; }

    public bool ChecksForUpdates { get; init; } = true;
    /// <summary>Poslední kontrola nové verze, na kterou GitHub odpověděl.</summary>
    public DateTimeOffset? LastUpdateCheck { get; init; }

    public LockOptions Lock() => LockOptions.Of(LocksApplication, LocksAfterLeaving, LocksWhenIdle);

    public Settings With(LockOptions options) => this with
    {
        LocksApplication = options.IsOn, LocksAfterLeaving = (int)options.AfterLeaving.TotalMinutes, LocksWhenIdle = (int?)options.WhenIdle?.TotalMinutes,
    };

    /// <param name="path">Null sdílení zruší.</param>
    public Settings WithSharedFolder(ConnectionProfile profile, string? path)
    {
        var folders = SharedFolders is null ? [] : new Dictionary<Guid, SharedFolder>(SharedFolders);
        if (path is not null) folders[profile.Id] = new(path, profile.Server);
        // Beze změny vrátit totéž, ať se soubor nezapisuje zbytečně.
        else if (!folders.Remove(profile.Id)) return this;
        return this with { SharedFolders = folders };
    }

    public static Settings Load() => Store.Load<Settings>();
    /// <summary>Jen přečte, poškozený soubor neopraví. Pro instalaci a odinstalaci, po kterých tenhle proces skončí.</summary>
    public static Settings Peek() => Store.Peek<Settings>();
    /// <summary>Co se při posledním čtení nepodařilo přečíst.</summary>
    public static SettingsProblem Problem => Store.Problem;
    /// <inheritdoc cref="SettingsFile.Save"/>
    public bool Save() => Store.Save(this);
}
