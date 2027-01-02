using System.Globalization;

namespace RemoteApps.Kit;

public enum LaunchKind
{
    Normal,
    /// <summary>Ukázat instalaci, i když ji uživatel dřív odmítl.</summary>
    Install,
    Uninstall,
    /// <summary>Spouští stará verze po výměně programu a čeká, až tahle ohlásí, že naběhla.</summary>
    AfterUpdate,
    /// <summary>Aktualizace se nepovedla a běží zase původní verze.</summary>
    UpdateFailed,
}

/// <summary>Pokyn pro aplikaci na začátku příkazové řádky. Soubor s připojeními hledá zvlášť <see cref="OpenRequest.FindFile"/>.</summary>
/// <param name="OldProcess">Číslo procesu staré verze, jen u <see cref="LaunchKind.AfterUpdate"/>.</param>
/// <param name="Signal">Jméno události, kterou nová verze ohlásí, že naběhla, také jen tam.</param>
public sealed record LaunchArguments(LaunchKind Kind, int? OldProcess = null, string? Signal = null)
{
    private const string Install = "--install", Uninstall = "--uninstall", AfterUpdate = "--after-update", UpdateFailed = "--update-failed";
    private const string SignalStart = "RemoteApps-update-";

    public static string NewSignal() => $"{SignalStart}{Guid.NewGuid():N}";

    /// <summary>Čemu nerozumí, to ignoruje a program se spustí normálně.</summary>
    public static LaunchArguments Parse(IReadOnlyList<string> arguments) => arguments switch
    {
        [Install, ..] => new(LaunchKind.Install),
        [Uninstall, ..] => new(LaunchKind.Uninstall),
        [UpdateFailed, ..] => new(LaunchKind.UpdateFailed),
        [AfterUpdate, var process, var signal, ..] when int.TryParse(process, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && IsSignal(signal) =>
            new(LaunchKind.AfterUpdate, id, signal),
        _ => new(LaunchKind.Normal),
    };

    /// <summary>Totéž zpátky pro spuštění dalšího procesu.</summary>
    public IReadOnlyList<string> ToArguments() => Kind switch
    {
        LaunchKind.Install => [Install],
        LaunchKind.Uninstall => [Uninstall],
        LaunchKind.UpdateFailed => [UpdateFailed],
        LaunchKind.AfterUpdate => [AfterUpdate, OldProcess!.Value.ToString(CultureInfo.InvariantCulture), Signal!],
        _ => [],
    };

    private static bool IsSignal(string text) => text.StartsWith(SignalStart, StringComparison.Ordinal) && Guid.TryParseExact(text[SignalStart.Length..], "N", out _);
}
