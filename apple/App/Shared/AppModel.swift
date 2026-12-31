import Foundation
import Observation
import RemoteKit
import SwiftUI

/// Profily, otevřené relace a úložiště společné pro celou aplikaci.
@Observable
final class AppModel {
    let profiles: ProfileStore
    let folders: FolderStore
    let sync: SyncModel
    private(set) var sessions: [UUID: any RemoteConnection] = [:]
    /// Relace přes celou obrazovku (iPhone a iPad).
    var presented: Presented?
    /// Chyba, která nepatří žádnému otevřenému oknu. Seznam ji ukáže, až bude mít volno, a pak ji odtud smaže.
    var errorMessage: String?
    /// Soubor s připojeními, který uživatel otevřel. Seznam ho ukáže, až bude mít volno.
    var openedFile: OpenedFile?
    /// Importované SSH klíče, bez tajných částí.
    private(set) var sshKeys: [SSHKeyInfo] = []

    struct Presented: Identifiable { let id: UUID }

    @ObservationIgnored let secrets: any SecretStore
    @ObservationIgnored private let hostKeys: HostKeyFileStore
    @ObservationIgnored private let deviceKeys: any DeviceKeyStore
    @ObservationIgnored private let importedKeys: any SSHKeyStore
    @ObservationIgnored let pasteboard = SystemPasteboard()

    convenience init() {
        #if DEBUG
        if let directory = TestSupport.dataDirectory {
            let keychain = InMemoryKeychain()
            self.init(
                profiles: ProfileStore(directory: directory.appending(path: "Profiles")), folders: FolderStore(directory: directory.appending(path: "Folders")),
                keychain: keychain, deviceKeys: InMemoryDeviceKeyStore(), hostKeys: directory.appending(path: "known-hosts.json"),
                syncMemory: directory.appending(path: "sync.json"), defaults: UserDefaults(suiteName: "cz.elvisek.remoteapps.test")!
            )
            if let host = TestSupport.remoteHost { TestSupport.changeRemotely(self, CloudStore(keychain: keychain), host: host) }
            return
        }
        #endif
        self.init(
            profiles: ProfileStore(directory: ProfileStore.defaultDirectory()), folders: FolderStore(directory: FolderStore.defaultDirectory()),
            keychain: SystemKeychain(), deviceKeys: KeychainDeviceKeyStore(), hostKeys: HostKeyFileStore.defaultFile(),
            syncMemory: SyncModel.defaultFile(), defaults: .standard
        )
    }

