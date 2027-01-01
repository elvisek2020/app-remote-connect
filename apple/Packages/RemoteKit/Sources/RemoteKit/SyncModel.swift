import Foundation
import Observation
import Security

/// Synchronizace připojení, složek, přístupových údajů, tunelů, hesel a importovaných SSH klíčů mezi zařízeními se stejným účtem
/// iCloudu.
///
/// Všechno jde přes Klíčenku na iCloudu (`CloudStore`). Aplikace čte vždycky jen to, co je v zařízení; synchronizace obojí
/// slučuje. Klíč zařízení a schválené klíče serverů se nesynchronizují. Zapíná se na každém zařízení zvlášť. Zapnutí sloučí,
/// co je tady a na iCloudu; vypnutí nic nemaže a co uživatel smaže s vypnutou synchronizací, to se po zapnutí z iCloudu vrátí.
///
/// Klíčenka změny neohlašuje, takže se slučuje po spuštění, při návratu do aplikace, po každé změně tady a pravidelně, dokud
/// je aplikace v popředí.
///
/// Také převádí tunely, které mají starší připojení přímo v sobě. Dělá to i vypnutá, ale jen tady ví, co už uživatel smazal.
@MainActor
@Observable
public final class SyncModel {
    public enum State: Equatable, Sendable {
        case off
        case on
        /// Aplikace nemá ke Klíčence na iCloudu přístup, chybí oprávnění v podpisu. Vypnutá Klíčenka se odtud poznat nedá.
        case unavailable
        /// Na iCloudu není nic z toho, co tam zařízení naposledy vidělo: nejspíš je to jiný účet. Nic se neslučuje, dokud
        /// uživatel neschválí spojení (`confirmAccount`), synchronizaci nevypne nebo se původní obsah neobjeví.
        case accountChanged
        /// Něco se nepodařilo přečíst nebo uložit. Další sloučení to zkusí znovu.
        case failed(String)
    }

    /// Co se změnilo podle iCloudu. Otevřené relace těchto připojení mají staré údaje.
    public struct Changes: Sendable, Equatable {
        public var changedProfiles: Set<UUID> = []
        public var deletedProfiles: Set<UUID> = []
        /// Změnily se, přibyly nebo zmizely nějaké přístupové údaje nebo tunely.
        public var access = false
        /// Totéž pro klíče a hesla.
        public var secrets = false
    }

    /// Kde všude zmizí, co teď uživatel smaže.
    public enum DeletionReach: Sendable {
        case thisDevice
        /// Na iCloudu to zůstane a po zapnutí synchronizace se to vrátí.
        case untilTurnedOn
        case everywhere
        /// Jinde až potom, co uživatel potvrdí změnu účtu.
        case afterConfirmation
    }

    public private(set) var isEnabled: Bool
    public private(set) var state = State.off
    /// Položky, které na iCloud uložila novější verze aplikace. Tahle je neukáže ani nepřepíše.
    private var newerInCloud: Set<UUID> = []
    /// Zavolá se po uložení změn z iCloudu.
    @ObservationIgnored public var onRemoteChange: ((Changes) -> Void)?

    @ObservationIgnored private let profiles: ProfileStore
    @ObservationIgnored private let folders: FolderStore
    @ObservationIgnored private let logins: LoginStore
    @ObservationIgnored private let tunnels: TunnelStore
    @ObservationIgnored private let passwords: KeychainSecretStore
    @ObservationIgnored private let keys: KeychainSSHKeyStore
    @ObservationIgnored private let cloud: CloudStore
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private let file: URL
    @ObservationIgnored private let interval: Duration
    @ObservationIgnored private let now: () -> Date
    @ObservationIgnored private var memory: Memory
    @ObservationIgnored private var savedMemory: Memory?
    @ObservationIgnored private var isApplying = false
    @ObservationIgnored private var isActive = false
    @ObservationIgnored private var scheduled: Task<Void, Never>?
    @ObservationIgnored private var polling: Task<Void, Never>?
    @ObservationIgnored private var mergeCount = 0

    /// Co si zařízení pamatuje mezi spuštěními. Žádné tajemství ani otisk tajemství v tom není.
    private struct Memory: Codable, Equatable {
        var device = UUID().uuidString
        /// Klíče záznamů, které tu na iCloudu byly naposledy opravdu vidět.
        var seen: Set<String> = []
        var profiles: [String: SyncRecord<ConnectionProfile>] = [:]
        var folders: [String: SyncRecord<ConnectionFolder>] = [:]
        var logins: [String: SyncRecord<AccessLogin>] = [:]
        var tunnels: [String: SyncRecord<SavedTunnel>] = [:]
        /// Hesla a SSH klíče podle klíče záznamu, jen značky verzí.
        var secrets: [String: SyncStamp] = [:]
        /// Hesla novější než smazání svého připojení a odkdy tu bez něj jsou.
        var orphans: [String: Int64] = [:]

