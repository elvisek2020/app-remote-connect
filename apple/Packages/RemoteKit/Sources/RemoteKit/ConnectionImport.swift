import Foundation

/// Proč se něco ze souboru neuloží, i když je zbytek v pořádku.
public enum ImportSkip: Sendable, CaseIterable {
    case newerVersion
    /// Druh připojení nebo hesla, který tahle verze nezná.
    case unknownKind
    /// Údaje mimo meze: řídicí znaky v adrese, chybějící účet, moc dlouhý název.
    case invalid
    /// Stejná položka tu je v souboru, který nejde přečíst, a ten se nesmí přepsat.
    case unreadableHere
    /// Klíč neprošel stejnou kontrolou jako při ručním importu, nebo neodpovídá svému veřejnému klíči.
    case key
    /// Heslo patří jinému serveru nebo účtu, než na jaký připojení ukazuje.
    case foreignPassword
    case longPassword
}

/// Co by se při dané volbě uložilo.
public struct ImportPreview: Sendable {
    public var newProfiles: [ConnectionProfile]
    /// Připojení, která tu už jsou, v podobě ze souboru.
    public var existingProfiles: [ConnectionProfile]
    public var folderCount: Int
    public var loginCount: Int
    public var tunnelCount: Int
    /// Klíče, které v zařízení ještě nejsou.
    public var keyCount: Int
    public var passwordCount: Int
    /// Položky, které se přepnou na heslo, protože jejich klíč v souboru ani v zařízení není.
    public var withoutKeyCount: Int
    /// Připojení a tunely, které se nesmí napojit na zdejší přístupové údaje a zůstane jim jen jméno.
    public var withoutLoginCount: Int
    /// Připojení, kterým se nepřevezme volba neověřovat server.
    public var checkedAgainCount: Int
    /// Zdejší připojení, kterým dál bude chybět tunel, i když soubor jeho kopii nese.
    public var withoutTunnel: [String]
    public var skipped: [ImportSkip: Int]
}

public struct ImportResult: Sendable, Equatable {
    public var added = 0
    public var overwritten = 0
    /// Stávající připojení, která zůstala beze změny.
    public var kept = 0
    public var folders = 0
    public var logins = 0
    public var tunnels = 0
    public var keys = 0
    public var passwords = 0
    public var withoutKey = 0
    public var withoutLogin = 0
    /// Připojení, kterým se nepřevzala volba neověřovat server.
    public var checkedAgain = 0
    /// Zdejší připojení, kterým pořád chybí tunel. Ten ze souboru je tu jako nový a uživatel ho v nich musí vybrat.
    public var withoutTunnel: [String] = []
    /// Co se uložit nepodařilo a proč, pro uživatele.
    public var failures: [String] = []
}

/// Rozšifrovaný a zkontrolovaný export. Obsah je cizí, i když heslo sedí. Dokud se nezavolá `apply`, nic se neukládá.
public struct ConnectionImport: Sendable, Redacted {
    /// Víc položek nikdo nemá a jejich ukládání by aplikaci zastavilo.
    static let mostItems = 2000, mostShared = 500, mostKeys = 200
    private static let longestName = 500
    /// Hesla i hesla ke klíči, v bajtech UTF-8.
    private static let longestPassword = 4096

    let folders: [ConnectionFolder]
    private(set) var profiles: [ConnectionProfile]
    let logins: [AccessLogin]
    /// I ty, které vznikly převodem ze starších připojení.
    private(set) var tunnels: [SavedTunnel]
    private(set) var credentials: [ArchivedCredentials]
    /// Klíče, které prošly kontrolou, pod `id` ze souboru.
    let keys: [ImportedSSHKey]
    private let skipped: [ImportSkip: Int]
    /// Veřejné klíče, jak je soubor uvádí, i u klíčů, které neprošly.
    private let statedKeys: [UUID: Data]
    /// Všechno v souboru, čemu může patřit heslo, i s tím, co se přeskočilo.
    private var owners: Set<UUID>
    /// Složky, které v souboru používá nějaké připojení, i kdyby se přeskočilo, a jejich nadřazené.
    private let usedFolders: Set<UUID>
    /// Tunely, které soubor sám nemá. Stávající položku nikdy nepřepíšou.
    private let convertedTunnels: Set<UUID>
    /// Připojení, která v souboru server neověřují. V `profiles` už tu volbu nemají.
    private let unchecked: Set<UUID>
    /// Tunely, které mají jiné číslo než v souboru: původní a nové.
    private var renumberedTunnels: [UUID: UUID] = [:]

