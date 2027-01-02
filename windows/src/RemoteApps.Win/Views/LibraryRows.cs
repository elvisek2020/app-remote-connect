using System.Windows;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

public enum SectionKind { Favorites, Folder }

/// <summary>Složka nebo Oblíbené ve stromu. V přehledu jen složka.</summary>
/// <param name="Folder">Jen u <see cref="SectionKind.Folder"/>.</param>
/// <param name="Level">1 až <see cref="LibraryTree.DeepestLevel"/>.</param>
/// <param name="Parent">Složka, pod kterou je tahle vidět.</param>
/// <param name="Count">Připojení i se všemi podsložkami.</param>
public sealed record HeaderRow(SectionKind Kind, string Title, Folder? Folder, int Level, Guid? Parent, int Count, bool IsExpanded)
{
    private static readonly Folder FavoritesLook = new() { Icon = "star", Color = "yellow" };

    /// <summary>Co má před názvem za ikonu; null žádnou.</summary>
    public Folder? Look => Kind == SectionKind.Favorites ? FavoritesLook : Folder;
    public Visibility LookVisibility => Look is null ? Visibility.Collapsed : Visibility.Visible;
    public string Chevron => IsExpanded ? Glyphs.Expanded : Glyphs.Collapsed;
    /// <summary>O kolik úrovní je řádek odsazený.</summary>
    public int Depth => Level - 1;
    public string Tip => $"{Title}\n{Count} připojení";

    // Sloupce přehledu
    public string Address => "";
    public string Account => "";
    public string KindTitle => $"Složka ({Count})";
    public string State => "";
    public TabStatus? Status => null;

    /// <summary>Tentýž oddíl, i když se mezitím změnil jeho obsah.</summary>
    internal bool IsSame(HeaderRow other) => Kind == other.Kind && Folder?.Id == other.Folder?.Id;

    /// <summary>Tohle přečte čtečka obrazovky. Jestli je řádek sbalený, ví od stromu.</summary>
    public override string ToString() => string.Join(", ", new[]
    {
        Title, Kind == SectionKind.Folder ? "složka" : "skupina", Level > 1 ? $"úroveň {Level}" : "", $"připojení: {Count}",
    }.Where(part => part.Length > 0));
}

/// <summary>Řádek pod rozbalenou složkou, ve které nic není. Vybrat nejde.</summary>
/// <param name="Folder">Ta prázdná složka.</param>
/// <param name="Depth">O kolik úrovní je řádek odsazený.</param>
public sealed record EmptyRow(Guid Folder, int Depth)
{
    /// <summary>Hledání psaním ve stromu ho přeskočí.</summary>
    public string Title => "";
    public string? Tip => null;
    public override string ToString() => "Prázdná složka";
}

/// <summary>Připojení ve stromu nebo v přehledu. Oblíbené je ve stromu dvakrát, v oddílu Oblíbené a ve své složce.</summary>
/// <param name="Username">Účet, který opravdu platí, tedy i z přístupových údajů.</param>
/// <param name="Status">Stav relace, nebo null, když otevřená není.</param>
/// <param name="Level">Úroveň složky, ve které je; 0 bez ní.</param>
/// <param name="Folder">Složka, ve které je vidět.</param>
/// <param name="IsInFavorites">Je v oddílu Oblíbené, ve filtru nebo ve výsledku hledání, tedy podle názvu a mimo pořadí své složky.</param>
/// <param name="Path">Názvy složek ve výsledku hledání, kde záhlaví nejsou.</param>
public sealed record ProfileRow(ConnectionProfile Profile, string Username, TabStatus? Status, int Level, Guid? Folder, bool IsInFavorites, string Path = "")
{
    public int Depth => Level;
    public string Title => Profile.DisplayName;
    /// <summary>Hledané připojení je vidět bez složek, takže se připíšou za název.</summary>
    public string Suffix => Path.Length == 0 ? "" : $"   {Path}";
    public string Note => Texts.Limitation(Profile) is null ? "" : "Tunel zatím umí jen aplikace pro Apple";
    public Visibility StarVisibility => Profile.IsFavorite ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Kde se pořadí měnit nedá, úchyt není, ale místo po něm zůstane, aby řádky lícovaly.</summary>
    public Visibility GripVisibility => IsInFavorites ? Visibility.Hidden : Visibility.Visible;

    // Sloupce přehledu
    public string Address => Profile.UsesTunnel ? $"{Profile.Address} přes SSH" : Profile.Address;
    public string Account => Username;
    public string KindTitle => Profile.Kind.Title();
    public string State => Status?.Title() ?? Note;