        init() {}

        /// Paměť ze starší verze přístupové údaje a tunely nemá. Zahodit kvůli tomu celou by zapomnělo i neodeslaná smazání.
        init(from decoder: any Decoder) throws {
            let fields = try decoder.container(keyedBy: CodingKeys.self)
            device = try fields.decode(String.self, forKey: .device)
            seen = try fields.decode(Set<String>.self, forKey: .seen)
            profiles = try fields.decode([String: SyncRecord<ConnectionProfile>].self, forKey: .profiles)
            folders = try fields.decode([String: SyncRecord<ConnectionFolder>].self, forKey: .folders)
            logins = try fields.decodeIfPresent([String: SyncRecord<AccessLogin>].self, forKey: .logins) ?? [:]
            tunnels = try fields.decodeIfPresent([String: SyncRecord<SavedTunnel>].self, forKey: .tunnels) ?? [:]
            secrets = try fields.decode([String: SyncStamp].self, forKey: .secrets)
            orphans = try fields.decode([String: Int64].self, forKey: .orphans)
        }

        /// Náhrobek připojení, tunelu nebo přístupových údajů, kterým heslo patřilo.
        func tombstone(of owner: UUID) -> SyncStamp? {
            let key = owner.uuidString
            return [profiles[key].map { SyncStamp($0) }, tunnels[key].map { SyncStamp($0) }, logins[key].map { SyncStamp($0) }]
                .compactMap(\.self).first(where: \.isDeleted)
        }
    }

    /// Rozpracované sloučení.
    private struct Pass {
        let entries: [String: Data]
        let time: Int64
        /// Co zapsat na iCloud.
        var writes: [String: Data] = [:]
        var changes = Changes()
        var problem: String?
        /// Záznamy z novější verze aplikace.
        var newer: Set<UUID> = []
        /// Přibylo něco, co se odešle až příště.
        var needsAnother = false

        mutating func fail(_ error: any Error) { problem = problem ?? error.localizedDescription }
    }

    private static let enabledSetting = "sync.enabled"
    private static let orphanPatience: Int64 = 24 * 3600 * 1000

    /// - Parameters:
    ///   - passwords: Tytéž instance, které používají relace a seznam klíčů. Ze svých změn je synchronizace pozná.
    ///   - interval: Jak často se v popředí hledají změny z jiných zařízení.
    public init(
        profiles: ProfileStore, folders: FolderStore, logins: LoginStore, tunnels: TunnelStore, passwords: KeychainSecretStore,
        keys: KeychainSSHKeyStore, cloud: CloudStore,
        defaults: UserDefaults, file: URL, interval: Duration = .seconds(30), now: @escaping () -> Date = { .now }
    ) {
        self.profiles = profiles
        self.folders = folders
        self.logins = logins
        self.tunnels = tunnels
        self.passwords = passwords
        self.keys = keys
        self.cloud = cloud
        self.defaults = defaults
        self.file = file
        self.interval = interval
        self.now = now
        isEnabled = defaults.bool(forKey: Self.enabledSetting)
        // Bez paměti se jen znovu sloučí, co je tady a na iCloudu.
        memory = (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode(Memory.self, from: $0) } ?? Memory()
    }

    public nonisolated static func defaultFile() -> URL { URL.applicationSupportDirectory.appending(path: "RemoteApps/sync.json") }

    /// Naváže na minulé spuštění. Volá se jednou po startu; s vypnutou synchronizací jen převede staré tunely a na iCloud nesahá.
    public func start() {
        convertOldTunnels()
        guard isEnabled else { return moveOldTunnelPasswords() }
        profiles.onEvent = { [weak self] in self?.storeChanged($0, \.profiles) }
        folders.onEvent = { [weak self] in self?.storeChanged($0, \.folders) }
        logins.onEvent = { [weak self] in self?.storeChanged($0, \.logins) }
        tunnels.onEvent = { [weak self] in self?.storeChanged($0, \.tunnels) }
        passwords.changes.observe { [weak self] in self?.secretChanged($0) }
        keys.changes.observe { [weak self] in self?.secretChanged($0) }
        merge()
        updatePolling()
    }

    /// Kolik položek na iCloudu a v zařízení je z novější verze aplikace. Heslo a jeho připojení jsou jedna položka a poškozené
    /// se nepočítají.
    public var newerItemCount: Int {
        [profiles.newerItems, folders.newerItems, logins.newerItems, tunnels.newerItems].reduce(newerInCloud) { $0.union($1) }.count
    }

