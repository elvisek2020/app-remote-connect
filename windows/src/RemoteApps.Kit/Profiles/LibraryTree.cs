namespace RemoteApps.Kit;

/// <summary>Složka tak, jak se má ukázat.</summary>
public sealed class FolderNode
{
    public required Folder Folder { get; init; }
    /// <summary>1 až <see cref="LibraryTree.DeepestLevel"/>.</summary>
    public required int Level { get; init; }
    /// <summary>Složka, pod kterou je vidět; null na nejvyšší úrovni. Od <see cref="Kit.Folder.Parent"/> se může lišit.</summary>
    public required Guid? Parent { get; init; }
    /// <summary>Podsložky v pořadí. Ukazují se před připojeními.</summary>
    public required IReadOnlyList<FolderNode> Folders { get; init; }
    public required IReadOnlyList<ConnectionProfile> Profiles { get; init; }
    /// <summary>Kolik připojení je ve složce i ve všech podsložkách.</summary>
    /// <remarks>Spočítané předem, seznam se ptá u každého řádku.</remarks>
    public required int TotalCount { get; init; }
    /// <summary>Připojení ve složce i ve všech podsložkách v pořadí, v jakém jsou v rozbaleném seznamu.</summary>
    public IEnumerable<ConnectionProfile> AllProfiles => Folders.SelectMany(folder => folder.AllProfiles).Concat(Profiles);
}

/// <summary>
/// Uspořádání seznamu podle docs/FORMAT.md, stejné na všech zařízeních. Údaje v souborech nemění, i když v nich je cyklus,
/// chybějící nadřazená složka nebo moc úrovní.
/// </summary>
public sealed class LibraryTree
{
    /// <summary>Kolik úrovní složek se nejvýš ukáže.</summary>
    public const int DeepestLevel = 8;

    private readonly Dictionary<Guid, FolderNode> _nodes = [];
    private readonly IReadOnlyList<Folder> _folders;
    private readonly IReadOnlyList<ConnectionProfile> _profiles;

    public LibraryTree(IReadOnlyList<Folder> folders, IReadOnlyList<ConnectionProfile> profiles)
    {
        (_folders, _profiles) = (folders, profiles);
        var parents = Parents(folders);
        var levels = Levels(parents);
        var children = folders.ToLookup(folder => ShownParent(folder.Id, parents, levels));
        var contents = profiles.ToLookup(profile => profile.Folder is { } id && parents.ContainsKey(id) ? id : (Guid?)null);

        IReadOnlyList<FolderNode> Nodes(Guid? parent, int level) =>
            [.. Ordering.Sorted(children[parent], folder => folder.Order, folder => folder.Name, folder => folder.Id).Select(folder => _nodes[folder.Id] = Node(folder, parent, level))];
        FolderNode Node(Folder folder, Guid? parent, int level)
        {
            var (inside, own) = (Nodes(folder.Id, level + 1), Sorted(contents[folder.Id]));
            return new() { Folder = folder, Level = level, Parent = parent, Folders = inside, Profiles = own, TotalCount = own.Count + inside.Sum(node => node.TotalCount) };
        }
        static IReadOnlyList<ConnectionProfile> Sorted(IEnumerable<ConnectionProfile> profiles) =>
            Ordering.Sorted(profiles, profile => profile.Order, profile => profile.DisplayName, profile => profile.Id);

        Folders = Nodes(null, 1);
        Profiles = Sorted(contents[null]);
        // Čísla pořadí platí jen uvnitř složky, takže mezi složkami zbývá název.
        Favorites = Ordering.Sorted(profiles.Where(profile => profile.IsFavorite), _ => null, profile => profile.DisplayName, profile => profile.Id);
    }

    /// <summary>Složky na nejvyšší úrovni. Ukazují se před <see cref="Profiles"/>.</summary>
    public IReadOnlyList<FolderNode> Folders { get; }
    /// <summary>Připojení bez složky.</summary>
    public IReadOnlyList<ConnectionProfile> Profiles { get; }
    /// <summary>Oblíbená ze všech složek podle názvu.</summary>
    public IReadOnlyList<ConnectionProfile> Favorites { get; }

    /// <summary>Všechny složky v pořadí, v jakém jsou v rozbaleném seznamu; pro výběr složky.</summary>
    public IEnumerable<FolderNode> AllFolders
    {
        get
        {
            static IEnumerable<FolderNode> Flat(IReadOnlyList<FolderNode> nodes) => nodes.SelectMany(node => Flat(node.Folders).Prepend(node));
            return Flat(Folders);
        }
    }

    public FolderNode? Find(Guid folder) => _nodes.GetValueOrDefault(folder);

    /// <summary>Složka, ve které je připojení vidět. Neexistující znamená žádnou.</summary>
    public FolderNode? FolderOf(ConnectionProfile profile) => profile.Folder is { } id ? Find(id) : null;

    public IReadOnlyList<FolderNode> FoldersIn(Guid? parent) => parent is { } id ? Find(id)?.Folders ?? [] : Folders;
    public IReadOnlyList<ConnectionProfile> ProfilesIn(Guid? folder) => folder is { } id ? Find(id)?.Profiles ?? [] : Profiles;

