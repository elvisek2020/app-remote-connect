using System.Security.Cryptography;

namespace RemoteApps.Kit;

/// <param name="WithoutKey">Připojení, přístupové údaje a tunely, které se přepnou na heslo, protože jejich klíč v souboru ani
/// v počítači není.</param>
/// <param name="WithoutLogin">Připojení a tunely, které se odpojí od přístupových údajů a zbyde jim jen jméno účtu, protože by se
/// jinak cizí soubor dostal k uloženému heslu.</param>
/// <param name="Checked">Připojení, která se uloží bez volby neověřovat server, i když ji v souboru nebo dosud měla.</param>
/// <param name="WithoutTunnel">Zdejší připojení, kterým dál bude chybět tunel, i když soubor jeho kopii nese.</param>
public sealed record ImportPreview(
    int Folders, int Logins, int Tunnels, int Keys, int Passwords, int WithoutKey, int WithoutLogin, int Checked, IReadOnlyList<string> WithoutTunnel,
    IReadOnlyDictionary<ImportSkip, int> Skipped);

/// <param name="Kept">Stávající připojení, která zůstala beze změny.</param>
/// <param name="WithoutKey"><inheritdoc cref="ImportPreview" path="/param[@name='WithoutKey']"/></param>
/// <param name="WithoutLogin"><inheritdoc cref="ImportPreview" path="/param[@name='WithoutLogin']"/></param>
/// <param name="Checked"><inheritdoc cref="ImportPreview" path="/param[@name='Checked']"/></param>
/// <param name="WithoutTunnel"><inheritdoc cref="ImportPreview" path="/param[@name='WithoutTunnel']"/></param>
/// <param name="Failures">Co se nepodařilo uložit a proč.</param>
public sealed record ImportResult(
    int Added, int Overwritten, int Kept, int Folders, int Logins, int Tunnels, int Keys, int Passwords, int WithoutKey, int WithoutLogin, int Checked,
    IReadOnlyList<string> WithoutTunnel, IReadOnlyList<string> Failures);

/// <summary>Přečtený a ověřený export a co by se z něj uložilo. Dokud se nezavolá <see cref="Apply"/>, nic se nemění.
/// Patří vláknu rozhraní stejně jako úložiště.</summary>
public sealed class ImportPlan
{
    private readonly ExportContent _content;
    /// <summary>Číslo klíče v souboru a klíč, který prošel kontrolou.</summary>
    private readonly IReadOnlyList<(Guid Id, StoredSshKey Key)> _keys;
    private readonly Library _library;
    /// <summary>Tunely, které mají jiné číslo než v souboru: původní a nové.</summary>
    private readonly Dictionary<Guid, Guid> _renumbered;

    internal ImportPlan(ExportContent content, IReadOnlyList<(Guid, StoredSshKey)> keys, Library library)
    {
        _renumbered = RenumberedTunnels(content, library);
        content = content.Renumbered(_renumbered);
        (_content, _keys, _library) = (content, keys, library);
        New = [.. content.Profiles.Where(profile => library.Profiles.Find(profile.Id) is null && !library.Profiles.IsUnreadable(profile.Id) && !IsClash(profile))];
        Existing = [.. content.Profiles.Where(profile => library.Profiles.Find(profile.Id) is not null)];
    }

    /// <summary>Tunely, které by zdejším připojením bez ptaní vrátily cestu, a jejich nová čísla. Smazaný tunel mají jeho připojení
    /// v sobě dál a zastaví se na něm; cizí soubor by jim pod jeho číslem podstrčil jiný server. Vrátit ho smí, jen když všechna ta
    /// připojení sám nese se stejným serverem a tunelem, tedy ze zálohy. Nové číslo vyjde pokaždé stejné, takže další import tunel
    /// najde, i když na ten smazaný už nic neukazuje.</summary>
    private static Dictionary<Guid, Guid> RenumberedTunnels(ExportContent content, Library library)
    {
        Dictionary<Guid, Guid> renumbered = [];
        HashSet<Guid> taken = [.. content.ProfileIds, .. content.LoginIds, .. content.TunnelIds];
        foreach (var tunnel in content.Tunnels.Where(tunnel => library.Tunnels.Find(tunnel.Id) is null))
        {
            var copy = tunnel;
            do copy = copy with { Id = copy.CopyId }; while (taken.Contains(copy.Id));
            List<ConnectionProfile> Waiting(Guid id) => [.. library.Profiles.Profiles.Where(here => here.TunnelId == id)];
            var waiting = Waiting(tunnel.Id);
            var isRenumbered = waiting.Count == 0
                ? library.Tunnels.Find(copy.Id) is not null || Waiting(copy.Id).Count > 0
                : waiting.Exists(here => here.EmbeddedTunnelServer != tunnel.Server && !content.Profiles.Any(profile => profile.Id == here.Id && profile.LeadsLike(here)));
            if (!isRenumbered) continue;
            renumbered[tunnel.Id] = copy.Id;
            taken.Add(copy.Id);
        }
        return renumbered;
    }