    /// Přestane slučovat. Zapnutá synchronizace zůstane zapnutá pro příští spuštění.
    public func stop() {
        scheduled?.cancel()
        scheduled = nil
        profiles.onEvent = nil
        folders.onEvent = nil
        logins.onEvent = nil
        tunnels.onEvent = nil
        passwords.changes.observe(nil)
        keys.changes.observe(nil)
        show(.off)
        newerInCloud = []
        polling?.cancel()
        polling = nil
    }

    /// Zapne nebo vypne synchronizaci na tomto zařízení. Bez přístupu ke Klíčence na iCloudu se nezapne a `state` je
    /// `unavailable`. V obou případech zůstane v zařízení i na iCloudu všechno, co tam je.
    public func setEnabled(_ enabled: Bool) {
        guard enabled != isEnabled else { return }
        if enabled {
            do { _ = try cloud.entries() } catch where Self.isUnavailable(error) {
                show(.unavailable)
                return
            } catch {}
            defaults.set(true, forKey: Self.enabledSetting)
            isEnabled = true
            // Zapnutím uživatel souhlasí se spojením s účtem, který je na iCloudu teď.
            memory.seen = []
            start()
        } else {
            defaults.removeObject(forKey: Self.enabledSetting)
            isEnabled = false
            stop()
        }
    }

    /// Uživatel souhlasí, aby se obsah tohoto zařízení spojil s účtem, který je na iCloudu teď.
    public func confirmAccount() {
        guard isEnabled, state == .accountChanged else { return }
        memory.seen = []
        merge()
    }

    /// Aplikace přešla do popředí, nebo ho opustila.
    public func setActive(_ active: Bool) {
        isActive = active
        if active { merge() }
        updatePolling()
    }

    public func deletionReach(profile id: UUID) -> DeletionReach { reach("profile.\(id.uuidString)", memory.profiles[id.uuidString].map { SyncStamp($0) }) }
    public func deletionReach(folder id: UUID) -> DeletionReach { reach("folder.\(id.uuidString)", memory.folders[id.uuidString].map { SyncStamp($0) }) }
    public func deletionReach(login id: UUID) -> DeletionReach { reach("login.\(id.uuidString)", memory.logins[id.uuidString].map { SyncStamp($0) }) }
    public func deletionReach(tunnel id: UUID) -> DeletionReach { reach("tunnel.\(id.uuidString)", memory.tunnels[id.uuidString].map { SyncStamp($0) }) }
    public func deletionReach(key id: UUID) -> DeletionReach { reach(secret: keys.table.key(id)) }
    /// - Parameter id: Připojení, tunel nebo přístupové údaje.
    public func deletionReach(passwordsOf id: UUID) -> DeletionReach {
        let reaches = SecretKind.allCases.map { reach(secret: passwords.table($0).key(id)) }
        return reaches.first { $0 == .untilTurnedOn } ?? reaches[0]
    }

    private func reach(secret key: String) -> DeletionReach { reach(key, memory.secrets[key]) }

    private func reach(_ key: String, _ known: SyncStamp?) -> DeletionReach {
        guard isEnabled else {
            // Vrátit se může jen živý záznam, náhrobek ne.
            return memory.seen.contains(key) && known?.isDeleted == false ? .untilTurnedOn : .thisDevice
        }
        return state == .accountChanged ? .afterConfirmation : .everywhere
    }

    /// Co po smazání klíče přejde na heslo, už v nové podobě. Když se klíč po zapnutí synchronizace vrátí, není to nic: taková
    /// úprava by přepnula i ostatní zařízení, která klíč mají.
    public func losingKey(_ id: UUID) -> KeyUsers {
        guard deletionReach(key: id) != .untilTurnedOn else { return KeyUsers() }
        func withPassword<Item: SSHKeyOwner>(_ item: Item) -> Item {
            var item = item
            item.sshLoginMethod = .password
            return item
        }
        let users = KeyUsers(of: id, profiles: profiles.profiles, logins: logins.logins, tunnels: tunnels.tunnels)
        return KeyUsers(profiles: users.profiles.map(withPassword), logins: users.logins.map(withPassword), tunnels: users.tunnels.map(withPassword))
    }

    // MARK: - Kdy slučovat

    private func updatePolling() {
        polling?.cancel()
        polling = nil
        guard isEnabled, isActive else { return }
        polling = Task { [weak self, interval] in
            while true {
                try? await Task.sleep(for: interval)
                guard !Task.isCancelled, let self else { return }
                await poll()
            }
        }
    }

    private func poll() async {
        let cloud = cloud, count = mergeCount
        // Klíčenka může odpovídat dlouho a na hlavním vlákně by zadrhla obraz běžící relace.
        let entries = await Task.detached { Result { try cloud.entries() } }.value
        // Když se mezitím slučovalo, je výpis starý.
        guard !Task.isCancelled, count == mergeCount else { return }
        merge(entries)
    }