    /// <summary>Připojení ze všech složek, která mají každé slovo v názvu, v adrese nebo v názvu některé nadřazené složky. Jsou
    /// podle názvu, protože čísla pořadí platí jen uvnitř složky.</summary>
    public IReadOnlyList<ConnectionProfile> Search(string text)
    {
        var words = TextRules.Searchable(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        bool Matches(ConnectionProfile profile)
        {
            // Oddělené řádkem, aby slovo nesedělo přes hranici dvou údajů.
            List<string> texts = [profile.DisplayName, profile.Address, profile.Endpoint.ToString()];
            for (var node = FolderOf(profile); node is not null; node = node.Parent is { } parent ? Find(parent) : null) texts.Add(node.Folder.Name);
            var all = TextRules.Searchable(string.Join('\n', texts));
            return words.All(word => all.Contains(word, StringComparison.Ordinal));
        }
        return Ordering.Sorted(_profiles.Where(Matches), _ => null, profile => profile.DisplayName, profile => profile.Id);
    }

    /// <summary>Jestli puštění připojení hned před jiné, nebo hned za něj, něco změní.</summary>
    /// <param name="before">Před které připojení tím přijde; null je konec složky.</param>
    public bool CanPlace(ConnectionProfile dragged, ConnectionProfile target, bool isBelow, out Guid? before)
    {
        before = null;
        // Rozhodují sourozenci, ne sousední řádky: hned pod poslední připojení podsložky už patří obsah jiné složky.
        List<Guid> siblings = [.. ProfilesIn(FolderOf(target)?.Folder.Id).Select(profile => profile.Id)];
        var index = siblings.IndexOf(target.Id);
        if (dragged.Id == target.Id || index < 0 || siblings.ElementAtOrDefault(isBelow ? index + 1 : index - 1) == dragged.Id) return false;
        before = !isBelow ? target.Id : index + 1 < siblings.Count ? siblings[index + 1] : null;
        return true;
    }

    /// <summary>Jestli jde složku i s podsložkami vložit do jiné, aniž by vznikl cyklus nebo moc úrovní. Rozhoduje to, co je
    /// vidět.</summary>
    /// <param name="folder">Číslo stávající i teprve vznikající složky.</param>
    /// <param name="parent">Null je nejvyšší úroveň.</param>
    public bool CanMove(Guid folder, Guid? parent)
    {
        static int Height(FolderNode node) => 1 + node.Folders.Select(Height).DefaultIfEmpty().Max();
        if (parent is null) return true;
        if (Find(parent.Value) is not { } target) return false;
        for (var above = target; above is not null; above = above.Parent is { } id ? Find(id) : null) if (above.Folder.Id == folder) return false;
        return target.Level + (Find(folder) is { } moved ? Height(moved) : 1) <= DeepestLevel;
    }

    /// <summary>Složky, které je potřeba uložit, aby se <paramref name="folder"/> ukázala pod <paramref name="parent"/> a ostatní
    /// zůstaly, jak byly vidět. Víc než jedna to je jen u cyklů a moc hlubokého zanoření.</summary>
    internal IReadOnlyList<Folder> Moving(Folder folder, Guid? parent)
    {
        var folders = _folders.ToDictionary(known => known.Id);
        var wanted = _folders.ToDictionary(known => known.Id, known => _nodes[known.Id].Parent);
        folders[folder.Id] = folder with { Parent = parent };
        wanted[folder.Id] = parent;
        HashSet<Guid> changed = [folder.Id];
        while (true)
        {
            var parents = Parents([.. folders.Values]);
            var levels = Levels(parents);
            List<Guid> wrong = [.. folders.Keys.Where(id => folders[id].Parent != wanted[id] && ShownParent(id, parents, levels) != wanted[id])];
            if (wrong.Count == 0) return [.. changed.Select(id => folders[id])];
            foreach (var id in wrong) folders[id] = folders[id] with { Parent = wanted[id] };
            changed.UnionWith(wrong);
        }
    }

    /// <summary>Nadřazené složky bez neexistujících a bez cyklů, ale s libovolně mnoha úrovněmi.</summary>
    private static Dictionary<Guid, Guid?> Parents(IReadOnlyList<Folder> folders)
    {
        var known = folders.Select(folder => folder.Id).ToHashSet();
        var parents = folders.ToDictionary(folder => folder.Id, folder => folder.Parent is { } parent && parent != folder.Id && known.Contains(parent) ? folder.Parent : null);
        HashSet<Guid> settled = [];
        foreach (var start in known)
        {
            List<Guid> path = [];
            HashSet<Guid> onPath = [];
            Guid? next = start;
            while (next is { } id && !settled.Contains(id) && onPath.Add(id))
            {
                path.Add(id);
                next = parents[id];
            }
            // Cesta se vrátila sama do sebe: na nejvyšší úroveň patří složka s nejmenším číslem z cyklu.
            if (next is { } repeated && onPath.Contains(repeated))
                parents[path[path.IndexOf(repeated)..].Aggregate((least, id) => Ordering.CompareIds(id, least) < 0 ? id : least)] = null;
            settled.UnionWith(path);
        }
        return parents;
    }

    private static Dictionary<Guid, int> Levels(Dictionary<Guid, Guid?> parents)
    {
        Dictionary<Guid, int> levels = [];
        foreach (var start in parents.Keys)
        {
            // Bez rekurze: řetěz z cizího souboru může být dlouhý.
            Stack<Guid> path = [];
            Guid? next = start;
            for (; next is { } id && !levels.ContainsKey(id); next = parents[id]) path.Push(id);
            var level = next is { } reached ? levels[reached] : 0;
            while (path.TryPop(out var id)) levels[id] = ++level;
        }
        return levels;
    }

    /// <summary>Hlubší složky se ukážou na poslední povolené úrovni, pod svým předkem z předposlední.</summary>
    private static Guid? ShownParent(Guid folder, Dictionary<Guid, Guid?> parents, Dictionary<Guid, int> levels)
    {
        while (levels[folder] > DeepestLevel) folder = parents[folder]!.Value;
        return parents[folder];
    }
}