    // MARK: - Čtení

    /// Rozšifruje soubor a zkontroluje celý obsah. Trvá znatelnou chvíli a běží mimo hlavní vlákno; jde zrušit.
    @concurrent
    public static func open(_ file: Data, password: String) async throws(ArchiveError) -> ConnectionImport {
        var content = try await ArchiveFile(file).decrypt(password: password)
        defer { content.resetBytes(in: 0..<content.count) }
        return try await ConnectionImport(content: content)
    }

    private struct Content: Decodable {
        var folders: [Entry<ConnectionFolder>]
        var profiles: [Entry<ConnectionProfile>]
        var credentials: [ArchivedCredentials]
        /// Starší soubory je nemají.
        var logins: [Entry<AccessLogin>]?
        var tunnels: [Entry<SavedTunnel>]?
        var keys: [ArchivedKey]
    }

    /// Položka, které tahle verze nemusí rozumět. Co má být známé a nejde přečíst, znamená odmítnutí celého souboru.
    private struct Entry<Item: StoredItem>: Decodable {
        enum Key: CodingKey { case schema, id, kind, folder, tunnel, sshTunnel, url }
        var id: UUID?
        var folder: UUID?
        var item: Item?
        var oldTunnel: SavedTunnel?
        var skip = ImportSkip.newerVersion

        init(from decoder: any Decoder) throws {
            let fields = try decoder.container(keyedBy: Key.self)
            folder = try? fields.decode(UUID.self, forKey: .folder)
            let schema = try fields.decode(Int.self, forKey: .schema)
            if schema > Item.currentSchema {
                // Novější verze může mít číslo v jiném tvaru, ale pořád ho mít musí.
                guard fields.contains(.id) else { throw ArchiveError.unreadable }
                id = try? fields.decode(UUID.self, forKey: .id)
                return
            }
            guard schema >= 1 else { throw ArchiveError.unreadable }
            id = try fields.decode(UUID.self, forKey: .id)
            if Item.self == ConnectionProfile.self {
                guard let kind = ConnectionProfile.Kind(rawValue: try fields.decode(String.self, forKey: .kind)) else {
                    skip = .unknownKind
                    return
                }
                // Jeden špatný odkaz nesmí znemožnit otevřít zbytek.
                if kind == .web, WebLink(try fields.decode(String.self, forKey: .url).trimmed) == nil {
                    skip = .invalid
                    return
                }
            }
            let item = try Item(from: decoder)
            self.item = item
            if let profile = item as? ConnectionProfile, profile.kind == .macScreenSharing, try fields.decodeIfPresent(UUID.self, forKey: .sshTunnel) == nil {
                oldTunnel = try fields.decodeIfPresent(OldTunnel.self, forKey: .tunnel)?.saved(for: profile.host)
            }
        }
    }