    private func schedule() {
        // Import uloží víc položek po sobě, stačí je sloučit jednou.
        guard scheduled == nil else { return }
        scheduled = Task { [weak self] in
            guard !Task.isCancelled else { return }
            self?.merge()
        }
    }

    private func storeChanged<Item>(_ event: StoreEvent, _ records: WritableKeyPath<Memory, [String: SyncRecord<Item>]>) {
        guard !isApplying else { return }
        if case .deleting(let id) = event {
            // Během čekání na odpověď ke změně účtu se odešle až po ní.
            memory[keyPath: records][id.uuidString] = SyncEngine.deletion(of: memory[keyPath: records][id.uuidString], now: time(now()), device: memory.device)
            _ = saveMemory()
        }
        schedule()
    }

    private func secretChanged(_ change: SecretChange) {
        switch change {
        case .changed: break
        case .deleting(let key):
            memory.secrets[key] = deletion(of: memory.secrets[key], now: time(now()))
            _ = saveMemory()
        case .discarding(let key):
            // Nejstarší náhrobek, jaký smaže verzi, o které se tu ví. Heslo z jiného zařízení, které sem ještě nedorazilo, přežije.
            memory.secrets[key] = deletion(of: memory.secrets[key], now: 0)
            _ = saveMemory()
        }
        schedule()
    }

    private func deletion(of stamp: SyncStamp?, now: Int64) -> SyncStamp {
        SyncStamp(SyncEngine.deletion(of: stamp.map { SyncRecord<SyncedPassword>($0, item: nil) }, now: now, device: memory.device))
    }

    // MARK: - Sloučení

    /// - Parameter read: Obsah iCloudu, když už ho někdo přečetl.
    func merge(_ read: Result<[String: Data], any Error>? = nil) {
        scheduled?.cancel()
        scheduled = nil
        guard isEnabled else { return }
        mergeCount += 1
        // Až po sloučení: heslo k tunelu mohlo mezitím přijít z jiného zařízení a pak platí to.
        defer { moveOldTunnelPasswords() }
        var pass: Pass
        do {
            pass = Pass(entries: try (read ?? Result { try cloud.entries() }).get(), time: time(now()))
        } catch {
            // Nepřečtená Klíčenka není prázdná: nic se neslučuje a nic se z ní neusuzuje.
            show(Self.isUnavailable(error) ? .unavailable : .failed(error.localizedDescription))
            return
        }
        guard !isReplaced(pass) else {
            show(.accountChanged)
            return
        }
        isApplying = true
        defer {
            isApplying = false
            if pass.needsAnother { schedule() }
        }
        let unlinked: Set<UUID>
        do { unlinked = try unlinkImported(pass) } catch {
            // S nimi by se sloučilo i heslo, ke kterému se připojení ze souboru dostat nesmí.
            show(.failed(error.localizedDescription))
            return
        }
        // Složky, přístupové údaje a tunely dřív, ať je připojení hned najdou, a připojení dřív než hesla, ať je vidět, která už
        // žádné nemají.
        _ = mergeFiles("folder.", \.folders, local: folders.folders, locked: folders.unreadableIDs, files: folders.files, &pass,
                       write: { try self.folders.write($0, modified: $1) }, delete: { try self.folders.delete($0) })
        let changedLogins = mergeFiles(
            "login.", \.logins, local: logins.logins, locked: logins.unreadableIDs, files: logins.files, &pass,
            write: { try self.logins.write($0, modified: $1) }, delete: { try self.logins.delete($0) }
        )
        // Od téhle chvíle je to obyčejná položka jako na ostatních zařízeních.
        for login in logins.logins where logins.files.modified(login.id) == .imported { try? logins.files.setModified(.mergedImport, login.id) }
        let changedTunnels = mergeFiles(
            "tunnel.", \.tunnels, local: tunnels.tunnels, locked: tunnels.unreadableIDs, files: tunnels.files, &pass,
            write: { try self.tunnels.write($0, modified: $1) }, delete: { try self.tunnels.delete($0) }
        )
        let entries = pass.entries
        var addedTunnel = false
        (pass.changes.changedProfiles, pass.changes.deletedProfiles) = mergeFiles(
            "profile.", \.profiles, local: profiles.profiles, locked: profiles.unreadableIDs, files: profiles.files, &pass,
            write: { profile, modified in
                // Připojení ze starší aplikace. Tunel musí být na světě dřív, samo připojení už ho v sobě nemá.
                if let old = entries["profile.\(profile.id.uuidString)"].flatMap({ OldTunnel.find(in: $0, isRecord: true) }),
                   entries["tunnel.\(old.id.uuidString)"] == nil, try self.add(oldTunnel: old) { addedTunnel = true }
                try self.profiles.write(profile, modified: modified)
            }, delete: { try self.profiles.delete($0) }
        )
        pass.needsAnother = addedTunnel
        pass.changes.changedProfiles.formUnion(unlinked.filter { profiles[$0] != nil })
        pass.changes.access = addedTunnel || !unlinked.isEmpty || [changedLogins, changedTunnels].contains { !$0.changed.isEmpty || !$0.deleted.isEmpty }
        for kind in SecretKind.allCases { mergeSecrets(passwords.table(kind), &pass) }
        mergeSecrets(keys.table, &pass)
        // Nejdřív paměť: po pádu se zápis na iCloud zopakuje, kdežto bez ní by se vlastní zápis bral jako cizí.
        if let problem = saveMemory() { pass.problem = pass.problem ?? problem }
        upload(&pass)
        if newerInCloud != pass.newer { newerInCloud = pass.newer }
        show(pass.problem.map { .failed($0) } ?? .on)
        if pass.changes != Changes() { onRemoteChange?(pass.changes) }
    }

