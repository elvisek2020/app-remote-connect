using System.Windows;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

public enum SectionKind { Favorites, Folder, Rest }

/// <summary>Záhlaví v seznamu: Oblíbené, složka, nebo připojení bez složky.</summary>
/// <param name="Folder">Jen u <see cref="SectionKind.Folder"/>.</param>
/// <param name="Level">1 až <see cref="LibraryTree.DeepestLevel"/>.</param>
/// <param name="Parent">Složka, pod kterou je tahle vidět.</param>
/// <param name="Count">Připojení i se všemi podsložkami.</param>
public sealed record HeaderRow(SectionKind Kind, string Title, Folder? Folder, int Level, Guid? Parent, int Count, bool IsExpanded)
{
    private static readonly Folder FavoritesLook = new() { Icon = "star", Color = "yellow" };

    /// <summary>Co má vedle názvu za ikonu; null žádnou.</summary>
    public Folder? Look => Kind == SectionKind.Favorites ? FavoritesLook : Folder;
    public string Chevron => IsExpanded ? Glyphs.Expanded : Glyphs.Collapsed;
    public Thickness Indent => new((Level - 1) * 20, 0, 0, 0);
    /// <inheritdoc cref="ProfileRow.GripVisibility"/>
    public Visibility GripVisibility => Kind == SectionKind.Folder ? Visibility.Visible : Visibility.Hidden;

    /// <summary>Tentýž oddíl, i když se mezitím změnil jeho obsah.</summary>
    internal bool IsSame(HeaderRow other) => Kind == other.Kind && Folder?.Id == other.Folder?.Id;

    /// <summary>Tohle přečte čtečka obrazovky.</summary>
    public override string ToString() => string.Join(", ", new[]
    {
        Title, Kind == SectionKind.Folder ? "složka" : "skupina", Level > 1 ? $"úroveň {Level}" : "", $"připojení: {Count}", IsExpanded ? "rozbaleno" : "sbaleno",
    }.Where(part => part.Length > 0));
}

/// <summary>Připojení v seznamu. Oblíbené je v něm dvakrát, v oddílu Oblíbené a ve své složce.</summary>
/// <param name="Username">Účet, který opravdu platí, tedy i z přístupových údajů.</param>
/// <param name="Level">Úroveň složky, ve které je; 0 v seznamu bez záhlaví.</param>
/// <param name="Folder">Složka, ve které je vidět.</param>
/// <param name="IsInFavorites">Je v oddílu Oblíbené, ve filtru nebo ve výsledku hledání, tedy podle názvu a mimo pořadí své složky.</param>
/// <param name="Path">Názvy složek ve výsledku hledání, kde záhlaví nejsou.</param>
public sealed record ProfileRow(ConnectionProfile Profile, string Username, bool IsConnected, int Level, Guid? Folder, bool IsInFavorites, string Path = "")
{
    public Thickness Indent => new(Level == 0 ? 4 : 8 + Level * 20, 4, 4, 4);
    public string Title => Profile.DisplayName;
    public string Detail
    {
        get
        {
            var text = Username.Length == 0 ? Profile.Address : $"{Username} na {Profile.Address}";
            if (Profile.UsesTunnel) text += " přes SSH tunel";
            // Vlastní ikona už neříká, čím se připojuje.
            if (Profile.KnownIcon is not null) text += $" · {Profile.Kind.Title()}";
            return Path.Length == 0 ? text : $"{text} · {Path}";
        }
    }
    public string Note => Texts.Limitation(Profile) is null ? "" : "Tunel zatím umí jen aplikace pro Apple";
    public Visibility NoteVisibility => Note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility StarVisibility => Profile.IsFavorite ? Visibility.Visible : Visibility.Collapsed;
    public string Status => IsConnected ? "Připojeno" : "";
    /// <summary>Kde se pořadí měnit nedá, úchyt není, ale místo po něm zůstane, aby řádky lícovaly.</summary>
    public Visibility GripVisibility => IsInFavorites ? Visibility.Hidden : Visibility.Visible;

    /// <summary>Tohle přečte čtečka obrazovky.</summary>
    public override string ToString() => string.Join(", ", new[] { Title, Profile.KnownIcon is null ? Profile.Kind.Title() : "", Detail, Note, Profile.IsFavorite ? "oblíbené" : "", Status }.Where(part => part.Length > 0));
}

/// <summary>Obsah seznamu připojení.</summary>
internal static class LibraryRows
{
    /// <param name="search">Hledaný text; prázdný ukáže celý seznam.</param>
    public static List<object> Of(App app, string search)
    {
        var tree = app.Library.Tree;
        var settings = app.Settings;
        var collapsed = settings.CollapsedFolders ?? [];
        ProfileRow Row(ConnectionProfile profile, int level, bool isInFavorites) =>
            new(profile, app.Logins.Resolve(profile).Username, app.IsConnected(profile.Id), level, tree.FolderOf(profile)?.Folder.Id, isInFavorites);

        // Hledá se ve všech, i když jsou jinak vidět jen oblíbená.
        if (search.Length > 0)
            return [.. tree.Search(search).Select(profile => Row(profile, 0, true) with { Path = tree.FolderOf(profile) is { } node ? FolderChoices.Path(tree, node) : "" })];
        if (settings.ShowsOnlyFavorites) return [.. tree.Favorites.Select(profile => Row(profile, 0, true))];

        List<object> rows = [];
        if (tree.Favorites.Count > 0)
        {
            rows.Add(new HeaderRow(SectionKind.Favorites, "Oblíbené", null, 1, null, tree.Favorites.Count, !settings.HidesFavorites));
            if (!settings.HidesFavorites) rows.AddRange(tree.Favorites.Select(profile => Row(profile, 1, true)));
        }
        void Add(FolderNode node)
        {
            var isExpanded = !collapsed.Contains(node.Folder.Id);
            rows.Add(new HeaderRow(SectionKind.Folder, node.Folder.Name, node.Folder, node.Level, node.Parent, node.TotalCount, isExpanded));
            if (!isExpanded) return;
            foreach (var inner in node.Folders) Add(inner);
            rows.AddRange(node.Profiles.Select(profile => Row(profile, node.Level, false)));
        }
        foreach (var node in tree.Folders) Add(node);
        if (tree.Profiles.Count == 0) return rows;
        var hasHeader = rows.Count > 0;
        var showsRest = !hasHeader || !collapsed.Contains(Guid.Empty);
        if (hasHeader) rows.Add(new HeaderRow(SectionKind.Rest, tree.Folders.Count > 0 ? "Bez složky" : "Všechna připojení", null, 1, null, tree.Profiles.Count, showsRest));
        if (showsRest) rows.AddRange(tree.Profiles.Select(profile => Row(profile, hasHeader ? 1 : 0, false)));
        return rows;
    }
}
