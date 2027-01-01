import Foundation
import Observation
import RemoteKit
import SwiftUI

/// Profily, otevřené relace a úložiště společné pro celou aplikaci.
@Observable
final class AppModel {
    let profiles: ProfileStore
    let folders: FolderStore
    let logins: LoginStore
    let tunnels: TunnelStore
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
        if let directory = TestSupport.dataDirectory, let defaults = TestSupport.defaults {
            let keychain = InMemoryKeychain()
            self.init(
                profiles: ProfileStore(directory: directory.appending(path: "Profiles")), folders: FolderStore(directory: directory.appending(path: "Folders")),
                logins: LoginStore(directory: directory.appending(path: "Logins")), tunnels: TunnelStore(directory: directory.appending(path: "Tunnels")),
                keychain: keychain, deviceKeys: InMemoryDeviceKeyStore(), hostKeys: directory.appending(path: "known-hosts.json"),
                syncMemory: directory.appending(path: "sync.json"), defaults: defaults
            )
            if let host = TestSupport.remoteHost { TestSupport.changeRemotely(self, CloudStore(keychain: keychain), host: host) }
            return
        }
        #endif
        self.init(
            profiles: ProfileStore(directory: ProfileStore.defaultDirectory()), folders: FolderStore(directory: FolderStore.defaultDirectory()),
            logins: LoginStore(directory: LoginStore.defaultDirectory()), tunnels: TunnelStore(directory: TunnelStore.defaultDirectory()),
            keychain: SystemKeychain(), deviceKeys: KeychainDeviceKeyStore(), hostKeys: HostKeyFileStore.defaultFile(),
            syncMemory: SyncModel.defaultFile(), defaults: .standard
        )
    }

    /// - Parameter keychain: Hesla a importované klíče v zařízení a záznamy synchronizace. Klíč zařízení mezi nimi není.
    private init(
        profiles: ProfileStore, folders: FolderStore, logins: LoginStore, tunnels: TunnelStore, keychain: any KeychainBackend,
        deviceKeys: any DeviceKeyStore, hostKeys: URL, syncMemory: URL, defaults: UserDefaults
    ) {
        let secrets = KeychainSecretStore(keychain: keychain), importedKeys = KeychainSSHKeyStore(keychain: keychain)
        self.profiles = profiles
        self.folders = folders
        self.logins = logins
        self.tunnels = tunnels
        self.secrets = secrets
        self.importedKeys = importedKeys
        self.deviceKeys = deviceKeys
        self.hostKeys = HostKeyFileStore(file: hostKeys)
        sync = SyncModel(
            profiles: profiles, folders: folders, logins: logins, tunnels: tunnels, passwords: secrets, keys: importedKeys,
            cloud: CloudStore(keychain: keychain), defaults: defaults, file: syncMemory
        )
        sync.onRemoteChange = { [weak self] changes in
            guard let self else { return }
            renewIdleSessions(changes.access ? Set(sessions.keys) : changes.changedProfiles)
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

    /// Všechno uložené a úpravy, které sahají na víc míst najednou.
    var library: ConnectionLibrary {
        ConnectionLibrary(profiles: profiles, folders: folders, logins: logins, tunnels: tunnels, secrets: secrets, keys: importedKeys)
    }

    /// Složky a připojení, jak se mají ukázat.
    var tree: ConnectionTree { library.tree }

    /// Relace pro profil: běžící, nebo nová.
    func session(for id: UUID) -> (any RemoteConnection)? {
        if let session = sessions[id], session.isBusy || (session.profile == profiles[id] && session.access == library.access(for: session.profile)) { return session }
        // Připojení mohlo smazat jiné zařízení, otevřená relace pak dožije se svými údaji.
        guard let profile = profiles[id] else { return sessions[id] }
        if let old = sessions[id] { Task { await old.close() } }
        let services = SessionServices(
            secrets: secrets, hostKeys: hostKeys, deviceKeys: deviceKeys, importedKeys: importedKeys,
            access: { [weak self] in self?.library.access(for: $0) ?? ConnectionAccess($0) }
        )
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

    // MARK: - Připojení

    /// - Parameter original: Podoba, ze které vyšel editor. Mezitím mohlo připojení změnit jiné zařízení a jeho změny se nesmí
    ///   vrátit zpátky.
    func save(_ profile: ConnectionProfile, editedFrom original: ConnectionProfile? = nil) throws {
        try library.save(profile, editedFrom: original)
        // Okno má hned ukázat i nový název.
        if sessions[profile.id]?.isBusy == false { _ = session(for: profile.id) }
    }

    /// Okna s nepřipojenou relací, která by se teď připojila jinak, přejdou na nové údaje. Běžící relace se nechá být. Kvůli
    /// názvu nebo složce nemá smysl zahodit výpis terminálu ani důvod, proč skončila. Relace připojení, které smazalo jiné
    /// zařízení, zůstává, dokud ji uživatel nezavře.
    private func renewIdleSessions(_ changed: some Sequence<UUID>) {
        for id in changed {
            guard let profile = profiles[id], let session = sessions[id], !session.isBusy,
                  !session.profile.connects(like: profile) || session.access != library.access(for: profile) else { continue }
            _ = self.session(for: id)
        }
    }

    /// Kopie připojení pro editor. Uloží ji až `save(copy:of:)`.
    func copy(of profile: ConnectionProfile) -> ConnectionProfile { library.copy(of: profile) }

    /// Uloží kopii hned za originál, i s heslem, pokud jí po úpravě pořád patří.
    func save(copy: ConnectionProfile, of original: UUID) throws { try library.save(copy: copy, of: original) }

    func setFavorite(_ isFavorite: Bool, _ profile: ConnectionProfile) {
        guard var profile = profiles[profile.id], profile.isFavorite != isFavorite else { return }
        profile.isFavorite = isFavorite
        store([profile])
    }

    /// Přesun na konec složky, nil je bez složky.
    func move(_ profile: ConnectionProfile, to folder: UUID?) { store(tree.moving(profile: profile.id, to: folder)) }
    /// Přesun vedle jiného připojení, i do jeho složky.
    func move(profile id: UUID, _ placement: Placement) { store(tree.moving(profile: id, placement)) }
    /// O jedno místo mezi sousedy. Jestli to jde, řekne `tree.canMove(profile:up:)`.
    func move(profile id: UUID, up: Bool) { store(tree.moving(profile: id, up: up)) }
    func sortProfiles(in folder: UUID?) { store(tree.sortingProfiles(in: folder)) }

    private func store(_ changed: [ConnectionProfile]) { attempt { try library.store(changed) } }

    // MARK: - Složky

    /// Složka, ve které se připojení ukazuje. Údaj o smazané složce v něm zůstává.
    func folder(of profile: ConnectionProfile) -> ConnectionFolder? { profile.folder.flatMap { folders[$0] } }

    /// Uloží složku i s umístěním z editoru. Kam se nevejde, tam ji neuloží a vyhodí chybu.
    func save(_ folder: ConnectionFolder, editedFrom original: ConnectionFolder? = nil) throws { try library.save(folder, editedFrom: original) }

    /// Přesun na konec jiné složky, nil je nejvyšší úroveň. Jestli se tam vejde, řekne `tree.canMove(folder:to:)`.
    func move(folder id: UUID, to parent: UUID?) { store(tree.moving(folder: id, to: parent)) }
    /// Přesun vedle jiné složky, i pod její nadřazenou.
    func move(folder id: UUID, _ placement: Placement) { store(tree.moving(folder: id, placement)) }
    func move(folder id: UUID, up: Bool) { store(tree.moving(folder: id, up: up)) }
    func sortFolders(in parent: UUID?) { store(tree.sortingFolders(in: parent)) }

    private func store(_ changed: [ConnectionFolder]?) {
        attempt {
            guard let changed else { throw ProfileStoreError.folderDepth }
            try library.store(changed)
        }
    }

    /// Obsah složky přejde do nadřazené, nebo na nejvyšší úroveň.
    func delete(_ folder: ConnectionFolder) { attempt { try library.delete(folder: folder.id) } }

    // MARK: - Přístupové údaje

    func users(of login: AccessLogin) -> LoginUsers { library.users(ofLogin: login.id) }

    func hasPassword(_ login: AccessLogin) -> Bool { (try? library.hasPassword(login)) ?? false }

    /// - Parameter password: Nové heslo z editoru. `keep` platí i při změně jména, protože editor ukazuje i pole pro heslo.
    func save(_ login: AccessLogin, password: PasswordEdit = .keep, editedFrom original: AccessLogin? = nil) throws {
        try library.save(login, password: password, editedFrom: original)
        if case .keep = password {} else { forgetInSessions { $0.login == login.id } }
        renewIdleSessions(Array(sessions.keys))
    }

    /// Kdo údaje používal, dostane jejich jméno a na heslo se aplikace zeptá.
    func delete(_ login: AccessLogin) throws {
        forgetInSessions { $0.login == login.id }
        defer { renewIdleSessions(Array(sessions.keys)) }
        try library.delete(login: login.id, returns: sync.deletionReach(login: login.id) == .untilTurnedOn)
    }

    /// Skupiny vlastních údajů u připojení a tunelů, ze kterých jdou udělat společné. Hesla v nich nejsou.
    func loginProposals() throws -> [LoginProposal] { try library.loginProposals() }

    func takeOver(_ proposals: [LoginProposal]) -> TakeoverResult {
        defer { renewIdleSessions(Array(sessions.keys)) }
        return library.takeOver(proposals)
    }

    // MARK: - SSH tunely

    func users(of tunnel: SavedTunnel) -> [ConnectionProfile] { library.users(ofTunnel: tunnel.id) }

    func hasPassword(_ tunnel: SavedTunnel) -> Bool { (try? library.hasPassword(tunnel)) ?? false }

    func save(_ tunnel: SavedTunnel, editedFrom original: SavedTunnel? = nil) throws {
        try library.save(tunnel, editedFrom: original)
        renewIdleSessions(Array(sessions.keys))
    }

    /// Připojení, která ho používala, se nepřipojí, dokud v nich uživatel nevybere jiný.
    func delete(_ tunnel: SavedTunnel) throws {
        forgetInSessions(tunnel: tunnel.id)
        defer { renewIdleSessions(Array(sessions.keys)) }
        try library.delete(tunnel: tunnel.id)
    }

    func forgetPassword(of tunnel: SavedTunnel) throws {
        forgetInSessions(tunnel: tunnel.id)
        try library.forgetPassword(ofTunnel: tunnel.id)
    }

    func forgetHostKey(of tunnel: SavedTunnel) async throws { try await hostKeys.forget(tunnel.endpoint) }

    /// Relace, které heslo drží v paměti, se příště zeptají, nebo vezmou to nově uložené.
    private func forgetInSessions(tunnel: UUID? = nil, _ isAffected: (ConnectionAccess.Account) -> Bool = { _ in false }) {
        for session in sessions.values {
            let access = session.access
            if isAffected(access.account) || access.tunnel.map({ $0.id == tunnel || isAffected($0.account) }) == true { session.forgetCredentials() }
        }
    }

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
        try ConnectionExport(library, includesSecrets: includesSecrets)
    }

    func preview(_ file: ConnectionImport, overwriting: Bool) throws -> ImportPreview { try file.preview(overwriting: overwriting, into: library) }

    /// Uloží obsah souboru. Relace, která zrovna běží, pokračuje se starými údaji.
    func apply(_ file: ConnectionImport, overwriting: Bool) -> ImportResult {
        defer {
            renewIdleSessions(sessions.keys.map { $0 })
            refreshKeys()
        }
        return file.apply(overwriting: overwriting, into: library)
    }

    // MARK: - Klíče a hesla

    /// Hesla a importované klíče se posílají i na ostatní zařízení.
    var syncsSecrets: Bool { sync.isEnabled }

    func delete(_ profile: ConnectionProfile) {
        closeSession(profile.id)
        attempt { try library.delete(profile: profile.id) }
    }

    /// Zapomene vlastní hesla připojení. Hesla přístupových údajů a tunelu jsou společná a zůstanou.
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

    /// Smaže klíč ze zařízení, se synchronizací i z ostatních. Kdo ho používal, vrátí se k heslu, pokud se klíč nevrátí po
    /// zapnutí synchronizace.
    func deleteKey(_ key: SSHKeyInfo) throws {
        defer { reloadKeys() }
        let switched = sync.losingKey(key.id)
        try importedKeys.delete(key.id)
        // Otevřené spojení drží klíč v paměti pro obnovení.
        for session in sessions.values where [session.access.account.method, session.access.tunnel?.account.method].contains(.importedKey(key.id)) {
            session.forgetImportedKey()
        }
        defer { renewIdleSessions(Array(sessions.keys)) }
        try library.store(switched)
    }

    func users(of key: SSHKeyInfo) -> KeyUsers { library.users(ofKey: key.id) }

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
        if let server = library.access(for: profile).identityServer { try await hostKeys.forget(server) }
    }

    private func attempt(_ work: () throws -> Void) {
        do { try work() } catch { errorMessage = error.localizedDescription }
    }
}