    /// Přístupové údaje ze souboru můžou mít stejné číslo jako ty, které už na iCloudu jsou, jen se o nich tady ještě nevědělo.
    /// Jejich skutečné heslo sem dorazí teď, a připojení z cizího souboru by se k němu tak dostala. Proto se od nich odpojí a
    /// zůstane jim jméno a způsob přihlášení, pokud soubor nenesl totéž heslo, nebo u údajů bez hesla tentýž SSH klíč, a pokud
    /// je stejné připojení nepoužívá i na iCloudu.
    /// - Returns: Čeho se to týkalo.
    private func unlinkImported(_ pass: Pass) throws -> Set<UUID> {
        let imported = logins.logins.filter { logins.files.modified($0.id) == .imported || memory.logins[$0.id.uuidString] == nil }
        guard !imported.isEmpty else { return [] }
        func exists<Item>(_ cloud: SyncEngine.Cloud<Item>?) -> Bool {
            switch cloud {
            case .record(let record): record.item != nil
            case .unreadable, .newer: true
            case nil: false
            }
        }
        let table = passwords.table(.login)
        let known: [UUID: SyncEngine.Cloud<AccessLogin>] = cloudRecords("login.", pass), secrets: [UUID: SyncEngine.Cloud<SyncedPassword>] = cloudRecords(table.prefix, pass)
        let saved = try table.versions()
        let savedKeys = try keys.table.versions(), cloudKeys: [UUID: SyncEngine.Cloud<SyncedKey>] = cloudRecords(keys.table.prefix, pass)
        /// Klíč údajů, které na iCloudu heslo nemají, sem přinesl soubor. Kdo ho nesl, tomu u nich není co tajit.
        func cameWithKey(_ id: UUID) throws -> Bool {
            guard !exists(secrets[id]), case .record(let record) = known[id], let theirs = record.item, let ours = logins[id], ours.username == theirs.username,
                  let key = theirs.importedKey, ours.importedKey == key, savedKeys[key]?.stamp == .imported, case .record(let original) = cloudKeys[key],
                  let publicKey = original.item?.publicKey else { return false }
            return try keys.table.load(key)?.publicKey == publicKey
        }
        let foreign = try Set(imported.map(\.id).filter { id in
            guard exists(known[id]) || exists(secrets[id]) else { return false }
            if try cameWithKey(id) { return false }
            guard case .record(let record) = secrets[id], let theirs = record.item, let version = saved[id], let ours = try table.load(id) else { return true }
            // Heslo, které tu uživatel uložil později, platit zůstane.
            return (ours.username, ours.password) != (theirs.username, theirs.password) && version.stamp?.modified ?? time(version.modified) <= record.modified
        })
        guard !foreign.isEmpty else { return [] }
        let cloudProfiles: [UUID: SyncEngine.Cloud<ConnectionProfile>] = cloudRecords("profile.", pass), cloudTunnels: [UUID: SyncEngine.Cloud<SavedTunnel>] = cloudRecords("tunnel.", pass)
        var unlinked: Set<UUID> = []
        for var profile in profiles.profiles where profile.login.map(foreign.contains) ?? false {
            if case .record(let record) = cloudProfiles[profile.id], record.item?.sharesLogin(with: profile) == true { continue }
            if let login = profile.login.flatMap({ logins[$0] }) {
                if profile.username.isEmpty { profile.username = login.username }
                if profile.kind == .ssh { profile.sshLoginMethod = login.sshLoginMethod }
            }
            profile.login = nil
            try profiles.write(profile, modified: profiles.files.modified(profile.id))
            unlinked.insert(profile.id)
        }
        for var tunnel in tunnels.tunnels where tunnel.login.map(foreign.contains) ?? false {
            if case .record(let record) = cloudTunnels[tunnel.id], record.item?.sharesLogin(with: tunnel) == true { continue }
            if let login = tunnel.login.flatMap({ logins[$0] }) {
                if tunnel.username.isEmpty { tunnel.username = login.username }
                tunnel.sshLoginMethod = login.sshLoginMethod
            }
            tunnel.login = nil
            try tunnels.write(tunnel, modified: tunnels.files.modified(tunnel.id))
            unlinked.insert(tunnel.id)
        }
        return unlinked
    }

