using System.Globalization;

namespace RemoteApps.Kit;

/// <summary>Co něco používá, třeba přístupové údaje nebo SSH klíč.</summary>
public sealed record Users(IReadOnlyList<ConnectionProfile> Profiles, IReadOnlyList<SshTunnel> Tunnels, IReadOnlyList<SharedLogin> Logins)
{
    public bool IsEmpty => Profiles.Count + Tunnels.Count + Logins.Count == 0;
}

/// <summary>
/// Všechno, co si aplikace pamatuje, a změny, které se dotknou víc položek naráz. Patří vláknu rozhraní stejně jako úložiště.
/// Zápis může skončit chybou <see cref="IOException"/>, <see cref="UnauthorizedAccessException"/>,
/// <see cref="NewerProfileException"/> nebo <see cref="SecretStoreException"/>.
/// </summary>
public sealed partial class Library
{
    /// <param name="directory">Složka, ve které jsou složky s jednotlivými druhy položek.</param>
    public Library(string directory, ISecretStore secrets, ISshKeyStore keys)
    {
        (Secrets, Keys) = (secrets, keys);
        Logins = new(Path.Combine(directory, "Logins"), secrets);
        Tunnels = new(Path.Combine(directory, "Tunnels"));
        Folders = new(Path.Combine(directory, "Folders"));
        Profiles = new(Path.Combine(directory, "Profiles"), secrets, Logins);
    }

    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps");

    public ProfileStore Profiles { get; }
    public FolderStore Folders { get; }
    public LoginStore Logins { get; }
    public TunnelStore Tunnels { get; }
    public ISecretStore Secrets { get; }
    public ISshKeyStore Keys { get; }

    /// <summary>Soubory, které se nepodařilo přečíst.</summary>
    public IReadOnlyList<string> UnreadableFiles => [.. Folders.UnreadableFiles, .. Profiles.UnreadableFiles, .. Logins.UnreadableFiles, .. Tunnels.UnreadableFiles];
    /// <summary>Kolik z nich je položek z novější verze aplikace. Tahle je neukáže ani nepřepíše.</summary>
    public int NewerItems => Folders.NewerFiles.Count + Profiles.NewerFiles.Count + Logins.NewerFiles.Count + Tunnels.NewerFiles.Count;
    /// <summary>Soubory, které jsou opravdu poškozené.</summary>
    public IReadOnlyList<string> DamagedFiles =>
        [.. Folders.UnreadableFiles.Except(Folders.NewerFiles), .. Profiles.UnreadableFiles.Except(Profiles.NewerFiles), .. Logins.UnreadableFiles.Except(Logins.NewerFiles), .. Tunnels.UnreadableFiles.Except(Tunnels.NewerFiles)];

    /// <summary>Současné uspořádání seznamu. Počítá se pokaždé znovu.</summary>
    public LibraryTree Tree => new(Folders.Folders, Profiles.Profiles);

    // Úpravy

    /// <summary>Uloží připojení z editoru. V jiné složce by staré číslo pořadí znamenalo náhodné místo, takže se zahodí.</summary>
    public void Save(ConnectionProfile profile)
    {
        var tree = Tree;
        if (Profiles.Find(profile.Id) is { } old && tree.FolderOf(old)?.Folder.Id != tree.FolderOf(profile)?.Folder.Id) profile = profile with { Order = null };
        Profiles.Save(profile);
    }

    /// <summary>Uloží složku z editoru i s umístěním podle <see cref="Folder.Parent"/>.</summary>
    /// <exception cref="FolderPlacementException">Podle <see cref="LibraryTree.CanMove"/> to nejde.</exception>
    public void Save(Folder folder)
    {
        if (Folders.Find(folder.Id) is not { } old || old.Parent == folder.Parent) Folders.Save(folder);
        else Move(folder, old, folder.Parent);
    }

    // Pořadí a přesuny. Co se mezitím smazalo, to se nepřesune.

    /// <summary>Přesune připojení na konec jiné složky; null je seznam bez složky.</summary>
    public void Move(ConnectionProfile profile, Guid? folder)
    {
        if (Profiles.Find(profile.Id) is { } current && Tree.FolderOf(current)?.Folder.Id != folder) Profiles.Save(current with { Folder = folder, Order = null });
    }

    /// <summary>Přesune složku i s obsahem na konec jiné složky; null je nejvyšší úroveň.</summary>
    /// <exception cref="FolderPlacementException">Podle <see cref="LibraryTree.CanMove"/> to nejde.</exception>
    public void Move(Folder folder, Guid? parent)
    {
        if (Folders.Find(folder.Id) is { } current && Tree.Find(current.Id)?.Parent != parent) Move(current, current, parent);
    }

