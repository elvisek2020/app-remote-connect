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

/// Úložiště, do kterých se importuje.
public struct ImportTarget {
    var profiles: ProfileStore
    var folders: FolderStore
    var secrets: any SecretStore
    var keys: any SSHKeyStore

    public init(profiles: ProfileStore, folders: FolderStore, secrets: any SecretStore, keys: any SSHKeyStore) {
        self.profiles = profiles
        self.folders = folders
        self.secrets = secrets
        self.keys = keys
    }
}

/// Co by se při dané volbě uložilo.
public struct ImportPreview: Sendable {
    public var newProfiles: [ConnectionProfile]
    /// Připojení, která tu už jsou, v podobě ze souboru.
    public var existingProfiles: [ConnectionProfile]
    public var folderCount: Int
    /// Klíče, které v zařízení ještě nejsou.
    public var keyCount: Int
    public var passwordCount: Int
    /// Připojení, která se přepnou na heslo, protože jejich klíč v souboru ani v zařízení není.
    public var withoutKeyCount: Int
    public var skipped: [ImportSkip: Int]
}

public struct ImportResult: Sendable, Equatable {
    public var added = 0
    public var overwritten = 0
    /// Stávající připojení, která zůstala beze změny.
    public var kept = 0
    public var folders = 0
    public var keys = 0
    public var passwords = 0
    public var withoutKey = 0
    /// Co se uložit nepodařilo a proč, pro uživatele.
    public var failures: [String] = []
}

/// Rozšifrovaný a zkontrolovaný export. Obsah je cizí, i když heslo sedí. Dokud se nezavolá `apply`, nic se neukládá.
public struct ConnectionImport: Sendable, Redacted {
    /// Víc položek nikdo nemá a jejich ukládání by aplikaci zastavilo.
    static let mostItems = 2000, mostKeys = 200
    private static let longestName = 500
    /// Hesla i hesla ke klíči, v bajtech UTF-8.
    private static let longestPassword = 4096