    /// - Parameter keychain: Hesla a importované klíče v zařízení a záznamy synchronizace. Klíč zařízení mezi nimi není.
    private init(
        profiles: ProfileStore, folders: FolderStore, keychain: any KeychainBackend, deviceKeys: any DeviceKeyStore, hostKeys: URL,
        syncMemory: URL, defaults: UserDefaults
    ) {
        let secrets = KeychainSecretStore(keychain: keychain), importedKeys = KeychainSSHKeyStore(keychain: keychain)
        self.profiles = profiles
        self.folders = folders
        self.secrets = secrets
        self.importedKeys = importedKeys
        self.deviceKeys = deviceKeys
        self.hostKeys = HostKeyFileStore(file: hostKeys)
        sync = SyncModel(
            profiles: profiles, folders: folders, passwords: secrets, keys: importedKeys, cloud: CloudStore(keychain: keychain),
            defaults: defaults, file: syncMemory
        )
        sync.onRemoteChange = { [weak self] changes in
            guard let self else { return }
            // Relace připojení, které smazalo jiné zařízení, zůstává, dokud ji uživatel nezavře. Kvůli názvu nebo složce
            // nemá smysl zahodit výpis terminálu ani důvod, proč skončila.
            renewIdleSessions(changes.changedProfiles.filter { id in
                guard let session = self.sessions[id], let profile = self.profiles[id] else { return false }
                return !session.profile.connects(like: profile)
            })
            if changes.secrets { refreshKeys() }
        }
        sync.start()
        reloadKeys()
        #if os(macOS)
        // Scéna je na Macu aktivní, i když je v popředí jiná aplikace, takže popředí ohlásí jen tohle, i to první po spuštění.
        for (name, isActive) in [(NSApplication.didBecomeActiveNotification, true), (NSApplication.didResignActiveNotification, false)] {
            NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.sync.setActive(isActive) }
            }
        }
        #endif
    }

    /// Relace pro profil: běžící, nebo nová.
    func session(for id: UUID) -> (any RemoteConnection)? {
        if let session = sessions[id], session.isBusy || session.profile == profiles[id] { return session }
        // Připojení mohlo smazat jiné zařízení, otevřená relace pak dožije se svými údaji.
        guard let profile = profiles[id] else { return sessions[id] }
        if let old = sessions[id] { Task { await old.close() } }
        let services = SessionServices(secrets: secrets, hostKeys: hostKeys, deviceKeys: deviceKeys, importedKeys: importedKeys)
        let session: any RemoteConnection = profile.kind == .ssh
            ? TerminalModel(profile: profile, services: services)
            : SessionModel(profile: profile, services: services, pasteboard: pasteboard)
        sessions[id] = session
        return session
    }

    func closeSession(_ id: UUID) {
        guard let session = sessions.removeValue(forKey: id) else { return }
        if presented?.id == id { presented = nil }
        // Heslo zadané až po smazání připojení by v Klíčence zůstalo navždy.
        if profiles[id] == nil { try? secrets.deleteAll(for: id) }
        Task { await session.close() }
    }

    func isConnected(_ id: UUID) -> Bool { sessions[id]?.isBusy ?? false }

    /// - Parameter original: Podoba, ze které vyšel editor. Mezitím mohlo připojení změnit jiné zařízení a jeho změny se nesmí
    ///   vrátit zpátky.
    func save(_ profile: ConnectionProfile, editedFrom original: ConnectionProfile? = nil) throws {
        var profile = profile
        if let original, let current = profiles[profile.id], current != original { profile = profile.rebased(from: original, onto: current) }
        try profiles.save(profile, discardingFrom: secrets)
        renewIdleSessions([profile.id])
    }

    /// Okna s nepřipojenou relací hned přejdou na nové údaje. Běžící relace se nechá být.
    private func renewIdleSessions(_ changed: some Sequence<UUID>) {
        for id in changed where profiles[id] != nil && sessions[id].map({ !$0.isBusy }) == true { _ = session(for: id) }
    }

    func move(_ profile: ConnectionProfile, to folder: UUID?) {
        guard var profile = profiles[profile.id], profile.folder != folder else { return }
        profile.folder = folder
        attempt { try save(profile) }
    }

    /// Složka, ve které se připojení ukazuje. Údaj o smazané složce v něm zůstává.
    func folder(of profile: ConnectionProfile) -> ConnectionFolder? { profile.folder.flatMap { folders[$0] } }

    func save(_ folder: ConnectionFolder) throws { try folders.save(folder) }

    /// Připojení ze složky zůstanou.
    func delete(_ folder: ConnectionFolder) { attempt { try folders.delete(folder.id) } }

    // MARK: - Export a import

    /// Načte soubor vybraný v aplikaci nebo otevřený ze Souborů, Finderu a AirDropu.
    func open(_ url: URL) {
        guard url.isFileURL else { return }
        Task {
            do {
                openedFile = try await OpenedFile.read(url)
                if let id = presented?.id { sessions[id]?.notice = "Soubor s připojeními se otevře, až relaci zavřeš." }
            } catch {
                // Hláška ze seznamu by čekala, až uživatel relaci zavře.
                if let id = presented?.id, let session = sessions[id] { session.notice = error.localizedDescription } else { errorMessage = error.localizedDescription }
            }
        }
    }

    func makeExport(includesSecrets: Bool) throws -> ConnectionExport {
        try ConnectionExport(profiles: profiles, folders: folders, secrets: secrets, keys: importedKeys, includesSecrets: includesSecrets)
    }

    func preview(_ file: ConnectionImport, overwriting: Bool) throws -> ImportPreview { try file.preview(overwriting: overwriting, into: importTarget) }

    /// Uloží obsah souboru. Relace, která zrovna běží, pokračuje se starými údaji.
    func apply(_ file: ConnectionImport, overwriting: Bool) -> ImportResult {
        defer {
            renewIdleSessions(sessions.keys.map { $0 })
            refreshKeys()
        }
        return file.apply(overwriting: overwriting, into: importTarget)
    }

    private var importTarget: ImportTarget { ImportTarget(profiles: profiles, folders: folders, secrets: secrets, keys: importedKeys) }

    // MARK: - Klíče a hesla

    /// Hesla a importované klíče se posílají i na ostatní zařízení.
    var syncsSecrets: Bool { sync.isEnabled }

    func delete(_ profile: ConnectionProfile) {
        closeSession(profile.id)
        attempt {
            try secrets.deleteAll(for: profile.id)
            try profiles.delete(profile.id)
        }
    }

    func forgetPasswords(_ profile: ConnectionProfile) throws {
        sessions[profile.id]?.forgetCredentials()
        try secrets.deleteAll(for: profile.id)
    }

    /// Řádek s veřejným klíčem tohoto zařízení pro server.
    func publicKeyLine() throws -> String { try deviceKeys.key().authorizedKeysLine(comment: "RemoteApps-\(Self.deviceName)") }

    func importKey(_ key: ImportedSSHKey) throws {
        try importedKeys.add(key)
        reloadKeys()
    }

    /// Smaže klíč ze zařízení, se synchronizací i z ostatních. Připojení, která ho používala, se vrátí k heslu, pokud se klíč
    /// nevrátí po zapnutí synchronizace.
    func deleteKey(_ key: SSHKeyInfo) throws {
        defer { reloadKeys() }
        let switched = sync.profilesLosingKey(key.id)
        try importedKeys.delete(key.id)
        // Otevřený terminál drží klíč v paměti pro obnovení spojení.
        for session in sessions.values where session.profile.importedKey == key.id { (session as? TerminalModel)?.forgetImportedKey() }
        for profile in switched {
            try profiles.save(profile)
            renewIdleSessions([profile.id])
        }
    }

    func profiles(using key: SSHKeyInfo) -> [ConnectionProfile] { profiles.profiles.filter { $0.importedKey == key.id } }

    private func reloadKeys() { attempt { sshKeys = try importedKeys.keys() } }

    /// Bez hlášky: nikdo o nic nežádal a seznam, který už tu je, stačí.
    private func refreshKeys() {
        if let keys = try? importedKeys.keys(), keys != sshKeys { sshKeys = keys }
    }

    private static var deviceName: String {
        #if os(macOS)
        Host.current().localizedName ?? "Mac"
        #else
        UIDevice.current.name
        #endif
    }

    func forgetHostKey(_ profile: ConnectionProfile) async throws {
        if let server = profile.identityServer { try await hostKeys.forget(server) }
    }

    private func attempt(_ work: () throws -> Void) {
        do { try work() } catch { errorMessage = error.localizedDescription }
    }
}