    /// <param name="folder">Nová podoba složky, u které na umístění a pořadí nezáleží.</param>
    private void Move(Folder folder, Folder old, Guid? parent)
    {
        var tree = Tree;
        if (!tree.CanMove(old.Id, parent)) throw new FolderPlacementException();
        Restore(tree.Moving(folder with { Order = tree.Find(old.Id)!.Parent == parent ? old.Order : null }, parent));
    }

    private void Restore(IReadOnlyList<Folder> folders) => Folders.Together(() =>
    {
        foreach (var folder in folders.Where(folder => folder != Folders.Find(folder.Id))) Folders.Restore(folder);
    });

    /// <summary>Dá připojení do složky na určené místo.</summary>
    /// <param name="before">Připojení, před které patří; null je konec.</param>
    public void Place(ConnectionProfile profile, Guid? folder, Guid? before)
    {
        if (Profiles.Find(profile.Id) is not { } current) return;
        var tree = Tree;
        var isHere = tree.FolderOf(current)?.Folder.Id == folder;
        if (Arranged(tree.ProfilesIn(folder), current, isHere, before, known => known.Id, known => known.Order) is not { } arranged) return;
        Profiles.Together(() =>
        {
            foreach (var (known, order) in arranged)
            {
                // Údaj se složkou, která tu není, se nemění, dokud připojení zůstává na nejvyšší úrovni.
                var changed = known.Id == current.Id && !isHere ? known with { Folder = folder, Order = order } : known with { Order = order };
                if (changed != known) Profiles.Save(changed);
            }
        });
    }

    /// <summary>Dá složku i s obsahem pod jinou na určené místo.</summary>
    /// <param name="before">Složka, před kterou patří; null je konec.</param>
    /// <exception cref="FolderPlacementException">Podle <see cref="LibraryTree.CanMove"/> to nejde.</exception>
    public void Place(Folder folder, Guid? parent, Guid? before)
    {
        if (Folders.Find(folder.Id) is not { } current) return;
        var tree = Tree;
        var isHere = tree.Find(current.Id)?.Parent == parent;
        if (!isHere && !tree.CanMove(current.Id, parent)) throw new FolderPlacementException();
        IReadOnlyList<Folder> siblings = [.. tree.FoldersIn(parent).Select(node => node.Folder)];
        if (Arranged(siblings, current, isHere, before, known => known.Id, known => known.Order) is not { } arranged) return;
        // U rozbitých dat přesun opraví i jiné složky, a to i mezi sourozenci. Číslo se k opravě přidá, nesmí ji nahradit.
        var changed = isHere ? [] : tree.Moving(current, parent).ToDictionary(known => known.Id);
        foreach (var (known, order) in arranged) changed[known.Id] = changed.GetValueOrDefault(known.Id, known) with { Order = order };
        Restore([.. changed.Values]);
    }

    /// <summary>Sourozenci v novém pořadí s novými čísly; null, když položka na určeném místě už je.</summary>
    private static List<(T Item, long? Order)>? Arranged<T>(IReadOnlyList<T> siblings, T moved, bool isHere, Guid? before, Func<T, Guid> id, Func<T, long?> order)
    {
        if (before == id(moved)) return null;
        List<T> others = [.. siblings.Where(known => id(known) != id(moved))];
        var index = before is { } next && others.FindIndex(known => id(known) == next) is >= 0 and var found ? found : others.Count;
        if (isHere && index < siblings.Count && id(siblings[index]) == id(moved)) return null;
        var orders = Ordering.Insert([.. others.Select(order)], index);
        others.Insert(index, moved);
        return [.. others.Zip(orders)];
    }

    /// <summary>Jestli jde připojení posunout mezi sourozenci: -1 nahoru, 1 dolů.</summary>
    public bool CanShift(ConnectionProfile profile, int by) => Neighbor(SiblingsOf(profile), profile.Id, by).Exists;
    /// <inheritdoc cref="CanShift(ConnectionProfile, int)"/>
    public bool CanShift(Folder folder, int by) => Neighbor(SiblingsOf(folder), folder.Id, by).Exists;

    /// <summary>Posune připojení o jedno místo: -1 nahoru, 1 dolů.</summary>
    public void Shift(ConnectionProfile profile, int by)
    {
        if (Profiles.Find(profile.Id) is { } current && Neighbor(SiblingsOf(current), current.Id, by) is (true, var before)) Place(current, Tree.FolderOf(current)?.Folder.Id, before);
    }

    /// <summary>Posune složku o jedno místo: -1 nahoru, 1 dolů.</summary>
    public void Shift(Folder folder, int by)
    {
        if (Folders.Find(folder.Id) is { } current && Neighbor(SiblingsOf(current), current.Id, by) is (true, var before)) Place(current, Tree.Find(current.Id)?.Parent, before);
    }

