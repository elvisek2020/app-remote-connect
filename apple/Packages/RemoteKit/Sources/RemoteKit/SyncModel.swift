import Foundation
import Observation
import Security

/// Synchronizace připojení, složek, hesel a importovaných SSH klíčů mezi zařízeními se stejným účtem iCloudu.
///
/// Všechno jde přes Klíčenku na iCloudu (`CloudStore`). Aplikace čte vždycky jen to, co je v zařízení; synchronizace obojí
/// slučuje. Klíč zařízení a schválené klíče serverů se nesynchronizují. Zapíná se na každém zařízení zvlášť. Zapnutí sloučí,
/// co je tady a na iCloudu; vypnutí nic nemaže a co uživatel smaže s vypnutou synchronizací, to se po zapnutí z iCloudu vrátí.
///
/// Klíčenka změny neohlašuje, takže se slučuje po spuštění, při návratu do aplikace, po každé změně tady a pravidelně, dokud
/// je aplikace v popředí.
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
        /// Přibyly, změnily se nebo zmizely nějaké klíče nebo hesla.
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
    /// Zavolá se po uložení změn z iCloudu.
    @ObservationIgnored public var onRemoteChange: ((Changes) -> Void)?

    @ObservationIgnored private let profiles: ProfileStore
    @ObservationIgnored private let folders: FolderStore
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
        /// Hesla a SSH klíče podle klíče záznamu, jen značky verzí.
        var secrets: [String: SyncStamp] = [:]
        /// Hesla novější než smazání svého připojení a odkdy tu bez něj jsou.
        var orphans: [String: Int64] = [:]
    }

    /// Rozpracované sloučení.
    private struct Pass {
        let entries: [String: Data]
        let time: Int64
        /// Co zapsat na iCloud.
        var writes: [String: Data] = [:]
        var changes = Changes()
        var problem: String?

        mutating func fail(_ error: any Error) { problem = problem ?? error.localizedDescription }
    }

    private static let enabledSetting = "sync.enabled"
    private static let orphanPatience: Int64 = 24 * 3600 * 1000

    /// - Parameters:
    ///   - passwords: Tytéž instance, které používají relace a seznam klíčů. Ze svých změn je synchronizace pozná.
    ///   - interval: Jak často se v popředí hledají změny z jiných zařízení.
    public init(
        profiles: ProfileStore, folders: FolderStore, passwords: KeychainSecretStore, keys: KeychainSSHKeyStore, cloud: CloudStore,
        defaults: UserDefaults, file: URL, interval: Duration = .seconds(30), now: @escaping () -> Date = { .now }
    ) {
        self.profiles = profiles
        self.folders = folders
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

    /// Naváže na minulé spuštění. Volá se jednou po startu; s vypnutou synchronizací nic nedělá a na Klíčenku nesahá.
    public func start() {
        guard isEnabled else { return }
        profiles.onEvent = { [weak self] in self?.storeChanged($0, \.profiles) }
        folders.onEvent = { [weak self] in self?.storeChanged($0, \.folders) }
        passwords.changes.observe { [weak self] in self?.secretChanged($0) }
        keys.changes.observe { [weak self] in self?.secretChanged($0) }
        merge()
        updatePolling()
    }

    /// Přestane slučovat. Zapnutá synchronizace zůstane zapnutá pro příští spuštění.
    public func stop() {
        scheduled?.cancel()
        scheduled = nil
        profiles.onEvent = nil
        folders.onEvent = nil
        passwords.changes.observe(nil)
        keys.changes.observe(nil)
        show(.off)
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
    public func deletionReach(key id: UUID) -> DeletionReach { reach(secret: keys.table.key(id)) }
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

    /// Připojení, která po smazání klíče přejdou na heslo, už v nové podobě. Když se klíč po zapnutí synchronizace vrátí, nejsou
    /// to žádná: jejich úprava by přepnula i ostatní zařízení, která klíč mají.
    public func profilesLosingKey(_ id: UUID) -> [ConnectionProfile] {
        guard deletionReach(key: id) != .untilTurnedOn else { return [] }
        return profiles.profiles.filter { $0.importedKey == id }.map {
            var profile = $0
            profile.sshLoginMethod = .password
            return profile
        }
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
        defer { isApplying = false }
        // Složky dřív, ať se připojení hned zařadí, a připojení dřív než hesla, ať je vidět, která už žádné nemají.
        _ = mergeFiles("folder.", \.folders, local: folders.folders, locked: folders.unreadableIDs, files: folders.files, &pass,
                       write: { try self.folders.write($0, modified: $1) }, delete: { try self.folders.delete($0) })
        (pass.changes.changedProfiles, pass.changes.deletedProfiles) = mergeFiles(
            "profile.", \.profiles, local: profiles.profiles, locked: profiles.unreadableIDs, files: profiles.files, &pass,
            write: { try self.profiles.write($0, modified: $1) }, delete: { try self.profiles.delete($0) }
        )
        for kind in SecretKind.allCases { mergeSecrets(passwords.table(kind), &pass) }
        mergeSecrets(keys.table, &pass)
        // Nejdřív paměť: po pádu se zápis na iCloud zopakuje, kdežto bez ní by se vlastní zápis bral jako cizí.
        if let problem = saveMemory() { pass.problem = pass.problem ?? problem }
        upload(&pass)
        show(pass.problem.map { .failed($0) } ?? .on)
        if pass.changes != Changes() { onRemoteChange?(pass.changes) }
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
        let known = Dictionary(memory[keyPath: records].compactMap { key, record in UUID(uuidString: key).map { ($0, record) } }) { $1 }
        var outcome = SyncEngine.merge(
            local: Dictionary(uniqueKeysWithValues: local.map {
                ($0.id, SyncEngine.Local(item: $0, modified: files.modified($0.id).map(self.time) ?? pass.time))
            }),
            // Co by ostatní zařízení odmítla, to se neposílá.
            locked: locked.union(local.filter { !$0.isWellFormed }.map(\.id)),
            known: known, cloud: cloudRecords(prefix, pass), now: pass.time, device: memory.device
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

    /// Smaže hesla k připojením, která smazalo jiné zařízení. Náhrobek dostane co nejstarší čas, aby nesmazal heslo, které
    /// někdo mezitím uložil k obnovenému připojení. Heslo změněného připojení zůstává: patří ke svému serveru a jinému se
    /// nepošle, kdežto smazáním by zmizelo i to, které jiné zařízení právě uložilo k nové adrese.
    ///
    /// Heslo novější než smazání den počká: připojení mohl někdo obnovit nebo upravit a jen to sem ještě nedorazilo.
    private func dropOrphans<Item>(_ table: SecretTable<Item>, _ saved: inout [UUID: KeychainItems.Item], _ pass: inout Pass) {
        let waiting = memory.orphans.filter { $0.key.hasPrefix(table.prefix) }
        for key in waiting.keys { memory.orphans[key] = nil }
        for (id, version) in saved where profiles[id] == nil {
            guard let tombstone = memory.profiles[id.uuidString], tombstone.item == nil else { continue }
            let modified = version.stamp?.modified ?? time(version.modified)
            if modified > tombstone.modified {
                let since = min(waiting[table.key(id)] ?? pass.time, pass.time)
                memory.orphans[table.key(id)] = since
                if pass.time - since < Self.orphanPatience { continue }
            }
            do {
                try table.items.delete(id.uuidString)
                var last = version.stamp ?? memory.secrets[table.key(id)] ?? SyncStamp(tombstone)
                last.modified = max(last.modified, modified)
                memory.secrets[table.key(id)] = deletion(of: last, now: tombstone.modified)
                memory.orphans[table.key(id)] = nil
                saved[id] = nil
            } catch { pass.fail(error) }
        }
    }

    private func cloudRecords<Item: StoredItem>(_ prefix: String, _ pass: Pass) -> [UUID: SyncEngine.Cloud<Item>] {
        var cloud: [UUID: SyncEngine.Cloud<Item>] = [:]
        for (key, data) in pass.entries where key.hasPrefix(prefix) {
            // Klíč v jiném tvaru nikdo z nás nezapsal.
            guard let id = UUID(uuidString: String(key.dropFirst(prefix.count))), key == prefix + id.uuidString else { continue }
            let record = try? JSONDecoder().decode(SyncRecord<Item>.self, from: data)
            cloud[id] = record.flatMap { $0.item == nil || $0.item?.id == id ? .record($0) : nil } ?? .unreadable
        }
        return cloud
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