    init(content data: Data) async throws(ArchiveError) {
        guard let schema = try? JSONDecoder().decode(SchemaHeader.self, from: data).schema, schema >= 1 else { throw .unreadable }
        if schema > 1 { throw .newer }
        // Bez příčiny: její text by mohl nést kus obsahu.
        let decoder = JSONDecoder()
        decoder.userInfo[.isImport] = true
        guard let content = try? decoder.decode(Content.self, from: data) else { throw .unreadable }
        let logins = content.logins ?? [], tunnels = content.tunnels ?? []
        guard content.profiles.count <= Self.mostItems, content.folders.count <= Self.mostItems, content.keys.count <= Self.mostKeys,
              logins.count <= Self.mostShared, tunnels.count <= Self.mostShared, content.credentials.count <= 2 * (Self.mostItems + Self.mostShared),
              Self.areUnique(content.profiles.compactMap(\.id)), Self.areUnique(content.folders.compactMap(\.id)), Self.areUnique(content.keys.map(\.id)),
              Self.areUnique(logins.compactMap(\.id)), Self.areUnique(tunnels.compactMap(\.id)),
              Self.areUnique(content.credentials.filter { SecretKind(rawValue: $0.kind) != nil }.map { "\($0.profile)/\($0.kind)" })
        else { throw .unreadable }

        var skipped: [ImportSkip: Int] = [:]
        func keep<Item>(_ entry: Entry<Item>, _ check: (Item) -> Item?) -> Item? {
            // Bez svého tunelu by se připojení nepřipojilo a uživatel by nevěděl proč.
            if let item = entry.item, let checked = check(item), entry.oldTunnel.map({ Self.checked($0) != nil }) ?? true { return checked }
            skipped[entry.item == nil ? entry.skip : .invalid, default: 0] += 1
            return nil
        }
        folders = content.folders.compactMap { keep($0, Self.checked) }
        let profiles = content.profiles.compactMap { keep($0, Self.checked) }
        unchecked = Set(profiles.filter(\.skipsServerCheck).map(\.id))
        self.profiles = profiles.map {
            var profile = $0
            profile.skipsServerCheck = false
            return profile
        }
        self.logins = logins.compactMap { keep($0, Self.checked) }
        var known = tunnels.compactMap { keep($0, Self.checked) }

        // Starší připojení mají tunel v sobě a jeho heslo u sebe.
        let stated = Set(tunnels.compactMap(\.id))
        var converted: Set<UUID> = [], tunnelOf: [UUID: UUID] = [:]
        for entry in content.profiles {
            guard let tunnel = entry.oldTunnel.flatMap(Self.checked), let id = entry.id, !stated.contains(tunnel.id) else { continue }
            tunnelOf[id] = tunnel.id
            if converted.insert(tunnel.id).inserted { known.append(tunnel) }
        }
        // Hesla se ukládají podle čísla, takže dvě různé věci se stejným by si je přepisovaly.
        let owners = content.profiles.compactMap(\.id) + logins.compactMap(\.id) + tunnels.compactMap(\.id) + converted
        guard Self.areUnique(owners) else { throw .unreadable }
        self.owners = Set(owners)
        convertedTunnels = converted
        self.tunnels = known
        var taken = Set(content.credentials.filter { $0.kind == SecretKind.ssh.rawValue }.map(\.profile))
        credentials = content.credentials.compactMap { item in
            guard item.kind == SecretKind.ssh.rawValue, let tunnel = tunnelOf[item.profile] else { return item }
            var item = item
            item.profile = tunnel
            return taken.insert(tunnel).inserted ? item : nil
        }
        usedFolders = Self.withParents(Set(content.profiles.compactMap(\.folder)), folders)
        statedKeys = Dictionary(uniqueKeysWithValues: content.keys.map { ($0.id, $0.publicKey) })
        var keys: [ImportedSSHKey] = []
        for key in content.keys {
            if Task.isCancelled { throw .cancelled }
            if let checked = await Self.checked(key) { keys.append(checked) } else { skipped[.key, default: 0] += 1 }
        }
        self.keys = keys
        self.skipped = skipped
    }

    /// Složky i se všemi nadřazenými, o kterých soubor ví.
    private static func withParents(_ ids: Set<UUID>, _ folders: [ConnectionFolder]) -> Set<UUID> {
        let parents = Dictionary(uniqueKeysWithValues: folders.map { ($0.id, $0.parent) })
        var all = ids, new = ids
        while !new.isEmpty {
            new = Set(new.compactMap { parents[$0] ?? nil }).subtracting(all)
            all.formUnion(new)
        }
        return all
    }

    private static func areUnique<ID: Hashable>(_ ids: [ID]) -> Bool { Set(ids).count == ids.count }