    private List<Guid> SiblingsOf(ConnectionProfile profile)
    {
        var tree = Tree;
        return [.. tree.ProfilesIn(tree.FolderOf(profile)?.Folder.Id).Select(known => known.Id)];
    }

    private List<Guid> SiblingsOf(Folder folder)
    {
        var tree = Tree;
        return [.. tree.FoldersIn(tree.Find(folder.Id)?.Parent).Select(node => node.Folder.Id)];
    }

    /// <returns>Jestli v tom směru někdo je a před koho položka po posunutí patří.</returns>
    private static (bool Exists, Guid? Before) Neighbor(List<Guid> siblings, Guid id, int by)
    {
        var index = siblings.IndexOf(id);
        if (index < 0 || index + by < 0 || index + by >= siblings.Count) return (false, null);
        var before = by < 0 ? index + by : index + by + 1;
        return (true, before < siblings.Count ? siblings[before] : null);
    }

    /// <summary>Zahodí ruční pořadí připojení ve složce; null je seznam bez složky.</summary>
    public void SortProfiles(Guid? folder) => Profiles.Together(() =>
    {
        foreach (var profile in Tree.ProfilesIn(folder).Where(profile => profile.Order is not null)) Profiles.Save(profile with { Order = null });
    });

    /// <summary>Zahodí ruční pořadí podsložek; null je nejvyšší úroveň.</summary>
    public void SortFolders(Guid? parent) => Folders.Together(() =>
    {
        foreach (var node in Tree.FoldersIn(parent).Where(node => node.Folder.Order is not null)) Folders.Save(node.Folder with { Order = null });
    });

    /// <summary>Smaže složku. Její obsah se přesune do nadřazené; když žádná není, ukazuje na složku, která neexistuje,
    /// takže je na nejvyšší úrovni.</summary>
    public void Delete(Folder folder)
    {
        var tree = Tree;
        // Nejdřív obsah: kdyby se něco nepovedlo, složka zůstane a jde to zkusit znovu.
        if (tree.Find(folder.Id)?.Parent is { } parent)
        {
            Profiles.Together(() =>
            {
                foreach (var profile in Profiles.Profiles.Where(profile => profile.Folder == folder.Id).ToList()) Profiles.Save(profile with { Folder = parent, Order = null });
            });
            Folders.Together(() =>
            {
                // Složka z cyklu, která je sama na nejvyšší úrovni, tam zůstane. Jinak by mohla skončit sama v sobě.
                foreach (var child in Folders.Folders.Where(child => child.Parent == folder.Id && tree.Find(child.Id)!.Parent is not null).ToList())
                    Folders.Restore(child with { Parent = parent, Order = null });
            });
        }
        Folders.Delete(folder.Id);
    }

    // Nové připojení a údaje celé složky

    /// <summary>Nové připojení k úpravě v editoru. Když všechna stejného druhu v téže složce používají tytéž přístupové údaje,
    /// předvyplní i je; rozhodne až uživatel, který je v editoru uvidí.</summary>
    /// <param name="folder">Složka, ve které vzniká; null je žádná.</param>
    public ConnectionProfile New(ProfileKind kind, Guid? folder)
    {
        List<Guid?> logins = folder is null ? [] : [.. Tree.ProfilesIn(folder).Where(profile => profile.Kind == kind).Select(profile => Logins.Of(profile)?.Id).Distinct()];
        return ConnectionProfile.Create(kind) with { Folder = folder, Login = logins.Count == 1 ? logins[0] : null };
    }

    /// <summary>Přiřadí přístupové údaje připojením, která uživatel vybral. Každé dostane vlastní odkaz, složka si nic nepamatuje.</summary>
    /// <param name="login">Null údaje odebere. Zůstane jméno účtu a na heslo se aplikace zeptá jako po smazání údajů.</param>
    /// <returns>Co se nepodařilo a proč. Taková připojení zůstala, jak byla.</returns>
    public IReadOnlyList<string> Assign(SharedLogin? login, IEnumerable<Guid> profiles)
    {
        List<string> failures = [];
        Profiles.Together(() =>
        {
            foreach (var profile in profiles.Select(Profiles.Find).OfType<ConnectionProfile>().Where(profile => profile.Kind != ProfileKind.Web && profile.Login != login?.Id))
            {
                try
                {
                    if (login is null && Logins.Of(profile) is { } old)
                    {
                        // Heslo z doby před přístupovými údaji by teď začalo znovu platit, aniž by o něm uživatel věděl.
                        Secrets.Delete(profile.Id);
                        Profiles.Save(profile with { Username = old.Username, Login = null });
                    }
                    else Profiles.Save(profile with { Login = login?.Id });
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecretStoreException or NewerProfileException)
                {
                    failures.Add($"{profile.DisplayName}: {error.Message}");
                }
            }
        });
        return failures;
    }

