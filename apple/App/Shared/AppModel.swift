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
    let sharedFolders: SharedFolders
    private(set) var sessions: [UUID: any RemoteConnection] = [:]
    /// Otevřená okna Soubory podle připojení SSH. Běží nezávisle na terminálu.
    private(set) var files: [UUID: FilesModel] = [:]
    /// Relace i okna Soubory, tedy všechno, co je někam přihlášené.
    var connections: [any RemoteConnection] { Array(sessions.values) + Array(files.values) }
    let lock: AppLock
    #if os(iOS)
    let windows = AppWindows()
    #else
    /// Kde jsou otevřené relace a soubory vidět. Vlastní je aplikace, o spojení tohle neříká nic.
    private(set) var tabs = SessionTabs() { didSet { quiet = [] } }
    /// Obsah, který se ukázal nebo vyměnil, aniž by do něj uživatel chtěl psát: šipkou ve stromu nebo po změně z jiného zařízení.
    /// Klávesy nikomu nevezme. Platí do další změny záložek, tu už udělal uživatel.
    @ObservationIgnored private(set) var quiet: Set<SessionTab> = []
    /// Rušení zakrytí zavřených relací, na které konec aplikace ještě počká.
    @ObservationIgnored private var releasedCurtains: Set<Task<Void, Never>> = []
    @ObservationIgnored let tabWindows = TabWindows()
    /// Hlavní okno. Zavřené SwiftUI dál překresluje, obsah záložky ale smí ukázat jen tohle.
    private(set) var mainWindow: ObjectIdentifier?
    /// Na co se hlavní okno ptá, než něco zavře.
    var closingQuestion: ClosingQuestion?

    enum ClosingQuestion: Hashable {
        /// Přenos v záložce ještě běží.
        case tab(SessionTab)
        /// Kolik připojení skončí s oknem.
        case window(Int)
    }
    #endif
    /// Chyba, která nepatří žádnému otevřenému oknu. Seznam ji ukáže, až bude mít volno, a pak ji odtud smaže.
    var errorMessage: String?
    /// Soubor s připojeními, který uživatel otevřel. Seznam ho ukáže, až bude mít volno.
    var openedFile: OpenedFile?
    /// Importované SSH klíče, bez tajných částí.
    private(set) var sshKeys: [SSHKeyInfo] = []

    /// Co si uživatel vyžádal z nabídky nebo zkratkou a patří to seznamu.
    var libraryRequest: LibraryRequest?

    enum LibraryRequest: Hashable { case search, quickConnect }

    @ObservationIgnored let secrets: any SecretStore
    @ObservationIgnored private let hostKeys: HostKeyFileStore
    @ObservationIgnored private let deviceKeys: any DeviceKeyStore
    @ObservationIgnored private let importedKeys: any SSHKeyStore
    @ObservationIgnored let pasteboard = SystemPasteboard()
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private(set) var lockScreen: LockScreen?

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
        self.defaults = defaults
        sharedFolders = SharedFolders(defaults)
        lock = AppLock(options: LockOptions(defaults), verify: OwnerVerifier.ask)
        sync = SyncModel(
            profiles: profiles, folders: folders, logins: logins, tunnels: tunnels, passwords: secrets, keys: importedKeys,
            cloud: CloudStore(keychain: keychain), defaults: defaults, file: syncMemory
        )
        sync.onRemoteChange = { [weak self] changes in
            guard let self else { return }
            sharedFolders.keep(only: self.profiles.profiles)
            renewIdleSessions(changes.access ? Set(sessions.keys) : changes.changedProfiles)
            if changes.secrets { refreshKeys() }
        }
        lockScreen = LockScreen(lock) { [weak self] in self?.connections.contains(where: \.isBusy) ?? false }
        lock.onChange = { [weak self] isLocked in
            guard let self else { return }
            for session in sessions.values { session.setInputBlocked(isLocked) }
            lockScreen?.update()
        }
        #if os(iOS)
        windows.onClose = { [weak self] in self?.closeSession($0) }
        keepAwake()
        #else
        tabWindows.onClose = { [weak self] tab in if let self, tabs.place(of: tab) == .window { close(tab) } }
        tabWindows.onMainClose = { [weak self] in self?.closeTabs() }
        tabWindows.allowsClosingMain = { [weak self] in self?.allowsClosingMain() ?? true }
        #endif
        sync.start()
        reloadKeys()
        #if os(macOS)
        // Scéna je na Macu aktivní, i když je v popředí jiná aplikace, takže popředí ohlásí jen tohle, i to první po spuštění.
        for (name, isActive) in [(NSApplication.didBecomeActiveNotification, true), (NSApplication.didResignActiveNotification, false)] {
            NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.sync.setActive(isActive) }
            }
        }
        NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: nil) { [weak self] _ in
            MainActor.assumeIsolated { self?.releaseCurtains() }
        }
        #endif
    }

    /// Všechno uložené a úpravy, které sahají na víc míst najednou.
    var library: ConnectionLibrary {
        ConnectionLibrary(profiles: profiles, folders: folders, logins: logins, tunnels: tunnels, secrets: secrets, keys: importedKeys)
    }

    /// Složky a připojení, jak se mají ukázat.
    var tree: ConnectionTree {
        #if DEBUG
        TestSupport.treeBuilds += 1
        #endif
        return library.tree
    }

    /// Relace pro profil: běžící, nebo nová.
    func session(for id: UUID) -> (any RemoteConnection)? {
        // Relace rychlého připojení, které už je uložené, by heslo dál neukládala, takže po jejím konci začne nová.
        if let session = sessions[id], session.isBusy || (!session.isTemporary && session.profile == profiles[id] && session.access == library.access(for: session.profile)) { return session }
        // Připojení mohlo smazat jiné zařízení, otevřená relace pak dožije se svými údaji.
        guard let profile = profiles[id] else { return sessions[id] }
        // Odkaz otevírá prohlížeč.
        guard profile.kind != .web else { return nil }
        if let old = sessions[id] { Task { await old.close() } }
        return start(profile, services)
    }

    /// Relace připojení, které není v seznamu ani jinde uložené. Heslo zapomene, jakmile skončí.
    func temporarySession(for profile: ConnectionProfile) -> any RemoteConnection { start(profile, services.temporary()) }

    private var services: SessionServices {
        SessionServices(
            secrets: secrets, hostKeys: hostKeys, deviceKeys: deviceKeys, importedKeys: importedKeys,
            access: { [weak self] in self?.library.access(for: $0) ?? ConnectionAccess($0) },
            // Relace připojení, které smazalo jiné zařízení, dožije se svou volbou.
            skipsServerCheck: { [weak self] in self?.profiles[$0.id]?.skipsServerCheck ?? $0.skipsServerCheck }
        ).choosingPicture(
            wantsSmaller: { [defaults] in Self.smallerPictures(defaults).contains($0.uuidString) },
            keep: { [defaults] id, isSmaller in
                defaults.set(Self.smallerPictures(defaults).filter { $0 != id.uuidString } + (isSmaller ? [id.uuidString] : []), forKey: Self.smallerPicturesKey)
            }
        ).choosingWindows(
            picture: { [defaults] in defaults.string(forKey: PictureSettings.windowsKey).flatMap(WindowsPicture.init) ?? .classic },
            folder: { [sharedFolders] in sharedFolders.folder(of: $0) }, renew: { [sharedFolders] in sharedFolders.set($1, for: $0) }
        )
    }

    /// Připojení, u kterých má Mac posílat menší obraz. Jen v tomto zařízení.
    private static let smallerPicturesKey = "smallerPictures"
    private static func smallerPictures(_ defaults: UserDefaults) -> [String] { defaults.stringArray(forKey: smallerPicturesKey) ?? [] }

    private func start(_ profile: ConnectionProfile, _ services: SessionServices) -> any RemoteConnection {
        let session: any RemoteConnection = profile.kind == .ssh
            ? TerminalModel(profile: profile, services: services)
            : SessionModel(profile: profile, services: services, pasteboard: pasteboard)
        session.setInputBlocked(lock.isLocked)
        #if os(macOS)
        // Může začít i za jinou záložkou. Ukáže ji až její plocha.
        (session as? SessionModel)?.setShown(false)
        #endif
        sessions[profile.id] = session
        return session
    }

    /// Připojené rychlé připojení, které v seznamu ještě není.
    func canAddToList(_ session: any RemoteConnection) -> Bool { session.isTemporary && session.phase == .connected && profiles[session.id] == nil }

    /// Přidá rychlé připojení do seznamu, bez hesla. Relace běží dál.
    func addToList(_ session: any RemoteConnection) {
        guard canAddToList(session) else { return }
        do {
            try library.save(session.profileToSave)
            session.notice = "Připojení je v seznamu. Heslo se neuložilo, příště se na něj aplikace zeptá."
        } catch {
            session.notice = error.localizedDescription
        }
    }

    /// Ukončí relaci. Obrazovky ji jen ukazují, ty to samy nedělají.
    func closeSession(_ id: UUID) {
        #if os(macOS)
        forget(.session(id))
        #endif
        guard let session = sessions.removeValue(forKey: id) else { return }
        #if os(iOS)
        windows.closed(id)
        #endif
        // Sdělení zavřené relace by už nikdo neuviděl.
        if let warning = (session as? SessionModel)?.curtainWarning { errorMessage = warning }
        // Heslo zadané až po smazání připojení by v Klíčence zůstalo navždy. Rychlé připojení tam žádné nemá.
        if profiles[id] == nil, !session.isTemporary { try? secrets.deleteAll(for: id) }
        #if os(macOS)
        // Hned, ne až v úloze: po zavření posledního okna může aplikace skončit dřív, než na ni dojde.
        if let release = (session as? SessionModel)?.releaseCurtain() {
            releasedCurtains.insert(release)
            Task {
                await release.value
                releasedCurtains.remove(release)
            }
        }
        #endif
        Task { await session.close() }
    }

    func isConnected(_ id: UUID) -> Bool { sessions[id]?.isBusy == true || files[id]?.isBusy == true }

    #if os(macOS)
    /// Mac nesmí zůstat zakrytý po aplikaci, která už neběží. Systém na její konec čeká, hlavní vlákno tu smí chvíli stát.
    private func releaseCurtains() {
        let releases = releasedCurtains.union(sessions.values.compactMap { ($0 as? SessionModel)?.releaseCurtain() })
        guard !releases.isEmpty else { return }
        let isDone = DispatchSemaphore(value: 0)
        Task.detached {
            await withTaskGroup { group in for release in releases { group.addTask { await release.value } } }
            isDone.signal()
        }
        _ = isDone.wait(timeout: .now() + 2)
    }

    // MARK: - Záložky a okna

    /// Ukáže relaci nebo soubory. Co už je otevřené, tam taky zůstane, jen se na to přepne. Připojit se musí zvlášť.
    /// - Parameter place: Kam patří nové. Nil je podle volby v Nastavení.
    func show(_ tab: SessionTab, in place: SessionTabs.Place? = nil) {
        switch tabs.open(tab, in: place ?? OpeningPlace.chosen(defaults)) {
        case .window: tabWindows.open(tab)
        case .tab:
            lockScreen?.openLibrary()
            giveKeys(to: tab)
        }
    }

    /// Uživatel chce psát do obsahu záložky nebo okna. Nově ukázaný si klávesy vezme sám, tenhle už vidět být mohl.
    func giveKeys(to tab: SessionTab) {
        quiet.remove(tab)
        switch tab {
        case .session(let id): sessions[id]?.takeFocus()
        case .files(let id): files[id]?.wantsKeys = true
        case .macFiles: break
        }
    }

    func becameMain(_ window: NSWindow) {
        tabWindows.main = window
        if mainWindow != ObjectIdentifier(window) { mainWindow = ObjectIdentifier(window) }
    }

    /// Zavře záložku na přání uživatele. Na rozdělaný přenos se napřed zeptá.
    func requestClose(_ tab: SessionTab) { if endingTransfers(with: tab)?.transfers.isActive == true { closingQuestion = .tab(tab) } else { close(tab) } }

    /// Připojení, která by zavření hlavního okna odpojilo.
    var connectionsInTabs: Int {
        Set(tabs.docked.filter { tab in
            if endingTransfers(with: tab)?.transfers.isActive == true { return true }
            return switch tab {
            case .session(let id): sessions[id]?.isBusy == true
            case .files(let id): files[id]?.isBusy == true
            // Spojení patří relaci, ta může mít vlastní okno.
            case .macFiles: false
            }
        }.map(\.connection)).count
    }

    /// Jestli se hlavní okno smí zavřít hned. Když by to něco odpojilo, zeptá se.
    func allowsClosingMain() -> Bool {
        let count = connectionsInTabs
        if count > 0 { closingQuestion = .window(count) }
        return count == 0
    }

    /// Přenosy v záložkách, které ještě běží.
    var transfersInTabs: [EndingTransfers] { tabs.docked.compactMap(endingTransfers).filter(\.transfers.isActive) }

    /// Připojení, jak ho záložka a strom ukážou. Rychlé připojení v seznamu není.
    func profile(of tab: SessionTab) -> ConnectionProfile? { profiles[tab.connection] ?? sessions[tab.connection]?.profile ?? files[tab.connection]?.profile }

    func status(of tab: SessionTab) -> TabStatus {
        switch tab {
        case .session(let id): sessions[id]?.status ?? .idle
        case .files(let id): files[id]?.status ?? .idle
        case .macFiles(let id):
            (sessions[id] as? SessionModel).map { $0.macFiles.transfers.conflict != nil || $0.macFiles.notice != nil ? .asking : $0.status } ?? .idle
        }
    }

    /// Stav uloženého připojení: jeho relace, a když neběží, tak soubory. Nil, když není otevřené.
    func status(of connection: UUID) -> TabStatus? {
        let open = [sessions[connection]?.status, files[connection]?.status].compactMap { $0 }
        return open.first { ![.idle, .ended, .failed].contains($0) } ?? open.first
    }

    /// Přepne na záložku připojení. Ze dvou záložek téhož připojení nechá tu, která už vidět je.
    /// - Parameter takesKeys: Dá jí i klávesy.
    /// - Returns: False, když žádnou záložku nemá.
    func selectTab(of connection: UUID, takesKeys: Bool = true) -> Bool {
        guard let tab = [tabs.active, .session(connection), .files(connection), .macFiles(connection)].compactMap({ $0 })
            .first(where: { $0.connection == connection && tabs.place(of: $0) == .tab }) else { return false }
        guard takesKeys else {
            if tabs.active != tab {
                select(tab)
                quiet = [tab]
            }
            return true
        }
        choose(tab)
        return true
    }

    /// Zavře záložku nebo okno i s tím, co v něm běží. Jestli se má na rozdělané přenosy napřed zeptat, řekne `endingTransfers`.
    func close(_ tab: SessionTab) {
        switch tab {
        case .session(let id): closeSession(id)
        case .files(let id): closeFiles(id)
        // Relaci nechá běžet.
        case .macFiles(let id):
            forget(tab)
            guard let files = (sessions[id] as? SessionModel)?.macFiles else { return }
            files.transfers.cancelAll()
            files.clearForm()
        }
    }

    /// Hlavní okno se zavřelo. Vlastní okna běží dál.
    func closeTabs() {
        // Napřed Přehled, ať se žádná další mezitím neukáže.
        tabs.select(nil)
        for tab in tabs.docked { close(tab) }
    }

    private func forget(_ tab: SessionTab) { for closed in tabs.close(tab) { tabWindows.release(closed) } }

    /// Přesune záložku do vlastního okna. Spojení, obraz i obsah terminálu zůstanou.
    func detach(_ tab: SessionTab) {
        tabs.detach(tab)
        if tabs.place(of: tab) == .window { tabWindows.open(tab) }
    }

    /// Vrátí obsah okna mezi záložky. Okno se zavře samo.
    func attach(_ tab: SessionTab) {
        tabs.attach(tab)
        guard tabs.place(of: tab) == .tab else { return }
        tabWindows.release(tab)
        lockScreen?.openLibrary()
    }

    /// Přepne na záložku, nil je Přehled.
    func select(_ tab: SessionTab?) { if tabs.active != tab { tabs.select(tab) } }
    /// Totéž, když na ni uživatel ukázal: dostane i klávesy. Vidět už být mohla, třeba po šipce ve stromu.
    func choose(_ tab: SessionTab?) {
        select(tab)
        if let tab { giveKeys(to: tab) }
    }
    func selectNextTab(forward: Bool = true) { tabs.selectNext(forward: forward) }
    func drag(_ tab: SessionTab, to x: Double, centers: [SessionTab: Double]) { tabs.drag(tab, to: x, centers: centers) }
    /// Přesune záložku před jinou, nil je na konec.
    func move(_ tab: SessionTab, before next: SessionTab?) { tabs.move(tab, before: next) }

    /// Přenosy, které by zavření ukončilo. Nil, když u toho žádné nejsou.
    func endingTransfers(with tab: SessionTab) -> EndingTransfers? {
        switch tab {
        case .files(let id): files[id].map { EndingTransfers(transfers: $0.transfers, toMac: false) }
        // Zavření souborů Macu relaci nechá, ale přenosy zruší taky.
        case .session(let id), .macFiles(let id): (sessions[id] as? SessionModel).map { EndingTransfers(transfers: $0.macFiles.transfers, toMac: true) }
        }
    }
    #endif

    // MARK: - Soubory

    /// Okno Soubory k připojení SSH: otevřené, nebo nové. K rychlému připojení jen dokud běží jeho terminál.
    func files(for id: UUID) -> FilesModel? {
        let session = sessions[id]
        guard let profile = profiles[id] ?? session?.profile else { return files[id] }
        if let open = files[id], open.isBusy || open.transfers.isActive || (open.profile == profile && open.access == library.access(for: profile)) { return open }
        guard profile.kind == .ssh else {
            closeFiles(id)
            return nil
        }
        if let old = files[id] { Task { await old.close() } }
        let isTemporary = session?.isTemporary == true && profiles[id] == nil
        var model = FilesModel(profile: profile, services: isTemporary ? services.temporary() : services, terminal: session as? TerminalModel)
        #if DEBUG
        if TestSupport.usesExampleFiles { model = .example(profile, services: services) }
        #endif
        files[id] = model
        return model
    }

    /// Ukončí i rozdělané přenosy.
    func closeFiles(_ id: UUID) {
        #if os(macOS)
        forget(.files(id))
        #endif
        guard let model = files.removeValue(forKey: id) else { return }
        // Heslo zadané až po smazání připojení by v Klíčence zůstalo navždy.
        if profiles[id] == nil, !model.isTemporary { try? secrets.deleteAll(for: id) }
        Task { await model.close() }
    }

    #if os(iOS)
    /// Obrazovky Soubory, které jsou právě vidět.
    @ObservationIgnored private var shownFiles: Set<UUID> = []

    func showedFiles(_ id: UUID) { shownFiles.insert(id) }

    /// Obrazovka Soubory se zavřela. Rozdělané přenosy doběhnou a potom skončí i spojení, ledaže se k nim uživatel vrátil.
    func leftFiles(_ id: UUID) {
        shownFiles.remove(id)
        guard let model = files[id] else { return }
        model.selection = []
        Task {
            while files[id] === model, model.phase == .connected, model.transfers.isActive {
                try? await Task.sleep(for: .seconds(1))
                if shownFiles.contains(id) { return }
            }
            guard files[id] === model, !shownFiles.contains(id) else { return }
            let lost = model.transfers.items.count { if case .failed = $0.state { true } else { $0.isActive } }
            if lost > 0 { errorMessage = "Přenos s \(model.profile.displayName) se nepovedl celý, chybí \(counted(lost, "soubor", "soubory", "souborů"))." }
            closeFiles(id)
        }
    }

    /// Něco se přenáší, ať v okně Soubory, nebo přes relaci k Macu.
    private var isTransferring: Bool { files.values.contains(where: \.isTransferring) || sessions.values.contains { ($0 as? SessionModel)?.isTransferring == true } }

    /// Při přenosu se displej nesmí zhasnout sám, systém by aplikaci uspal.
    private func keepAwake() {
        withObservationTracking {
            UIApplication.shared.isIdleTimerDisabled = isTransferring
        } onChange: { [weak self] in
            Task { @MainActor in self?.keepAwake() }
        }
    }
    #endif

    // MARK: - Zámek

    /// Změní a uloží volby zámku. Oslabit ho smí jen ověřený majitel.
    func changeLock(_ options: LockOptions) async -> OwnerCheck {
        let result = await lock.change(to: options)
        guard result == .verified else { return result }
        options.save(to: defaults)
        lockScreen?.update()
        return result
    }

    // MARK: - Připojení

    /// Nové připojení pro editor. V složce rovnou vybere přístupové údaje, které v ní mají ostatní.
    func newProfile(_ kind: ConnectionProfile.Kind, in folder: UUID?) -> ConnectionProfile { library.newProfile(kind, in: folder) }

    /// Přiřadí přístupové údaje vybraným připojením, nil je odebere.
    /// - Returns: Co se nepodařilo a proč, pro uživatele.
    func assign(login: UUID?, to chosen: [ConnectionProfile]) -> [String] {
        defer { renewIdleSessions(chosen.map(\.id)) }
        return library.assign(login: login, to: chosen)
    }

    /// - Parameter original: Podoba, ze které vyšel editor. Mezitím mohlo připojení změnit jiné zařízení a jeho změny se nesmí
    ///   vrátit zpátky.
    func save(_ profile: ConnectionProfile, editedFrom original: ConnectionProfile? = nil) throws {
        try library.save(profile, editedFrom: original)
        // Okno má hned ukázat i nový název.
        if sessions[profile.id]?.isBusy == false { renewSession(profile.id) }
    }

    /// Okna s nepřipojenou relací, která by se teď připojila jinak, přejdou na nové údaje. Běžící relace se nechá být. Kvůli
    /// názvu nebo složce nemá smysl zahodit výpis terminálu ani důvod, proč skončila. Relace připojení, které smazalo jiné
    /// zařízení, zůstává, dokud ji uživatel nezavře.
    private func renewIdleSessions(_ changed: some Sequence<UUID>) {
        for id in changed {
            guard let profile = profiles[id], let session = sessions[id], !session.isBusy,
                  !session.profile.connects(like: profile) || session.access != library.access(for: profile) else { continue }
            renewSession(id)
        }
        for id in changed where files[id] != nil {
            #if os(macOS)
            quiet.insert(.files(id))
            #endif
            _ = files(for: id)
        }
    }

    /// Nová relace na místě staré. Kdo zrovna píše jinde v okně, třeba v hledání, píše dál.
    private func renewSession(_ id: UUID) {
        #if os(macOS)
        quiet.insert(.session(id))
        #endif
        _ = session(for: id)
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
        for session in connections {
            let access = session.access
            if isAffected(access.account) || access.tunnel.map({ $0.id == tunnel || isAffected($0.account) }) == true { session.forgetCredentials() }
        }
    }

    // MARK: - Export a import

    /// Relace, která na iPhonu a iPadu zakrývá seznam.
    private var covering: (any RemoteConnection)? {
        #if os(iOS)
        windows.covering.flatMap { sessions[$0] }
        #else
        nil
        #endif
    }

    /// Načte soubor vybraný v aplikaci nebo otevřený ze Souborů, Finderu a AirDropu.
    func open(_ url: URL) {
        guard url.isFileURL else { return }
        Task {
            do {
                openedFile = try await OpenedFile.read(url)
                covering?.notice = "Soubor s připojeními se otevře, až relaci zavřeš."
            } catch {
                // Hláška ze seznamu by čekala, až uživatel relaci zavře.
                if let covering { covering.notice = error.localizedDescription } else { errorMessage = error.localizedDescription }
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

    #if os(macOS)
    /// Přidá servery z nastavení `ssh`.
    func add(_ hosts: [SSHConfig.Host], includesKeys: Bool, to folder: UUID?) async -> SSHConfigResult {
        defer { refreshKeys() }
        return await library.add(hosts, includesKeys: includesKeys, to: folder)
    }
    #endif

    // MARK: - Klíče a hesla

    /// Hesla a importované klíče se posílají i na ostatní zařízení.
    var syncsSecrets: Bool { sync.isEnabled }

    func delete(_ profile: ConnectionProfile) {
        closeSession(profile.id)
        closeFiles(profile.id)
        attempt { try library.delete(profile: profile.id) }
        if profiles[profile.id] == nil { sharedFolders.set(nil, for: profile) }
    }

    /// Zapomene vlastní hesla připojení. Hesla přístupových údajů a tunelu jsou společná a zůstanou.
    func forgetPasswords(_ profile: ConnectionProfile) throws {
        sessions[profile.id]?.forgetCredentials()
        files[profile.id]?.forgetCredentials()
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
        for session in connections where [session.access.account.method, session.access.tunnel?.account.method].contains(.importedKey(key.id)) {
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