    let folders: [ConnectionFolder]
    let profiles: [ConnectionProfile]
    let credentials: [ArchivedCredentials]
    /// Klíče, které prošly kontrolou, pod `id` ze souboru.
    let keys: [ImportedSSHKey]
    private let skipped: [ImportSkip: Int]
    /// Veřejné klíče, jak je soubor uvádí, i u klíčů, které neprošly.
    private let statedKeys: [UUID: Data]
    /// Připojení v souboru i s těmi, která se přeskočila.
    private let profileIDs: Set<UUID>
    /// Složky, na které v souboru nějaké připojení ukazuje, i kdyby se přeskočilo.
    private let usedFolders: Set<UUID>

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
        var keys: [ArchivedKey]
    }

    /// Položka, které tahle verze nemusí rozumět. Co má být známé a nejde přečíst, znamená odmítnutí celého souboru.
    private struct Entry<Item: StoredItem>: Decodable {
        enum Key: CodingKey { case schema, id, kind, folder }
        var id: UUID?
        var folder: UUID?
        var item: Item?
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
            guard schema == Item.currentSchema else { throw ArchiveError.unreadable }
            id = try fields.decode(UUID.self, forKey: .id)
            if Item.self == ConnectionProfile.self, ConnectionProfile.Kind(rawValue: try fields.decode(String.self, forKey: .kind)) == nil {
                skip = .unknownKind
                return
            }
            item = try Item(from: decoder)
        }
    }

    init(content data: Data) async throws(ArchiveError) {
        guard let schema = try? JSONDecoder().decode(SchemaHeader.self, from: data).schema, schema >= 1 else { throw .unreadable }
        if schema > 1 { throw .newer }
        // Bez příčiny: její text by mohl nést kus obsahu.
        guard let content = try? JSONDecoder().decode(Content.self, from: data) else { throw .unreadable }
        guard content.profiles.count <= Self.mostItems, content.folders.count <= Self.mostItems, content.keys.count <= Self.mostKeys,
              content.credentials.count <= 2 * Self.mostItems,
              Self.areUnique(content.profiles.compactMap(\.id)), Self.areUnique(content.folders.compactMap(\.id)), Self.areUnique(content.keys.map(\.id)),
              Self.areUnique(content.credentials.filter { SecretKind(rawValue: $0.kind) != nil }.map { "\($0.profile)/\($0.kind)" })
        else { throw .unreadable }

        var skipped: [ImportSkip: Int] = [:]
        func keep<Item>(_ entry: Entry<Item>, _ check: (Item) -> Item?) -> Item? {
            if let item = entry.item, let checked = check(item) { return checked }
            skipped[entry.item == nil ? entry.skip : .invalid, default: 0] += 1
            return nil
        }
        folders = content.folders.compactMap { keep($0, Self.checked) }
        profiles = content.profiles.compactMap { keep($0, Self.checked) }
        credentials = content.credentials
        profileIDs = Set(content.profiles.compactMap(\.id))
        usedFolders = Set(content.profiles.compactMap(\.folder))
        statedKeys = Dictionary(uniqueKeysWithValues: content.keys.map { ($0.id, $0.publicKey) })
        var keys: [ImportedSSHKey] = []
        for key in content.keys {
            if Task.isCancelled { throw .cancelled }
            if let checked = await Self.checked(key) { keys.append(checked) } else { skipped[.key, default: 0] += 1 }
        }
        self.keys = keys
        self.skipped = skipped
    }

    private static func areUnique<ID: Hashable>(_ ids: [ID]) -> Bool { Set(ids).count == ids.count }

    /// Název se jen ukazuje, takže stačí, aby nerozhodil řádky a nic nepředstíral.
    private static func plain(_ name: String) -> String {
        String(String.UnicodeScalarView(name.unicodeScalars.map { isDeceptive($0) ? " " : $0 })).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Aplikace pro Windows nepustí z cizího souboru ani neviditelné značky směru, takže tahle taky ne.
    private static func isDeceptive(_ scalar: Unicode.Scalar) -> Bool { scalar.isDeceptive || scalar == "\u{200E}" || scalar == "\u{200F}" }

    /// Účet, ikona, barva a klávesnice; délku hlídá i `isWellFormed`, ale účet přichází také zvlášť u hesla.
    private static func isPlain(_ text: String, upTo length: Int) -> Bool { text.isPlain(upTo: length) && !text.unicodeScalars.contains(where: isDeceptive) }

    private static func isAccount(_ name: String) -> Bool { isPlain(name, upTo: 256) }

    private static func checked(_ folder: ConnectionFolder) -> ConnectionFolder? {
        var folder = folder
        folder.name = plain(folder.name)
        return folder.isWellFormed && [folder.icon, folder.color].allSatisfy { isPlain($0, upTo: 64) } ? folder : nil
    }

    private static func checked(_ profile: ConnectionProfile) -> ConnectionProfile? {
        var profile = profile.trimmed()
        profile.name = plain(profile.name)
        let isHost = [profile.host, profile.tunnel?.host ?? ""].allSatisfy {
            !$0.unicodeScalars.contains { $0.properties.isWhitespace || $0.properties.generalCategory == .format }
        }
        return profile.isWellFormed && profile.isComplete && isHost && isPlain(profile.windowsKeyboard ?? "", upTo: 64)
            && [profile.username, profile.tunnel?.username ?? ""].allSatisfy(isAccount) ? profile : nil
    }

    private static func checked(_ key: ArchivedKey) async -> ImportedSSHKey? {
        let name = plain(key.name)
        guard name.isPlain(upTo: longestName), (key.passphrase ?? "").utf8.count <= longestPassword, let file = try? SSHKeyFile(key.file) else { return nil }
        if file.isEncrypted, (key.passphrase ?? "").isEmpty {
            // Otevřít ho nejde, takže zbývá porovnat, co je v souboru čitelné.
            guard file.openPublicKey ?? key.publicKey == key.publicKey, let algorithm = SSHKeyFile.algorithm(of: key.publicKey) else { return nil }
            return ImportedSSHKey(
                info: SSHKeyInfo(id: key.id, name: name.isEmpty ? "SSH klíč" : name, algorithm: algorithm, publicKey: key.publicKey, asksForPassphrase: true),
                file: file.contents, passphrase: nil
            )
        }
        guard var opened = try? await file.unlocked(name: name, passphrase: key.passphrase, savesPassphrase: true),
              opened.info.publicKey == key.publicKey else { return nil }
        opened.info.id = key.id
        return opened
    }

    // MARK: - Náhled a uložení

    /// - Parameter overwriting: Přepsat stávající připojení a jejich složky.
    /// - Throws: Chybu úložiště, když nejde přečíst seznam klíčů.
    @MainActor
    public func preview(overwriting: Bool, into target: ImportTarget) throws -> ImportPreview {
        let known = try target.keys.keys()
        let chosen = chosenProfiles(overwriting: overwriting, target)
        let folders = chosenFolders(chosen, overwriting: overwriting, target)
        let (lockedProfiles, lockedFolders) = Self.locked(target)
        let importing = Dictionary(uniqueKeysWithValues: chosen.map { ($0.id, $0) })
        var skipped = skipped
        let locked = profiles.count { lockedProfiles.contains($0.id) } + folders.count { lockedFolders.contains($0.id) }
        if locked > 0 { skipped[.unreadableHere] = locked }
        var passwords = 0
        for item in credentials {
            if let profile = importing[item.profile], Self.accepted(item, for: profile) != nil {
                passwords += 1
            } else if importing[item.profile] != nil || !profileIDs.contains(item.profile) {
                // U připojení, které se neukládá, je důvod už jinde, nebo ho uživatel sám nechal být.
                let reason: ImportSkip = SecretKind(rawValue: item.kind) == nil ? .unknownKind : item.password.utf8.count > Self.longestPassword ? .longPassword : .foreignPassword
                skipped[reason, default: 0] += 1
            }
        }
        let usable = Set(usable(known) + keys.map(\.info.id))
        return ImportPreview(
            newProfiles: profiles.filter { target.profiles[$0.id] == nil && !lockedProfiles.contains($0.id) },
            existingProfiles: profiles.filter { target.profiles[$0.id] != nil },
            folderCount: folders.count { !lockedFolders.contains($0.id) },
            keyCount: Set(keys.map(\.info.publicKey)).subtracting(known.map(\.publicKey)).count,
            passwordCount: passwords,
            withoutKeyCount: chosen.count { $0.importedKey.map { !usable.contains($0) } ?? false },
            skipped: skipped
        )
    }

    /// Uloží klíče, složky, připojení a nakonec hesla. Co nejde uložit, zapíše do výsledku a pokračuje. Relace přepsaných
    /// připojení je potřeba otevřít znovu.
    ///
    /// Co tu ještě není, může už být na iCloudu, a to novější. Proto s tím nové položky při synchronizaci prohrají; přebijí ho
    /// jen ty, u kterých si uživatel zvolil přepsání.
    @MainActor
    public func apply(overwriting: Bool, into target: ImportTarget) -> ImportResult {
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

        let chosen = chosenProfiles(overwriting: overwriting, target)
        let (_, lockedFolders) = Self.locked(target)
        target.folders.together {
            for folder in chosenFolders(chosen, overwriting: overwriting, target) where !lockedFolders.contains(folder.id) {
                let isNew = target.folders[folder.id] == nil
                if attempt("Složka \(folder.name)", { try target.folders.write(folder, modified: isNew ? .imported : nil) }) { result.folders += 1 }
            }
        }
        result.kept = overwriting ? 0 : profiles.count { target.profiles[$0.id] != nil }
        var saved: [UUID: ConnectionProfile] = [:], added: Set<UUID> = []
        target.profiles.together {
            for var profile in chosen {
                let isNew = target.profiles[profile.id] == nil
                var losesKey = false
                // Když nejde přečíst ani seznam klíčů, nejde říct, že klíč chybí.
                if let key = profile.importedKey, canAddKeys {
                    if let usable = usable[key] { profile.importedKey = usable } else {
                        profile.sshLoginMethod = .password
                        losesKey = true
                    }
                }
                guard attempt("Připojení \(profile.displayName)", {
                    if isNew {
                        try target.profiles.write(profile, modified: .imported)
                    } else {
                        try target.profiles.save(profile, discardingFrom: target.secrets)
                    }
                }) else { continue }
                saved[profile.id] = profile
                if isNew {
                    added.insert(profile.id)
                    result.added += 1
                } else {
                    result.overwritten += 1
                }
                if losesKey { result.withoutKey += 1 }
            }
        }
        for item in credentials {
            guard let profile = saved[item.profile], let (kind, credentials) = Self.accepted(item, for: profile) else { continue }
            if attempt("Heslo k \(profile.displayName)", {
                if added.contains(profile.id) {
                    try target.secrets.restore(credentials, for: profile.id, kind: kind)
                } else {
                    try target.secrets.save(credentials, for: profile.id, kind: kind)
                }
            }) { result.passwords += 1 }
        }
        return result
    }

    /// Klíče v zařízení, na které smí připojení ze souboru ukazovat svým číslem. Když soubor pod tím číslem uvádí jiný klíč
    /// a ten neprošel kontrolou, nesmí ho zdejší zastoupit: server by si vybíral, čím se k němu přihlásit.
    private func usable(_ known: [SSHKeyInfo]) -> [UUID] {
        let accepted = Set(keys.map(\.info.id))
        return known.filter { accepted.contains($0.id) || (statedKeys[$0.id] ?? $0.publicKey) == $0.publicKey }.map(\.id)
    }

    @MainActor
    private func chosenProfiles(overwriting: Bool, _ target: ImportTarget) -> [ConnectionProfile] {
        let locked = Self.locked(target).profiles
        return profiles.filter { !locked.contains($0.id) && (overwriting || target.profiles[$0.id] == nil) }
    }

    /// Složky, které používá některé z ukládaných připojení, a nové, které jsou prázdné už v souboru.
    @MainActor
    private func chosenFolders(_ profiles: [ConnectionProfile], overwriting: Bool, _ target: ImportTarget) -> [ConnectionFolder] {
        let used = Set(profiles.compactMap(\.folder))
        return folders.filter {
            target.folders[$0.id] == nil ? used.contains($0.id) || !usedFolders.contains($0.id) : overwriting && used.contains($0.id)
        }
    }

    @MainActor
    private static func locked(_ target: ImportTarget) -> (profiles: Set<UUID>, folders: Set<UUID>) {
        (target.profiles.unreadableIDs, target.folders.unreadableIDs)
    }

    private static func accepted(_ item: ArchivedCredentials, for profile: ConnectionProfile) -> (SecretKind, Credentials)? {
        guard let kind = SecretKind(rawValue: item.kind), !item.username.isEmpty, isAccount(item.username),
              !item.password.isEmpty, item.password.utf8.count <= longestPassword else { return nil }
        let credentials = Credentials(username: item.username, password: item.password, server: item.server)
        return profile.accepts(credentials, kind: kind) ? (kind, credentials) : nil
    }

    private static func isTaken(_ id: UUID, _ keys: any SSHKeyStore) -> Bool {
        do { return try keys.key(id) != nil } catch { return true }
    }
}