    // Duplikování

    /// <summary>Kopie k úpravě v editoru. Neuloží se nic, dokud ji nedostane <see cref="SaveCopy"/>.</summary>
    public ConnectionProfile CopyOf(ConnectionProfile original)
    {
        const string mark = " – kopie";
        var name = original.DisplayName;
        // Kopie kopie je další kopie téhož.
        if (name.LastIndexOf(mark, StringComparison.Ordinal) is > 0 and var end && name[(end + mark.Length)..] is var rest
            && (rest.Length == 0 || rest[0] == ' ' && int.TryParse(rest.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out _))) name = name[..end];
        var taken = Profiles.Profiles.Select(profile => profile.DisplayName).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        for (var number = 1; ; number++)
        {
            var suffix = number == 1 ? mark : $"{mark} {number}";
            var text = new StringInfo(name);
            var copy = text.LengthInTextElements + suffix.Length <= TextRules.LongestTitle ? name + suffix : text.SubstringByTextElements(0, TextRules.LongestTitle - suffix.Length) + suffix;
            if (!taken.Contains(copy)) return original with { Id = Guid.NewGuid(), Name = copy, IsFavorite = false, Order = null };
        }
    }

    /// <summary>Uloží kopii hned za originál, pokud zůstala v jeho složce. Vlastní heslo dostane, jen když pořád patří stejnému
    /// serveru a účtu.</summary>
    /// <param name="copy">Výsledek <see cref="CopyOf"/> po úpravě v editoru.</param>
    public void SaveCopy(ConnectionProfile copy, Guid original)
    {
        var source = Profiles.Find(original);
        // S přístupovými údaji se vlastní heslo nepoužívá, takže by jen zbytečně leželo na dvou místech.
        if (source is not null && Logins.Of(copy) is null && !copy.InvalidatesPassword(source)
            && Secrets.Load(original) is { } saved && copy.Accepts(saved.Server, saved.Username)) Secrets.Save(copy.Id, saved);
        try { Profiles.Save(copy); }
        catch
        {
            Secrets.Delete(copy.Id);
            throw;
        }
        if (source is null) return;
        var tree = Tree;
        var folder = tree.FolderOf(source)?.Folder.Id;
        if (tree.FolderOf(copy)?.Folder.Id != folder) return;
        var siblings = tree.ProfilesIn(folder).Where(profile => profile.Id != copy.Id).ToList();
        var next = siblings.FindIndex(profile => profile.Id == original) + 1;
        Place(copy, folder, before: next < siblings.Count ? siblings[next].Id : null);
    }

    // Přístupové údaje a klíče

    public Users UsersOf(SharedLogin login) => new(
        [.. Profiles.Profiles.Where(profile => profile.Login == login.Id)], [.. Tunnels.Tunnels.Where(tunnel => tunnel.Login == login.Id)], []);

    public Users UsersOf(SshKeyInfo key) => new(
        [.. Profiles.Profiles.Where(profile => profile.ImportedKey == key.Id)], [.. Tunnels.Tunnels.Where(tunnel => tunnel.ImportedKey == key.Id)],
        [.. Logins.Logins.Where(login => login.ImportedKey == key.Id)]);

    /// <summary>Smaže přístupové údaje i s heslem. Kdo je používal, si nechá jejich účet a na heslo se zeptá.</summary>
    public void Delete(SharedLogin login)
    {
        var username = Logins.Find(login.Id)?.Username ?? login.Username;
        var users = UsersOf(login);
        Profiles.Together(() =>
        {
            foreach (var profile in users.Profiles)
            {
                // Heslo z doby před přístupovými údaji by teď začalo znovu platit, aniž by o něm uživatel věděl.
                Secrets.Delete(profile.Id);
                Profiles.Save(profile with { Username = username, Login = null });
            }
        });
        Tunnels.Together(() => { foreach (var tunnel in users.Tunnels) Tunnels.Save(tunnel with { Username = username, Login = null }); });
        Logins.Delete(login.Id);
    }

    /// <summary>Smaže importovaný klíč. Kdo ho používal, se přihlásí heslem.</summary>
    public void Delete(SshKeyInfo key)
    {
        var users = UsersOf(key);
        Keys.Delete(key.Id);
        Profiles.Together(() => { foreach (var profile in users.Profiles) Profiles.Save(profile with { SshLogin = new SshLoginMethod.Password() }); });
        Logins.Together(() => { foreach (var login in users.Logins) Logins.Save(login with { SshLogin = new SshLoginMethod.Password() }); });
        Tunnels.Together(() => { foreach (var tunnel in users.Tunnels) Tunnels.Save(tunnel with { SshLogin = new SshLoginMethod.Password() }); });
    }
}