    /// Z toho, co tu zařízení naposledy vidělo, na iCloudu nic nezbylo. Jiná zařízení po sobě nechávají náhrobky, takže to
    /// nesmazala.
    private func isReplaced(_ pass: Pass) -> Bool { !memory.seen.isEmpty && memory.seen.isDisjoint(with: pass.entries.keys) }

    private func upload(_ pass: inout Pass) {
        var seen = Set(pass.entries.keys)
        // Co se teď nenahraje, to další sloučení pozná a zkusí znovu.
        for (key, data) in pass.writes {
            do {
                try cloud.set(data, for: key)
                seen.insert(key)
            } catch { pass.fail(error) }
        }
        memory.seen = seen
        if let problem = saveMemory() { pass.problem = pass.problem ?? problem }
    }

    /// - Returns: Co se v zařízení opravdu změnilo.
    private func mergeFiles<Item: StoredItem>(
        _ prefix: String, _ records: WritableKeyPath<Memory, [String: SyncRecord<Item>]>,
        local: [Item], locked: Set<UUID>, files: ItemFiles<Item>, _ pass: inout Pass,
        write: (Item, Date) throws -> Void, delete: (UUID) throws -> Void
    ) -> (changed: Set<UUID>, deleted: Set<UUID>) {
        let cloud: [UUID: SyncEngine.Cloud<Item>] = cloudRecords(prefix, pass)
        pass.newer.formUnion(Self.newer(cloud))
        let known = Dictionary(memory[keyPath: records].compactMap { key, record in UUID(uuidString: key).map { ($0, record) } }) { $1 }
        var outcome = SyncEngine.merge(
            local: Dictionary(uniqueKeysWithValues: local.map {
                ($0.id, SyncEngine.Local(item: $0, modified: files.modified($0.id).map(self.time) ?? pass.time))
            }),
            // Co by ostatní zařízení odmítla, to se neposílá.
            locked: locked.union(local.filter { !$0.isWellFormed }.map(\.id)),
            known: known, cloud: cloud, now: pass.time, device: memory.device
        )
        let (changed, deleted, failed) = apply(&outcome, prefix, &pass, write: { try write($1, Date(timeIntervalSince1970: Double($0.modified) / 1000)) }, delete: delete)
        for id in failed { outcome.known[id] = known[id] }
        memory[keyPath: records] = Dictionary(uniqueKeysWithValues: outcome.known.map { ($0.key.uuidString, $0.value) })
        return (changed, deleted)
    }

    private func mergeSecrets<Item>(_ table: SecretTable<Item>, _ pass: inout Pass) {
        var saved: [UUID: KeychainItems.Item]
        // Klíčenku, kterou nejde přečíst, nejde ani sloučit: vypadala by jako prázdná.
        do { saved = try table.versions() } catch { return pass.fail(error) }
        dropOrphans(table, &saved, &pass)

        var cloud: [UUID: SyncEngine.Cloud<Item>] = cloudRecords(table.prefix, pass)
        pass.newer.formUnion(Self.newer(cloud))
        var local: [UUID: SyncEngine.Local<Item>] = [:]
        var known: [UUID: SyncRecord<Item>] = [:]
        /// Na těchhle položkách sloučení nic nezmění.
        var untouched: Set<UUID> = []
        for (id, version) in saved {
            let key = table.key(id)
            // Verze, o které už sloučení ví.
            let stamp = version.stamp == .imported ? nil : version.stamp
            // Shodnou verzi není potřeba číst.
            if let stamp, case .record(let theirs) = cloud[id], SyncStamp(theirs) == stamp {
                memory.secrets[key] = stamp
                untouched.insert(id)
                continue
            }
            do {
                guard let item = try table.load(id), item.isWellFormed else {
                    untouched.insert(id)
                    continue
                }
                local[id] = .init(item: item, modified: version.stamp?.modified ?? time(version.modified))
                // Položka bez značky je úprava, která navazuje na poslední známou verzi nebo náhrobek. Položka ze souboru jen na
                // náhrobek: živou verzi nemění.
                let last = memory.secrets[key].flatMap { version.stamp == nil || $0.isDeleted ? $0 : nil }
                known[id] = stamp.map { SyncRecord($0, item: item) } ?? last.map { SyncRecord($0, item: nil) }
            } catch {
                untouched.insert(id)
                // Poškozená položka zůstane, jak je. Důvod by mohl nést kus obsahu.
                if error is KeychainError { pass.fail(error) }
            }
        }
        let remembered = memory.secrets.filter { $0.key.hasPrefix(table.prefix) }
        for (key, stamp) in remembered where stamp.isDeleted {
            guard let id = UUID(uuidString: String(key.dropFirst(table.prefix.count))), saved[id] == nil else { continue }
            known[id] = SyncRecord(stamp, item: nil)
        }
        for id in untouched { cloud[id] = nil }

        var outcome = SyncEngine.merge(local: local, locked: untouched, known: known, cloud: cloud, now: pass.time, device: memory.device)
        // Položka, na které se nezměnil obsah, dostane aspoň značku. Bez ní by příště vypadala jako nová úprava.
        let written = Set(outcome.localWrites.compactMap { $0.item?.id })
        for id in local.keys where !written.contains(id) {
            if let record = outcome.known[id], record.item != nil, saved[id]?.stamp != SyncStamp(record) { outcome.localWrites.append(record) }
        }
        let (changed, deleted, failed) = apply(&outcome, table.prefix, &pass, write: { try table.write($1, SyncStamp($0)) }, delete: { try table.items.delete($0.uuidString) })
        if !changed.isDisjoint(with: written) || !deleted.isEmpty { pass.changes.secrets = true }
        let kept = Set(untouched.union(failed).map(table.key))
        for key in remembered.keys where !kept.contains(key) { memory.secrets[key] = nil }
        for (id, record) in outcome.known where !failed.contains(id) { memory.secrets[table.key(id)] = SyncStamp(record) }
    }