    /// <summary>Zdejší připojení, která se na svůj tunel pod novým číslem sama nenapojí.</summary>
    /// <param name="saved">Nové tunely, které tu ještě nejsou.</param>
    private IEnumerable<ConnectionProfile> WithoutTunnel(HashSet<Guid> saved) => _library.Profiles.Profiles.Where(profile =>
        profile.SshTunnel is { } tunnel && _renumbered.TryGetValue(tunnel, out var copy) && (saved.Contains(copy) || _library.Tunnels.Find(copy) is not null));

    /// <param name="check">Stejná kontrola jako při ručním importu klíče; null klíč odmítne. Volá se mimo vlákno rozhraní.</param>
    /// <exception cref="ExportException"/>
    /// <exception cref="OperationCanceledException"/>
    public static async Task<ImportPlan> OpenAsync(
        ExportFile file, string password, Func<ExportedKey, StoredSshKey?> check, Library library, CancellationToken cancellation = default)
    {
        var (content, keys) = await Task.Run(() =>
        {
            var data = file.Decrypt(password);
            ExportContent content;
            try { content = ExportContent.Read(data); }
            finally { CryptographicOperations.ZeroMemory(data); }
            List<(Guid, StoredSshKey)> keys = [];
            foreach (var key in content.Keys)
            {
                cancellation.ThrowIfCancellationRequested();
                if (check(key) is { } checkedKey) keys.Add((key.Id, checkedKey));
                CryptographicOperations.ZeroMemory(key.File);
            }
            return (content, keys);
        }, cancellation);
        return new(content, keys, library);
    }

    // Číslo, které tu patří položce jiného druhu. S oběma by nešel přečíst export z tohohle počítače.
    private bool IsClash(ConnectionProfile profile) => _library.Logins.Find(profile.Id) is not null || _library.Tunnels.Find(profile.Id) is not null;
    private bool IsClash(SharedLogin login) => _library.Profiles.Find(login.Id) is not null || _library.Tunnels.Find(login.Id) is not null;
    private bool IsClash(SshTunnel tunnel) => _library.Profiles.Find(tunnel.Id) is not null || _library.Logins.Find(tunnel.Id) is not null;

    /// <summary>Připojení, která tu ještě nejsou.</summary>
    public IReadOnlyList<ConnectionProfile> New { get; }
    /// <summary>Připojení se stejným číslem, jaké už tu je; v podobě ze souboru.</summary>
    public IReadOnlyList<ConnectionProfile> Existing { get; }

    /// <summary>Co by se při dané volbě uložilo. Položky, které tu nejdou přečíst, v tom nejsou.</summary>
    private sealed record Choice(
        IReadOnlyList<ConnectionProfile> Profiles, IReadOnlyList<Folder> Folders, IReadOnlyList<SharedLogin> Logins, IReadOnlyList<SshTunnel> Tunnels, int Unreadable);