    /// Název se jen ukazuje, takže stačí, aby nerozhodil řádky a nic nepředstíral.
    static func plain(_ name: String) -> String {
        String(String.UnicodeScalarView(name.unicodeScalars.map { isDeceptive($0) ? " " : $0 })).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Aplikace pro Windows nepustí z cizího souboru ani neviditelné značky směru, takže tahle taky ne.
    private static func isDeceptive(_ scalar: Unicode.Scalar) -> Bool { scalar.isDeceptive || scalar == "\u{200E}" || scalar == "\u{200F}" }

    /// Účet, ikona, barva a klávesnice; délku hlídá i `isWellFormed`, ale účet přichází také zvlášť u hesla.
    static func isPlain(_ text: String, upTo length: Int) -> Bool { text.isPlain(upTo: length) && !text.unicodeScalars.contains(where: isDeceptive) }

    static func isAccount(_ name: String) -> Bool { isPlain(name, upTo: 256) }

    private static func checked(_ folder: ConnectionFolder) -> ConnectionFolder? {
        var folder = folder
        folder.name = plain(folder.name)
        return folder.isWellFormed && [folder.icon, folder.color].allSatisfy { isPlain($0, upTo: 64) } ? folder : nil
    }

    static func checked(_ profile: ConnectionProfile) -> ConnectionProfile? {
        var profile = profile.trimmed()
        profile.name = plain(profile.name)
        guard [profile.windowsKeyboard, profile.icon, profile.color].allSatisfy({ isPlain($0 ?? "", upTo: 64) }) else { return nil }
        return profile.isWellFormed && profile.isComplete && profile.host.isHost && isAccount(profile.username) ? profile : nil
    }

    private static func checked(_ login: AccessLogin) -> AccessLogin? {
        var login = login.trimmed()
        login.name = plain(login.name)
        return login.isWellFormed && isAccount(login.username) ? login : nil
    }

    private static func checked(_ tunnel: SavedTunnel) -> SavedTunnel? {
        var tunnel = tunnel.trimmed()
        tunnel.name = plain(tunnel.name)
        return tunnel.isWellFormed && isAccount(tunnel.username) ? tunnel : nil
    }

    private static func checked(_ key: ArchivedKey) async -> ImportedSSHKey? {
        let name = plain(key.name)
        guard name.isPlain(upTo: longestName), (key.passphrase ?? "").utf8.count <= longestPassword, let file = try? SSHKeyFile(key.file) else { return nil }
        if file.isEncrypted, (key.passphrase ?? "").isEmpty {
            // Otevřít ho nejde, takže zbývá porovnat, co je v souboru čitelné.
            return file.locked(id: key.id, name: name, publicKey: key.publicKey)
        }
        guard var opened = try? await file.unlocked(name: name, passphrase: key.passphrase, savesPassphrase: true),
              opened.info.publicKey == key.publicKey else { return nil }
        opened.info.id = key.id
        return opened
    }

    // MARK: - Co se uloží

    /// Položky k uložení podle volby uživatele. V zařízení se zatím nic nezměnilo.
    private struct Selection {
        var profiles: [ConnectionProfile]
        var folders: [ConnectionFolder]
        var logins: [AccessLogin]
        var tunnels: [SavedTunnel]
        /// Kolik položek je tu v souboru, který nejde přečíst.
        var locked = 0
        /// Kolik jich má číslo, které tu patří něčemu jiného druhu.
        var clashing = 0
        /// Přístupové údaje, které v zařízení ještě nejsou.
        var newLogins: Set<UUID>
        /// Připojení a tunely, které na tomtéž serveru používají stejné údaje už teď.
        var alreadyLinked: Set<UUID>
    }

    @MainActor
    private func select(overwriting: Bool, _ target: ConnectionLibrary) -> Selection {
        // Pod stejným číslem by se přepsalo cizí heslo.
        let profiles = self.profiles.filter { target.logins[$0.id] == nil && target.tunnels[$0.id] == nil }
            .filter { !target.profiles.unreadableIDs.contains($0.id) && (overwriting || target.profiles[$0.id] == nil) }
        let knownTunnels = self.tunnels.filter { target.logins[$0.id] == nil && target.profiles[$0.id] == nil }
        let knownLogins = self.logins.filter { target.tunnels[$0.id] == nil && target.profiles[$0.id] == nil }
        let usedTunnels = Set(profiles.compactMap(\.sshTunnel))
        let tunnels = knownTunnels.filter {
            // Tunel, který soubor sám nemá, je potřeba jen k připojení, ze kterého vznikl, a nic zdejšího nepřepíše.
            if convertedTunnels.contains($0.id) { return target.tunnels[$0.id] == nil && usedTunnels.contains($0.id) }
            return target.tunnels[$0.id] == nil || overwriting && usedTunnels.contains($0.id)
        }
        let usedLogins = Set(profiles.compactMap(\.login) + tunnels.compactMap(\.login))
        let logins = knownLogins.filter {
            target.logins[$0.id] == nil || overwriting && usedLogins.contains($0.id)
        }
        // Složka, která tu ještě není, se uloží, když ji něco z ukládaného používá, nebo když je prázdná už v souboru.
        let used = Self.withParents(Set(profiles.compactMap(\.folder)), self.folders)
        let empty = Self.withParents(Set(self.folders.map(\.id).filter { target.folders[$0] == nil && !usedFolders.contains($0) }), self.folders)
        let folders = self.folders.filter {
            target.folders[$0.id] == nil ? used.contains($0.id) || empty.contains($0.id) : overwriting && used.contains($0.id)
        }

        var selection = Selection(
            profiles: profiles, folders: folders.filter { !target.folders.unreadableIDs.contains($0.id) },
            logins: logins.filter { !target.logins.unreadableIDs.contains($0.id) }, tunnels: tunnels.filter { !target.tunnels.unreadableIDs.contains($0.id) },
            newLogins: [], alreadyLinked: []
        )
        selection.locked = self.profiles.count { target.profiles.unreadableIDs.contains($0.id) }
            + folders.count - selection.folders.count + logins.count - selection.logins.count + tunnels.count - selection.tunnels.count
        selection.clashing = self.profiles.count { target.logins[$0.id] != nil || target.tunnels[$0.id] != nil }
            + self.tunnels.count - knownTunnels.count + self.logins.count - knownLogins.count
        selection.newLogins = Set(selection.logins.map(\.id).filter { target.logins[$0] == nil })
        let moved = Set(selection.tunnels.filter { target.tunnels[$0.id]?.server != $0.server }.map(\.id))
        for tunnel in selection.tunnels {
            if let here = target.tunnels[tunnel.id], tunnel.login != nil, here.sharesLogin(with: tunnel) { selection.alreadyLinked.insert(tunnel.id) }
        }
        for profile in profiles {
            // Ke stejnému serveru se nesmí jít ani jinudy.
            if let here = target.profiles[profile.id], profile.login != nil, here.sharesLogin(with: profile), profile.sshTunnel.map({ !moved.contains($0) }) ?? true { selection.alreadyLinked.insert(profile.id) }
        }
        return selection
    }

    /// Totéž, jen tunely, které by zdejším připojením bez ptaní vrátily cestu, mají nová čísla.
    ///
    /// Smazaný tunel mají jeho připojení v sobě dál a zastaví se na něm. Cizí soubor by jim pod jeho číslem podstrčil jiný server.
    /// Vrátit ho smí, jen když všechna ta připojení sám nese se stejným serverem a tunelem, tedy ze zálohy. Nové číslo vyjde
    /// pokaždé stejné, takže další import tunel najde, i když na ten smazaný už nic neukazuje.
    @MainActor
    private func renumbered(for target: ConnectionLibrary) -> ConnectionImport {
        var copy = self
        // Číslo převedeného tunelu říká, kam vede, takže jinam vést nemůže. Pro číslo kopie platí totéž.
        for tunnel in tunnels where target.tunnels[tunnel.id] == nil && !convertedTunnels.contains(tunnel.id) {
            var copied = tunnel
            repeat { copied.id = copied.copyID } while copy.owners.contains(copied.id)
            let waiting = target.users(ofTunnel: tunnel.id), id = copied.id
            let isRenumbered = waiting.isEmpty
                ? target.tunnels[id] != nil || !target.users(ofTunnel: id).isEmpty
                : waiting.contains { here in !profiles.contains { $0.id == here.id && $0.leads(like: here) } }
            guard isRenumbered else { continue }
            for index in copy.tunnels.indices where copy.tunnels[index].id == tunnel.id { copy.tunnels[index].id = id }
            for index in copy.profiles.indices where copy.profiles[index].sshTunnel == tunnel.id { copy.profiles[index].sshTunnel = id }
            for index in copy.credentials.indices where copy.credentials[index].profile == tunnel.id { copy.credentials[index].profile = id }
            copy.owners.remove(tunnel.id)
            copy.owners.insert(id)
            copy.renumberedTunnels[tunnel.id] = id
        }
        return copy
    }

    /// Zdejší připojení, která se na svůj tunel pod novým číslem sama nenapojí.
    /// - Parameter saved: Nové tunely, které tu ještě nejsou.
    @MainActor
    private func withoutTunnel(_ target: ConnectionLibrary, saved: Set<UUID> = []) -> [ConnectionProfile] {
        target.profiles.profiles.filter { profile in
            profile.sshTunnel.flatMap { renumberedTunnels[$0] }.map { saved.contains($0) || target.tunnels[$0] != nil } ?? false
        }
    }

    /// Heslo ze souboru, které patří k přístupovým údajům ze souboru.
    private func password(of login: AccessLogin) -> Credentials? {
        credentials.first { $0.profile == login.id && $0.kind == SecretKind.login.rawValue }.flatMap { Self.accepted($0, for: login)?.credentials }
    }

    /// Jestli soubor zná jméno i heslo údajů, které tu jsou. Jinak by si jejich heslo jen půjčil.
    @MainActor
    private func knows(_ login: AccessLogin, _ target: ConnectionLibrary) -> Bool {
        guard let password = password(of: login)?.password, let here = target.logins[login.id], here.username == login.username,
              let saved = try? target.secrets.credentials(for: here, kind: .login) else { return false }
        return saved.password == password
    }

    /// Odebere odkaz na přístupové údaje, na které se položka napojit nesmí, a nechá jí jméno.
    /// - Returns: Jestli se odebral.
    private func unlink(_ login: inout UUID?, _ username: inout String, _ allowed: Set<UUID>) -> Bool {
        guard let id = login, !allowed.contains(id) else { return false }
        login = nil
        if username.isEmpty { username = logins.first { $0.id == id }?.username ?? "" }
        return true
    }

    /// Neověřovat server soubor nikdy nezapne, ani vlastní záloha. Přepsané připojení si volbu nechá, jen když vede na stejný
    /// server.
    /// - Returns: Jestli o ni přišlo.
    private func checkAgain(_ profile: inout ConnectionProfile, _ old: ConnectionProfile?) -> Bool {
        var skipping = profile
        skipping.skipsServerCheck = true
        profile.skipsServerCheck = old.map(skipping.sharesSkippedCheck) ?? false
        return !profile.skipsServerCheck && (unchecked.contains(profile.id) || old?.skipsServerCheck == true)
    }

    // MARK: - Náhled a uložení

    /// - Parameter overwriting: Přepsat stávající připojení a co k nim patří.
    /// - Throws: Chybu úložiště, když nejde přečíst seznam klíčů.
    @MainActor
    public func preview(overwriting: Bool, into target: ConnectionLibrary) throws -> ImportPreview {
        try renumbered(for: target).numberedPreview(overwriting: overwriting, into: target)
    }

    @MainActor
    private func numberedPreview(overwriting: Bool, into target: ConnectionLibrary) throws -> ImportPreview {
        let known = try target.keys.keys()
        let selection = select(overwriting: overwriting, target)
        var skipped = skipped
        if selection.locked > 0 { skipped[.unreadableHere] = selection.locked }
        if selection.clashing > 0 { skipped[.invalid, default: 0] += selection.clashing }

        let importing = Dictionary(uniqueKeysWithValues: selection.profiles.map { ($0.id, $0 as any SecretOwner) } + selection.logins.map { ($0.id, $0) } + selection.tunnels.map { ($0.id, $0) })
        var passwords = 0
        for item in credentials {
            if let owner = importing[item.profile] ?? tunnelWithoutPassword(item.profile, target), Self.accepted(item, for: owner) != nil {
                passwords += 1
            } else if importing[item.profile] != nil || !owners.contains(item.profile) {
                // U položky, která se neukládá, je důvod už jinde, nebo ji uživatel sám nechal být.
                let reason: ImportSkip = SecretKind(rawValue: item.kind) == nil ? .unknownKind : item.password.utf8.count > Self.longestPassword ? .longPassword : .foreignPassword
                skipped[reason, default: 0] += 1
            }
        }

        // Přepsané údaje budou mít heslo ze souboru, když ho nese.
        let replaced = selection.logins.filter { password(of: $0) != nil }.map(\.id)
        let allowed = selection.newLogins.union(replaced).union(logins.filter { knows($0, target) }.map(\.id))
        func losesLogin(_ id: UUID, _ login: UUID?) -> Bool { login.map { !allowed.contains($0) && !selection.alreadyLinked.contains(id) } ?? false }
        let usable = Set(usable(known) + keys.map(\.info.id))
        func losesKey(_ item: some SSHKeyOwner) -> Bool { item.importedKey.map { !usable.contains($0) } ?? false }
        return ImportPreview(
            newProfiles: selection.profiles.filter { target.profiles[$0.id] == nil },
            existingProfiles: profiles.filter { target.profiles[$0.id] != nil },
            folderCount: selection.folders.count, loginCount: selection.logins.count, tunnelCount: selection.tunnels.count,
            keyCount: Set(keys.map(\.info.publicKey)).subtracting(known.map(\.publicKey)).count,
            passwordCount: passwords,
            withoutKeyCount: selection.profiles.count(where: losesKey) + selection.logins.count(where: losesKey) + selection.tunnels.count(where: losesKey),
            withoutLoginCount: selection.profiles.count { losesLogin($0.id, $0.login) } + selection.tunnels.count { losesLogin($0.id, $0.login) },
            checkedAgainCount: selection.profiles.count { profile in
                var profile = profile
                return checkAgain(&profile, target.profiles[profile.id])
            },
            withoutTunnel: withoutTunnel(target, saved: Set(selection.tunnels.map(\.id))).filter { importing[$0.id] == nil }.map(\.displayName),
            skipped: skipped
        )
    }

    /// Tunel ze staršího připojení, který tu už je, jen nemá heslo.
    @MainActor
    private func tunnelWithoutPassword(_ id: UUID, _ target: ConnectionLibrary) -> SavedTunnel? {
        guard convertedTunnels.contains(id), let tunnel = target.tunnels[id], (try? target.password(of: tunnel)) == .some(nil) else { return nil }
        return tunnel
    }

    /// Uloží klíče, přístupové údaje, tunely, složky, připojení a nakonec hesla. Co nejde uložit, zapíše do výsledku a
    /// pokračuje. Relace přepsaných připojení je potřeba otevřít znovu.
    ///
    /// Co tu ještě není, může už být na iCloudu, a to novější. Proto s tím nové položky při synchronizaci prohrají; přebijí ho
    /// jen ty, u kterých si uživatel zvolil přepsání.
    @MainActor
    public func apply(overwriting: Bool, into target: ConnectionLibrary) -> ImportResult { renumbered(for: target).numberedApply(overwriting: overwriting, into: target) }

    @MainActor
    private func numberedApply(overwriting: Bool, into target: ConnectionLibrary) -> ImportResult {
        var result = ImportResult()
        func attempt(_ what: String, _ work: () throws -> Void) -> Bool {
            do {
                try work()
                return true
            } catch {
                result.failures.append("\(what): \(ConnectionExport.reason(error))")
                return false
            }
        }

        var known: [SSHKeyInfo] = []
        // Bez seznamu nejde poznat klíč, který tu už je, a uložil by se podruhé.
        let canAddKeys = attempt("SSH klíče") { known = try target.keys.keys() }
        /// Klíč ze souboru a klíč v zařízení, který ho zastoupí.
        var usable = Dictionary(uniqueKeysWithValues: usable(known).map { ($0, $0) })
        for var key in keys where canAddKeys {
            let archived = key.info.id
            if let same = known.first(where: { $0.id == archived && $0.publicKey == key.info.publicKey }) ?? known.first(where: { $0.publicKey == key.info.publicKey }) {
                usable[archived] = same.id
                continue
            }
            // Jiný klíč se stejným číslem se nesmí přepsat, ani když ten zdejší nejde přečíst.
            if known.contains(where: { $0.id == archived }) || Self.isTaken(archived, target.keys) {
                key.info.id = UUID()
                usable[archived] = nil
            }
            guard attempt("Klíč \(key.info.name)", { try target.keys.restore(key) }) else { continue }
            known.append(key.info)
            usable[archived] = key.info.id
            result.keys += 1
        }
        /// Přesměruje položku na klíč v zařízení, nebo ji přepne na heslo. - Returns: Jestli o klíč přišla.
        func useKey(_ item: inout some SSHKeyOwner) -> Bool {
            // Když nejde přečíst ani seznam klíčů, nejde říct, že klíč chybí.
            guard let key = item.importedKey, canAddKeys else { return false }
            if let usable = usable[key] {
                item.importedKey = usable
                return false
            }
            item.sshLoginMethod = .password
            return true
        }
        func savePassword(_ credentials: Credentials, _ id: UUID, _ kind: SecretKind, isNew: Bool, _ name: String) {
            if attempt("Heslo k \(name)", {
                if isNew { try target.secrets.restore(credentials, for: id, kind: kind) } else { try target.secrets.save(credentials, for: id, kind: kind) }
            }) { result.passwords += 1 }
        }

        let selection = select(overwriting: overwriting, target)
        var savedLogins: Set<UUID> = []
        target.logins.together {
            for var login in selection.logins {
                let old = target.logins[login.id], losesKey = useKey(&login)
                login.unknownFields = old?.unknownFields ?? UnknownFields()
                guard attempt("Přístupové údaje \(login.name)", {
                    // V Klíčence může být heslo po údajích, které tu už nejsou, třeba po odinstalaci. K nim cizí soubor nesmí.
                    // Jen tady: na iCloudu může být platné a údaje k němu ještě nedorazily. Až se vrátí, odpojí od nich
                    // připojení ze souboru synchronizace.
                    if old == nil { try target.secrets.deleteHere(for: login.id, kind: .login) }
                    try target.logins.write(login, modified: old == nil ? .imported : nil)
                }) else { continue }
                savedLogins.insert(login.id)
                result.logins += 1
                if losesKey { result.withoutKey += 1 }
                if let old { try? target.secrets.discardInvalidated(from: old, to: login) }
                // Heslo hned: na údaje se smí napojit jen to, co je v nich doopravdy, ne co se teprve uloží.
                if let password = password(of: login) { savePassword(password, login.id, .login, isNew: old == nil, login.name) }
            }
        }
        let allowed = savedLogins.intersection(selection.newLogins).union(logins.filter { knows($0, target) }.map(\.id))

        /// Tunely, kterým se uloží heslo ze souboru, a jestli jsou nové.
        var savedTunnels: [UUID: (tunnel: SavedTunnel, isNew: Bool)] = [:]
        for tunnel in tunnels { savedTunnels[tunnel.id] = tunnelWithoutPassword(tunnel.id, target).map { ($0, true) } }
        target.tunnels.together {
            for var tunnel in selection.tunnels {
                let old = target.tunnels[tunnel.id], losesKey = useKey(&tunnel)
                tunnel.unknownFields = old?.unknownFields ?? UnknownFields()
                let losesLogin = !selection.alreadyLinked.contains(tunnel.id) && unlink(&tunnel.login, &tunnel.username, allowed)
                guard attempt("SSH tunel \(tunnel.name)", {
                    guard tunnel.isWellFormed else { throw ProfileStoreError.tunnel }
                    try target.tunnels.write(tunnel, modified: old == nil ? .imported : nil)
                }) else { continue }
                if let old { try? target.secrets.discardInvalidated(from: old, to: tunnel) }
                savedTunnels[tunnel.id] = (tunnel, old == nil)
                result.tunnels += 1
                if losesKey { result.withoutKey += 1 }
                if losesLogin { result.withoutLogin += 1 }
            }
        }
        target.folders.together {
            for var folder in selection.folders {
                let old = target.folders[folder.id], isNew = old == nil
                folder.unknownFields = old?.unknownFields ?? UnknownFields()
                if attempt("Složka \(folder.name)", { try target.folders.write(folder, modified: isNew ? .imported : nil) }) { result.folders += 1 }
            }
        }
        result.kept = overwriting ? 0 : profiles.count { target.profiles[$0.id] != nil }
        var savedProfiles: [UUID: (profile: ConnectionProfile, isNew: Bool)] = [:]
        target.profiles.together {
            for var profile in selection.profiles {
                let old = target.profiles[profile.id], isNew = old == nil, losesKey = useKey(&profile), losesSkip = checkAgain(&profile, old)
                profile.unknownFields = old?.unknownFields ?? UnknownFields()
                let losesLogin = !selection.alreadyLinked.contains(profile.id) && unlink(&profile.login, &profile.username, allowed)
                guard attempt("Připojení \(profile.displayName)", {
                    guard profile.isComplete else { throw ProfileStoreError.username }
                    if isNew {
                        try target.profiles.write(profile, modified: .imported)
                    } else {
                        try target.profiles.save(profile, discardingFrom: target.secrets)
                    }
                }) else { continue }
                savedProfiles[profile.id] = (profile, isNew)
                if isNew { result.added += 1 } else { result.overwritten += 1 }
                if losesSkip { result.checkedAgain += 1 }
                if losesKey { result.withoutKey += 1 }
                if losesLogin { result.withoutLogin += 1 }
            }
        }
        for item in credentials where item.kind != SecretKind.login.rawValue {
            if let (profile, isNew) = savedProfiles[item.profile], let (kind, credentials) = Self.accepted(item, for: profile) {
                savePassword(credentials, profile.id, kind, isNew: isNew, profile.displayName)
            } else if let (tunnel, isNew) = savedTunnels[item.profile], let (kind, credentials) = Self.accepted(item, for: tunnel) {
                savePassword(credentials, tunnel.id, kind, isNew: isNew, tunnel.name)
            }
        }
        result.withoutTunnel = withoutTunnel(target).map(\.displayName)
        return result
    }

    /// Klíče v zařízení, na které smí položky ze souboru ukazovat svým číslem. Když soubor pod tím číslem uvádí jiný klíč
    /// a ten neprošel kontrolou, nesmí ho zdejší zastoupit: server by si vybíral, čím se k němu přihlásit.
    private func usable(_ known: [SSHKeyInfo]) -> [UUID] {
        let accepted = Set(keys.map(\.info.id))
        return known.filter { accepted.contains($0.id) || (statedKeys[$0.id] ?? $0.publicKey) == $0.publicKey }.map(\.id)
    }

    private static func accepted(_ item: ArchivedCredentials, for owner: any SecretOwner) -> (kind: SecretKind, credentials: Credentials)? {
        guard let kind = SecretKind(rawValue: item.kind), !item.username.isEmpty, isAccount(item.username),
              !item.password.isEmpty, item.password.utf8.count <= longestPassword else { return nil }
        let credentials = Credentials(username: item.username, password: item.password, server: item.server)
        return owner.accepts(credentials, kind: kind) ? (kind, credentials) : nil
    }

    private static func isTaken(_ id: UUID, _ keys: any SSHKeyStore) -> Bool {
        do { return try keys.key(id) != nil } catch { return true }
    }
}