    /// Smaže hesla k připojením, tunelům a přístupovým údajům, které smazalo jiné zařízení. Náhrobek dostane co nejstarší čas, aby nesmazal heslo, které
    /// někdo mezitím uložil k obnovenému připojení. Heslo změněného připojení zůstává: patří ke svému serveru a jinému se
    /// nepošle, kdežto smazáním by zmizelo i to, které jiné zařízení právě uložilo k nové adrese.
    ///
    /// Heslo novější než smazání den počká: připojení mohl někdo obnovit nebo upravit a jen to sem ještě nedorazilo.
    private func dropOrphans<Item>(_ table: SecretTable<Item>, _ saved: inout [UUID: KeychainItems.Item], _ pass: inout Pass) {
        let waiting = memory.orphans.filter { $0.key.hasPrefix(table.prefix) }
        for key in waiting.keys { memory.orphans[key] = nil }
        for (id, version) in saved where profiles[id] == nil && tunnels[id] == nil && logins[id] == nil {
            guard let tombstone = memory.tombstone(of: id) else { continue }
            let modified = version.stamp?.modified ?? time(version.modified)
            if modified > tombstone.modified {
                let since = min(waiting[table.key(id)] ?? pass.time, pass.time)
                memory.orphans[table.key(id)] = since
                if pass.time - since < Self.orphanPatience { continue }
            }
            do {
                try table.items.delete(id.uuidString)
                var last = version.stamp ?? memory.secrets[table.key(id)] ?? tombstone
                last.modified = max(last.modified, modified)
                memory.secrets[table.key(id)] = deletion(of: last, now: tombstone.modified)
                memory.orphans[table.key(id)] = nil
                saved[id] = nil
            } catch { pass.fail(error) }
        }
    }

    // MARK: - Staré tunely

    /// Založí tunely, které mají připojení z minulé verze v sobě, a teprve potom jejich soubory přepíše. Co se nepovede, zkusí se
    /// znovu po příštím spuštění.
    private func convertOldTunnels() {
        // Neúplný tunel nejde založit, tak ať o něm aspoň zůstane záznam v souboru.
        for (id, tunnel) in profiles.oldTunnels where tunnel.isWellFormed {
            do {
                _ = try add(oldTunnel: tunnel)
                try profiles.finishConversion(id)
            } catch {}
        }
    }

    /// Převod není úprava uživatele. Tunel, který už zařízení jednou znalo, tedy nevrací, ani když ho někdo smazal.
    /// - Returns: Jestli přibyl.
    private func add(oldTunnel tunnel: SavedTunnel) throws -> Bool {
        guard tunnel.isWellFormed, tunnels[tunnel.id] == nil, memory.tunnels[tunnel.id.uuidString] == nil,
              !tunnels.unreadableIDs.contains(tunnel.id) else { return false }
        try tunnels.write(tunnel, modified: .converted)
        return true
    }