    private Choice Choose(bool overwrite)
    {
        IReadOnlyList<ConnectionProfile> profiles = overwrite ? [.. New, .. Existing] : New;
        var unreadable = _content.Profiles.Count(profile => _library.Profiles.IsUnreadable(profile.Id));
        IReadOnlyList<T> Readable<T>(IEnumerable<T> items, RecordStore<T> store, Func<T, Guid> id) where T : class
        {
            List<T> chosen = [.. items], readable = [.. chosen.Where(item => !store.IsUnreadable(id(item)))];
            unreadable += chosen.Count - readable.Count;
            return readable;
        }

        var usedTunnels = profiles.Select(profile => profile.SshTunnel).ToHashSet();
        var tunnels = Readable(_content.Tunnels.Where(tunnel => _library.Tunnels.Find(tunnel.Id) is null ? !IsClash(tunnel) : overwrite && usedTunnels.Contains(tunnel.Id)), _library.Tunnels, tunnel => tunnel.Id);
        var usedLogins = profiles.Select(profile => profile.Login).Concat(tunnels.Select(tunnel => tunnel.Login)).ToHashSet();
        var logins = Readable(_content.Logins.Where(login => _library.Logins.Find(login.Id) is null ? !IsClash(login) : overwrite && usedLogins.Contains(login.Id)), _library.Logins, login => login.Id);

        // Složky: použité, nové prázdné a ke všem jejich nadřazené.
        var folders = _content.Folders.ToDictionary(folder => folder.Id);
        HashSet<Guid> WithAbove(IEnumerable<Guid> start)
        {
            HashSet<Guid> all = [];
            foreach (var id in start)
                for (Guid? next = id; next is { } known && all.Add(known); next = folders.GetValueOrDefault(known)?.Parent) { }
            return all;
        }
        var used = WithAbove(profiles.Select(profile => profile.Folder).OfType<Guid>());
        var usedInFile = WithAbove(_content.UsedFolders);
        var isNew = _content.Folders.Where(folder => _library.Folders.Find(folder.Id) is null).Select(folder => folder.Id).ToHashSet();
        var wanted = WithAbove(used.Concat(isNew.Where(id => !usedInFile.Contains(id))));
        var chosen = Readable(_content.Folders.Where(folder => isNew.Contains(folder.Id) ? wanted.Contains(folder.Id) : overwrite && used.Contains(folder.Id)), _library.Folders, folder => folder.Id);
        return new(profiles, chosen, logins, tunnels, unreadable);
    }

    // Cizí soubor se nesmí dostat k uloženému heslu

    /// <summary>Zdejší údaje, ke kterým soubor zná jméno i heslo, takže se z něj na ně smí napojit cokoli.</summary>
    private HashSet<Guid> KnownLogins() =>
        [.. _content.Logins.Where(login => PasswordFor(login) is { } password && _library.Logins.Find(login.Id) is { } here
            && TextRules.IsSameAccount(here.Username, login.Username) && LocalPassword(here) == password).Select(login => login.Id)];

    /// <summary>Jestli po uložení budou v údajích jen věci ze souboru: jsou nové, nebo se jim přepíše i heslo.</summary>
    private bool BecomesForeign(SharedLogin login) => _library.Logins.Find(login.Id) is null || PasswordFor(login) is not null;

    private string? LocalPassword(SharedLogin login)
    {
        try { return _library.Logins.Password(login); } catch (SecretStoreException) { return null; }
    }

    /// <summary>Heslo k údajům ze souboru, pokud ho nese a patří jejich účtu.</summary>
    private string? PasswordFor(SharedLogin login) => _content.Passwords.FirstOrDefault(password => password.Owner == login.Id && Fits(password, login))?.Password;

    /// <summary>Připojení a tunely, které stejné přístupové údaje posílají témuž serveru a stejnou cestou už teď. Zjišťuje se dřív,
    /// než se začne přepisovat.</summary>
    private HashSet<Guid> AlreadyLinked(Choice choice)
    {
        var imported = choice.Tunnels.ToDictionary(tunnel => tunnel.Id, tunnel => tunnel.Server);
        string? ServerNow(Guid? tunnel) => tunnel is { } id ? _library.Tunnels.Find(id)?.Server : null;
        // Tunel, který tu chybí a soubor ho nese, je nová cesta stejně jako ten, který soubor vede jinam.
        string? ServerThen(Guid? tunnel) => tunnel is { } id && imported.TryGetValue(id, out var server) ? server : ServerNow(tunnel);
        return
        [
            .. choice.Profiles.Where(profile => profile.Login is not null && _library.Profiles.Find(profile.Id) is { } here && here.Login == profile.Login && here.LeadsLike(profile)
                && (here.EmbeddedTunnelServer ?? ServerNow(here.TunnelId)) == (profile.EmbeddedTunnelServer ?? ServerThen(profile.TunnelId))).Select(profile => profile.Id),
            .. choice.Tunnels.Where(tunnel => tunnel.Login is not null && _library.Tunnels.Find(tunnel.Id) is { } here && here.Login == tunnel.Login && here.Server == tunnel.Server)
                .Select(tunnel => tunnel.Id),
        ];
    }

