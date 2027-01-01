using System.IO;
using System.Text.Json;
using RemoteApps.Win.Terminal;

namespace RemoteApps.Win;

/// <summary>Volby společné pro všechna připojení na tomto počítači.</summary>
internal sealed record Settings
{
    private static readonly string Path =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "settings.json");

    /// <summary>Meze hlídá až <see cref="TerminalView.TextSize"/>.</summary>
    public double TerminalTextSize { get; init; } = TerminalView.StandardTextSize;
    public bool ReadsTerminalAloud { get; init; }

    /// <summary>Složky, které jsou v seznamu připojení sbalené; prázdné číslo jsou připojení bez složky.</summary>
    public IReadOnlyList<Guid>? CollapsedFolders { get; init; }
    /// <summary>Oddíl Oblíbené je sbalený.</summary>
    public bool HidesFavorites { get; init; }
    /// <summary>Filtr „Jen oblíbené“.</summary>
    public bool ShowsOnlyFavorites { get; init; }

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(Path)) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    /// <summary>Když se zápis nepovede, volba jen neplatí příště.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllBytes(Path, JsonSerializer.SerializeToUtf8Bytes(this));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