    /// Heslo, které má připojení k Macu uložené pro SSH, je z doby, kdy byl tunel v něm, nebo ho tam uložilo zařízení se starší
    /// verzí. Přesune ho k tunelu, když tam žádné není nebo je starší, a teprve potom ho z připojení odebere. Heslo k jinému
    /// serveru nebo účtu nechá být.
    private func moveOldTunnelPasswords() {
        let users = profiles.profiles.filter { $0.kind == .macScreenSharing && $0.sshTunnel != nil }
        guard !users.isEmpty else { return }
        let table = passwords.table(.ssh)
        guard let saved = try? table.versions() else { return }
        func age(_ id: UUID) -> Int64 { saved[id].map { $0.stamp?.modified ?? time($0.modified) } ?? 0 }
        for (id, users) in Dictionary(grouping: users.filter { saved[$0.id] != nil }, by: \.sshTunnel) {
            guard let tunnel = id.flatMap({ tunnels[$0] }), tunnel.login.flatMap({ logins[$0] }) == nil else { continue }
            do {
                let old = try users.compactMap { user in
                    try passwords.credentials(for: user.id, kind: .ssh).flatMap { tunnel.accepts($0, kind: .ssh) ? (user.id, $0) : nil }
                }
                guard let (source, password) = old.max(by: { age($0.0) < age($1.0) }) else { continue }
                // Heslo k podobě tunelu, která sem ještě nedorazila.
                if saved[tunnel.id] != nil, try passwords.credentials(for: tunnel, kind: .ssh) == nil { continue }
                let isNewer = saved[tunnel.id] != nil
                    ? age(source) > age(tunnel.id) : memory.secrets[table.key(tunnel.id)].map { !$0.isDeleted || $0.modified < age(source) } ?? true
                if isNewer {
                    // S časem, kdy ho uživatel opravdu uložil, aby nepřebilo novější z jiného zařízení.
                    let stamp = saved[source]?.stamp ?? SyncStamp(modified: age(source), device: memory.device)
                    try table.write(SyncedPassword(id: tunnel.id, username: password.username, password: password.password, server: password.server), stamp)
                }
                for (user, _) in old { try passwords.discard(for: user, kind: .ssh) }
            } catch { continue }
        }
    }

    private func cloudRecords<Item: StoredItem>(_ prefix: String, _ pass: Pass) -> [UUID: SyncEngine.Cloud<Item>] {
        var cloud: [UUID: SyncEngine.Cloud<Item>] = [:]
        for (key, data) in pass.entries where key.hasPrefix(prefix) {
            // Klíč v jiném tvaru nikdo z nás nezapsal.
            guard let id = UUID(uuidString: String(key.dropFirst(prefix.count))), key == prefix + id.uuidString else { continue }
            do {
                let record = try JSONDecoder().decode(SyncRecord<Item>.self, from: data)
                cloud[id] = record.item == nil || record.item?.id == id ? .record(record) : .unreadable
            } catch {
                cloud[id] = (error as? ProfileStoreError)?.isNewer(id) == true ? .newer : .unreadable
            }
        }
        return cloud
    }

    private static func newer<Item>(_ cloud: [UUID: SyncEngine.Cloud<Item>]) -> [UUID] {
        cloud.compactMap { id, entry in if case .newer = entry { id } else { nil } }
    }

    /// Uloží výsledek do zařízení a připraví zápisy na iCloud. Co se nepodařilo uložit, si zařízení nesmí pamatovat jako
    /// hotové ani poslat: starý obsah by příště vypadal jako nová úprava.
    private func apply<Item: StoredItem>(
        _ outcome: inout SyncEngine.Outcome<Item>, _ prefix: String, _ pass: inout Pass,
        write: (SyncRecord<Item>, Item) throws -> Void, delete: (UUID) throws -> Void
    ) -> (changed: Set<UUID>, deleted: Set<UUID>, failed: Set<UUID>) {
        var changed: Set<UUID> = [], deleted: Set<UUID> = [], failed: Set<UUID> = []
        for record in outcome.localWrites {
            guard let item = record.item else { continue }
            do {
                try write(record, item)
                changed.insert(item.id)
            } catch {
                failed.insert(item.id)
                pass.fail(error)
            }
        }
        for id in outcome.localDeletes {
            do {
                try delete(id)
                deleted.insert(id)
            } catch {
                failed.insert(id)
                pass.fail(error)
            }
        }
        let encoder = JSONEncoder()
        encoder.outputFormatting = .sortedKeys
        for (id, record) in outcome.cloudWrites where !failed.contains(id) {
            if let data = try? encoder.encode(record) { pass.writes[prefix + id.uuidString] = data }
        }
        return (changed, deleted, failed)
    }

    private func show(_ new: State) {
        if state != new { state = new }
    }

    private static func isUnavailable(_ error: any Error) -> Bool { (error as? KeychainError)?.status == errSecMissingEntitlement }

    private func time(_ date: Date) -> Int64 { Int64(max(0, min(date.timeIntervalSince1970 * 1000, 4e12))) }

    private func saveMemory() -> String? {
        guard memory != savedMemory else { return nil }
        do {
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try JSONEncoder().encode(memory).write(to: file, options: .atomic)
            savedMemory = memory
            return nil
        } catch {
            return error.localizedDescription
        }
    }
}