    /// <summary>Položka smí na přístupové údaje ukazovat, když jsou bezpečné, nebo když je stejně používá už teď.</summary>
    private static bool KeepsLogin(Guid id, Guid? login, HashSet<Guid> safe, HashSet<Guid> linked) => login is not { } known || safe.Contains(known) || linked.Contains(id);

    /// <summary>Jestli se připojení uloží s volbou neověřovat server a jestli o ni tím přijde. Ze souboru se nebere nikdy: zůstane,
    /// jen když ji má zdejší připojení na stejném serveru.</summary>
    private (bool Skips, bool IsLost) ServerCheck(ConnectionProfile profile)
    {
        var here = _library.Profiles.Find(profile.Id);
        var skips = here is { SkipsServerCheck: true } && here.Kind == profile.Kind && here.Server == profile.Server;
        return (skips, !skips && (profile.SkipsServerCheck || here is { SkipsServerCheck: true }));
    }

    /// <param name="overwrite">Přepsat stávající připojení, jejich složky, přístupové údaje a tunely.</param>
    /// <exception cref="SecretStoreException">Klíče v tomto počítači nejdou přečíst.</exception>
    public ImportPreview Preview(bool overwrite)
    {
        var known = _library.Keys.List();
        var choice = Choose(overwrite);
        HashSet<Guid> usable = [.. Usable(known), .. _keys.Select(key => key.Id)];
        var publicKeys = known.Select(key => Convert.ToBase64String(key.PublicKey)).ToHashSet();
        HashSet<Guid> safe = [.. KnownLogins(), .. choice.Logins.Where(BecomesForeign).Select(login => login.Id)];
        var linked = AlreadyLinked(choice);
        var skipped = new Dictionary<ImportSkip, int>(_content.Skipped);
        void Skip(ImportSkip reason, int count) { if (count > 0) skipped[reason] = skipped.GetValueOrDefault(reason) + count; }

        Skip(ImportSkip.UnreadableHere, choice.Unreadable);
        Skip(ImportSkip.Invalid, _content.Profiles.Count(IsClash) + _content.Logins.Count(IsClash) + _content.Tunnels.Count(IsClash));
        Skip(ImportSkip.Key, _content.Keys.Count - _keys.Count);
        var profiles = choice.Profiles.ToDictionary(profile => profile.Id);
        var logins = choice.Logins.ToDictionary(login => login.Id);
        var tunnels = choice.Tunnels.Select(tunnel => tunnel.Id).ToHashSet();
        var passwords = 0;
        foreach (var password in _content.Passwords)
        {
            var isSaved = password.Kind == ExportedPasswordKind.Login
                ? logins.TryGetValue(password.Owner, out var login) && Fits(password, login)
                : profiles.TryGetValue(password.Owner, out var target) && Fits(password, target);
            if (isSaved)
            {
                passwords++;
                continue;
            }
            // K položce, která se neukládá, je důvod už jinde, nebo ji uživatel sám nechal být.
            if (IsKept(password)) continue;
            Skip(password.Kind switch
            {
                null => ImportSkip.UnknownKind,
                ExportedPasswordKind.Ssh when tunnels.Contains(password.Owner)
                    || profiles.GetValueOrDefault(password.Owner) is { Kind: ProfileKind.MacScreenSharing, UsesTunnel: true } => ImportSkip.TunnelPassword,
                _ when TextRules.IsTooLong(password.Password) => ImportSkip.LongPassword,
                _ => ImportSkip.ForeignPassword,
            }, 1);
        }
        bool IsKept(ExportedPassword password) => password.Kind == ExportedPasswordKind.Login
            ? !logins.ContainsKey(password.Owner) && _content.LoginIds.Contains(password.Owner)
            : !profiles.ContainsKey(password.Owner) && _content.ProfileIds.Contains(password.Owner)
                || password.Kind != ExportedPasswordKind.ScreenSharing && !tunnels.Contains(password.Owner) && _content.TunnelIds.Contains(password.Owner)
                || password.Kind is null && !logins.ContainsKey(password.Owner) && _content.LoginIds.Contains(password.Owner);

        var usedKeys = choice.Profiles.Select(profile => profile.ImportedKey).Concat(choice.Logins.Select(login => login.ImportedKey)).Concat(choice.Tunnels.Select(tunnel => tunnel.ImportedKey));
        return new(
            choice.Folders.Count, choice.Logins.Count, choice.Tunnels.Count,
            _keys.Count(key => publicKeys.Add(Convert.ToBase64String(key.Key.Info.PublicKey))),
            passwords,
            usedKeys.Count(key => key is { } id && !usable.Contains(id)),
            choice.Profiles.Count(profile => !KeepsLogin(profile.Id, profile.Login, safe, linked)) + choice.Tunnels.Count(tunnel => !KeepsLogin(tunnel.Id, tunnel.Login, safe, linked)),
            choice.Profiles.Count(profile => ServerCheck(profile).IsLost),
            [.. WithoutTunnel(tunnels).Where(profile => !profiles.ContainsKey(profile.Id)).Select(profile => profile.DisplayName)],
            skipped);
    }

