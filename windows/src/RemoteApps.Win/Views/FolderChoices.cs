using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Složky do výběru a do nabídky, seřazené a odsazené jako v seznamu.</summary>
internal static class FolderChoices
{
    /// <param name="none">Jak se jmenuje první položka, žádná složka.</param>
    /// <param name="isAllowed">Které složky jde vybrat; ostatní chybí.</param>
    public static IEnumerable<Choice> Of(LibraryTree tree, string none, Func<Guid, bool>? isAllowed = null) =>
        tree.AllFolders.Where(node => isAllowed?.Invoke(node.Folder.Id) ?? true)
            .Select(node => new Choice(node.Folder.Id, node.Folder.Name, Label(tree, node), Level: node.Level - 1, Folder: node.Folder, Hint: Path(tree, node)))
            .Prepend(new(null, none));

    /// <summary>Vlastní název je první, protože konec se do výběru nemusí vejít.</summary>
    private static string Label(LibraryTree tree, FolderNode node) =>
        node.Parent is { } parent && tree.Find(parent) is { } above ? $"{node.Folder.Name} ({Path(tree, above)})" : node.Folder.Name;

    /// <summary>Název i s nadřazenými složkami.</summary>
    public static string Path(LibraryTree tree, FolderNode node) =>
        node.Parent is { } parent && tree.Find(parent) is { } above ? $"{Path(tree, above)} › {node.Folder.Name}" : node.Folder.Name;
}