    /// <summary>Na řádku ve stromu je jen název, zbytek se ukáže po najetí.</summary>
    public string Tip => string.Join('\n', new[] { Title, Username.Length == 0 ? Address : $"{Username} na {Address}", KindTitle, Path, Note, Status?.Title() ?? "" }.Where(line => line.Length > 0));

    /// <summary>Tohle přečte čtečka obrazovky.</summary>
    public override string ToString() =>
        string.Join(", ", new[] { Title, KindTitle, Username.Length == 0 ? Address : $"{Username} na {Address}", Path, Note, Profile.IsFavorite ? "oblíbené" : "", Status?.Title() ?? "" }.Where(part => part.Length > 0));
}

/// <summary>Co ukazuje přehled. Bez oddílu je to celý kořen: složky nejvyšší úrovně a připojení bez složky.</summary>
internal readonly record struct Place(SectionKind? Section, Guid? Folder)
{
    public static Place In(Guid? folder) => folder is null ? default : new(SectionKind.Folder, folder);
}

/// <summary>Obsah stromu a přehledu.</summary>
internal static class LibraryRows
{
    private static ProfileRow Row(App app, LibraryTree tree, ConnectionProfile profile, int level, bool isInFavorites) =>
        new(profile, app.Logins.Resolve(profile).Username, app.StatusOf(profile.Id), level, tree.FolderOf(profile)?.Folder.Id, isInFavorites);

    private static HeaderRow Row(FolderNode node, bool isExpanded) => new(SectionKind.Folder, node.Folder.Name, node.Folder, node.Level, node.Parent, node.TotalCount, isExpanded);

    /// <summary>Řádky stromu.</summary>
    /// <param name="search">Hledaný text; prázdný ukáže celý strom.</param>
    public static List<object> Of(App app, LibraryTree tree, string search)
    {
        var settings = app.Settings;
        var collapsed = (settings.CollapsedFolders ?? []).ToHashSet();
        ProfileRow Profile(ConnectionProfile profile, int level, bool isInFavorites) => Row(app, tree, profile, level, isInFavorites);

        // Hledá se ve všech, i když jsou jinak vidět jen oblíbená.
        if (search.Length > 0)
            return [.. tree.Search(search).Select(profile => Profile(profile, 0, true) with { Path = tree.FolderOf(profile) is { } node ? FolderChoices.Path(tree, node) : "" })];
        if (settings.ShowsOnlyFavorites) return [.. tree.Favorites.Select(profile => Profile(profile, 0, true))];

        List<object> rows = [];
        if (tree.Favorites.Count > 0)
        {
            rows.Add(new HeaderRow(SectionKind.Favorites, "Oblíbené", null, 1, null, tree.Favorites.Count, !settings.HidesFavorites));
            if (!settings.HidesFavorites) rows.AddRange(tree.Favorites.Select(profile => Profile(profile, 1, true)));
        }
        void Add(FolderNode node)
        {
            var isExpanded = !collapsed.Contains(node.Folder.Id);
            rows.Add(Row(node, isExpanded));
            if (!isExpanded) return;
            foreach (var inner in node.Folders) Add(inner);
            rows.AddRange(node.Profiles.Select(profile => Profile(profile, node.Level, false)));
            if (node.Folders.Count + node.Profiles.Count == 0) rows.Add(new EmptyRow(node.Folder.Id, node.Level));
        }
        foreach (var node in tree.Folders) Add(node);
        // Bez složky je rovnou na nejvyšší úrovni.
        rows.AddRange(tree.Profiles.Select(profile => Profile(profile, 0, false)));
        return rows;
    }

    /// <summary>Řádky přehledu: podsložky a připojení, která jsou přímo na tom místě.</summary>
    public static List<object> Of(App app, LibraryTree tree, Place place)
    {
        var isFavorites = place.Section == SectionKind.Favorites;
        var folders = isFavorites ? [] : tree.FoldersIn(place.Folder);
        var profiles = isFavorites ? tree.Favorites : tree.ProfilesIn(place.Folder);
        return [.. folders.Select(node => Row(node, false)), .. profiles.Select(profile => Row(app, tree, profile, 0, isFavorites))];
    }

    public static string Title(LibraryTree tree, Place place) => place switch
    {
        { Folder: { } folder } => tree.Find(folder)?.Folder.Name ?? "",
        { Section: SectionKind.Favorites } => "Oblíbené",
        _ => "Všechna připojení",
    };

    /// <summary>Nadřazená místa od kořene, bez místa samotného.</summary>
    public static List<Place> Above(LibraryTree tree, Place place)
    {
        List<Place> above = [];
        if (place == default) return above;
        for (var parent = place.Folder is { } folder ? tree.Find(folder)?.Parent : null; parent is { } id; parent = tree.Find(id)?.Parent) above.Add(Place.In(id));
        above.Add(default);
        above.Reverse();
        return above;
    }
}