    /// <summary>Uloží klíče, přístupové údaje, tunely, složky, připojení a nakonec hesla. Co nejde uložit, zapíše do výsledku
    /// a pokračuje.</summary>
    /// <inheritdoc cref="Preview"/>
    public ImportResult Apply(bool overwrite)
    {
        List<string> failures = [];
        bool Try(string what, Action save)
        {
            try { save(); return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecretStoreException or NewerProfileException)
            {
                failures.Add($"{what}: {error.Message}");
                return false;
            }
        }

        // Podle čeho se rozhoduje, je potřeba zjistit dřív, než se začne přepisovat.
        var choice = Choose(overwrite);
        var safe = KnownLogins();
        var linked = AlreadyLinked(choice);

        List<SshKeyInfo> known = [.. _library.Keys.List()];
        // Klíč ze souboru a klíč v počítači, který ho zastoupí.
        var keyIds = Usable(known).ToDictionary(id => id);
        var savedKeys = 0;
        foreach (var (id, key) in _keys)
        {
            if (known.Find(other => other.PublicKey.AsSpan().SequenceEqual(key.Info.PublicKey)) is { } same)
            {
                keyIds[id] = same.Id;
                continue;
            }
            // Jiný klíč se stejným číslem se nesmí přepsat, ani když ten zdejší nejde přečíst.
            var isTaken = IsTaken(id);
            // Kdyby se uložení nepovedlo, připojení by jinak dostalo ten zdejší.
            if (isTaken) keyIds.Remove(id);
            var saved = key with { Info = key.Info with { Id = isTaken ? Guid.NewGuid() : id } };
            if (!Try($"Klíč {key.Info.Name}", () => _library.Keys.Save(saved))) continue;
            known.Add(saved.Info);
            keyIds[id] = saved.Info.Id;
            savedKeys++;
        }
        int withoutKey = 0, withoutLogin = 0;
        // Null znamená, že klíč chybí a zbývá heslo.
        SshLoginMethod? Redirected(SshLoginMethod login) => login is not SshLoginMethod.ImportedKey(var id) ? login : keyIds.TryGetValue(id, out var usable) ? new SshLoginMethod.ImportedKey(usable) : null;

        Dictionary<Guid, SharedLogin> logins = [];
        _library.Logins.Together(() =>
        {
            foreach (var original in choice.Logins)
            {
                var method = Redirected(original.SshLogin);
                var login = method is SshLoginMethod.ImportedKey or null ? original with { SshLogin = method ?? new SshLoginMethod.Password() } : original;
                var becomesForeign = BecomesForeign(login);
                if (!Try($"Přístupové údaje {login.Name}", () => _library.Logins.Restore(login, PasswordFor(login)))) continue;
                logins[login.Id] = login;
                if (becomesForeign) safe.Add(login.Id);
                if (method is null) withoutKey++;
            }
        });

        var savedTunnels = 0;
        _library.Tunnels.Together(() =>
        {
            foreach (var original in choice.Tunnels)
            {
                var method = Redirected(original.SshLogin);
                var tunnel = method is SshLoginMethod.ImportedKey or null ? original with { SshLogin = method ?? new SshLoginMethod.Password() } : original;
                var keepsLogin = KeepsLogin(tunnel.Id, tunnel.Login, safe, linked);
                if (!keepsLogin) tunnel = tunnel with { Login = null };
                if (!Try($"SSH tunel {tunnel.Name}", () => _library.Tunnels.Save(tunnel))) continue;
                savedTunnels++;
                if (!keepsLogin) withoutLogin++;
                if (method is null) withoutKey++;
            }
        });

        var savedFolders = 0;
        _library.Folders.Together(() =>
        {
            foreach (var folder in choice.Folders)
                if (Try($"Složka {folder.Name}", () => _library.Folders.Restore(folder))) savedFolders++;
        });

        int added = 0, overwritten = 0, savedPasswords = 0, checkedAgain = 0;
        Dictionary<Guid, ConnectionProfile> imported = [];
        _library.Profiles.Together(() =>
        {
            foreach (var original in choice.Profiles)
            {
                var method = Redirected(original.SshLogin);
                var profile = method is SshLoginMethod.ImportedKey or null ? original with { SshLogin = method ?? new SshLoginMethod.Password() } : original;
                var keepsLogin = KeepsLogin(profile.Id, profile.Login, safe, linked);
                if (!keepsLogin) profile = profile with { Login = null };
                (var skipsCheck, var losesSkip) = ServerCheck(original);
                profile = profile with { SkipsServerCheck = skipsCheck };
                var isNew = _library.Profiles.Find(profile.Id) is null;
                if (!Try($"Připojení {profile.DisplayName}", () => _library.Profiles.Save(profile))) continue;
                // Účet mohl při uložení přijít z přístupových údajů.
                imported[profile.Id] = _library.Profiles.Find(profile.Id)!;
                if (isNew) added++; else overwritten++;
                if (losesSkip) checkedAgain++;
                if (!keepsLogin) withoutLogin++;
                if (method is null) withoutKey++;
            }
            foreach (var password in _content.Passwords)
            {
                if (password.Kind == ExportedPasswordKind.Login)
                {
                    if (logins.TryGetValue(password.Owner, out var login) && Fits(password, login)
                        && Try($"Heslo k {login.Name}", () => _library.Secrets.Save(login.Id, new(login.Username, password.Password, ""), SecretKind.Login))) savedPasswords++;
                }
                else if (imported.TryGetValue(password.Owner, out var profile) && Fits(password, profile)
                    && Try($"Heslo k {profile.DisplayName}", () => _library.Secrets.Save(profile.Id, new(profile.Username.Length == 0 ? password.Username : profile.Username, password.Password, password.Server))))
                {
                    savedPasswords++;
                }
            }
        });
        return new(added, overwritten, overwrite ? 0 : Existing.Count, savedFolders, logins.Count, savedTunnels, savedKeys, savedPasswords, withoutKey, withoutLogin, checkedAgain,
            [.. WithoutTunnel([]).Select(profile => profile.DisplayName)], failures);
    }

    /// <summary>Klíče v počítači, na které smí připojení ze souboru ukazovat svým číslem. Když soubor pod tím číslem uvádí jiný
    /// klíč a ten neprošel kontrolou, nesmí ho zdejší zastoupit.</summary>
    private IEnumerable<Guid> Usable(IEnumerable<SshKeyInfo> known)
    {
        var accepted = _keys.Select(key => key.Id).ToHashSet();
        return known.Where(key => accepted.Contains(key.Id) || !_content.StatedKeys.TryGetValue(key.Id, out var stated) || key.PublicKey.AsSpan().SequenceEqual(stated))
            .Select(key => key.Id);
    }

    /// <summary>Správce přihlašovacích údajů má u každého připojení jedno heslo, a to k serveru, ne k tunelu.</summary>
    private static bool Fits(ExportedPassword password, ConnectionProfile profile) =>
        password.Kind == (profile.Kind == ProfileKind.Ssh ? ExportedPasswordKind.Ssh : ExportedPasswordKind.ScreenSharing) && IsUsable(password)
        && profile.Accepts(password.Server, password.Username);

    private static bool Fits(ExportedPassword password, SharedLogin login) =>
        password.Kind == ExportedPasswordKind.Login && IsUsable(password) && password.Server.Length == 0 && TextRules.IsSameAccount(password.Username, login.Username);

    private static bool IsUsable(ExportedPassword password) =>
        password.Password.Length > 0 && !TextRules.IsTooLong(password.Password) && password.Username.Length > 0 && TextRules.IsAccount(password.Username);

    private bool IsTaken(Guid id)
    {
        try { return _library.Keys.Load(id) is not null; }
        catch (SecretStoreException) { return true; }
    }
}
