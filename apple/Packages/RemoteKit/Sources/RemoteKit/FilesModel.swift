import Foundation
import Observation
import RemoteDesktopCore
import RemoteDesktopTransport
import SwiftSSH2

/// Okno Soubory jednoho připojení SSH. Má vlastní spojení, takže velký přenos nezdržuje psaní v terminálu a zavřený terminál
/// ho nepřeruší.
@MainActor
@Observable
public final class FilesModel: RemoteConnection, Identifiable {
    public nonisolated let id: UUID
    public let profile: ConnectionProfile
    public let login: LoginBroker
    public private(set) var access: ConnectionAccess
    public private(set) var phase: SessionModel.Phase = .idle
    public private(set) var keyFailure: String?
    public var notice: String?
    public let transfers = Transfers()

    /// Složka, která je vidět. Nil, dokud se neví.
    public private(set) var folder: String?
    /// Obsah složky: nejdřív složky, pak ostatní, obojí podle názvu.
    public private(set) var files: [RemoteFile] = []
    /// Vybrané položky. Patří sem, aby výběr přežil přepnutí záložky.
    public var selection: Set<RemoteFile.ID> = []
    /// Seznam souborů má dostat klávesy, i když už vidět je. Kdo ho ukazuje, žádost vyřídí a vrátí na false.
    public var wantsKeys = false
    /// Složka má víc položek, než kolik se načítá.
    public private(set) var isShortened = false
    /// Položky, které server poslal se jménem vedoucím jinam.
    public private(set) var unusableCount = 0
    /// Server právě něco dělá.
    public var isWorking: Bool { workCount > 0 }
    private var workCount = 0

    /// Otevřený server a jak ho zavřít. Testy si dosadí vlastní.
    struct Opened {
        var server: any FileServer
        var passphrase: String?
        var close: @Sendable () async -> Void
    }

    typealias Opening = @MainActor (FilesModel, _ generation: Int) async throws(ConnectionFailure) -> Opened

    @ObservationIgnored private let services: SessionServices
    /// Terminál, ze kterého se soubory otevřely. Přihlašovat se podruhé nemusí.
    @ObservationIgnored private weak var terminal: TerminalModel?
    @ObservationIgnored private let open: Opening
    @ObservationIgnored private var opened: Opened?
    @ObservationIgnored private var attempt: Task<Void, Never>?
    /// Každé připojení i zavření ho zvýší; výsledky starších pokusů se zahodí.
    @ObservationIgnored private var generation = 0
    /// Totéž pro otevírání složek.
    @ObservationIgnored private var visit = 0
    @ObservationIgnored private let key = SessionKey()
    @ObservationIgnored private var home: String?
    /// Složka pro soubory přetažené z okna, než si je převezme systém.
    @ObservationIgnored private var staging: URL?

    public convenience init(profile: ConnectionProfile, services: SessionServices, terminal: TerminalModel? = nil) {
        self.init(profile: profile, services: services, terminal: terminal) { model, generation throws(ConnectionFailure) in try await model.openServer(generation) }
    }

    init(profile: ConnectionProfile, services: SessionServices, terminal: TerminalModel? = nil, open: @escaping Opening) {
        id = profile.id
        self.profile = profile
        self.services = services
        self.terminal = terminal
        self.open = open
        let access = services.access(profile)
        self.access = access
        login = LoginBroker(profile: profile, secrets: services.secrets, access: access)
        transfers.onConnectionLoss = { [weak self] in self?.lost() }
        transfers.onFinish = { [weak self] in self?.transferred($0) }
    }

    public var isTemporary: Bool { services.isTemporary }

    /// Soubory se opravdu přenášejí. Fronta, která po výpadku čeká na uživatele, se nepočítá.
    public var isTransferring: Bool { phase == .connected && transfers.isActive }

    /// Okno žádný vstup relaci nepředává a přenosy zamčená aplikace nepřerušuje.
    public var isInputBlocked: Bool { false }
    public func setInputBlocked(_ isBlocked: Bool) {}

    // MARK: - Připojení

    public func connect() {
        guard !isBusy else { return }
        generation += 1
        let generation = generation
        notice = nil
        phase = .connecting(.reachingHost)
        attempt = Task { [weak self] in
            guard let self else { return }
            do throws(ConnectionFailure) {
                let opened = try await self.open(self, generation)
                guard self.generation == generation else { return await opened.close() }
                await self.adopt(opened)
            } catch {
                guard self.generation == generation else { return }
                self.phase = error == .cancelled ? .idle : .failed(error)
                self.forgetIfTemporary()
            }
        }
    }

    private func openServer(_ generation: Int) async throws(ConnectionFailure) -> Opened {
        access = services.access(profile)
        keyFailure = nil
        let connection: SSHConnection, isShared: Bool
        if let shared = terminal?.connectionToShare(services.checked(profile), access) {
            (connection, isShared) = (shared, true)
        } else {
            if let terminal, terminal.phase == .connected { login.adopt(terminal.login) }
            connection = try await services.openSSH(
                profile, access: access, key: key, login: login, automatic: false, noteKeyFailure: { keyFailure = $0 }
            ) { [weak self] in self?.generation == generation }
            isShared = false
        }
        let files = SFTPFileTransfer(connection: connection)
        do {
            try await files.open()
        } catch {
            if !isShared { await connection.close() }
            if Task.isCancelled { throw .cancelled }
            if (error as? SSHError)?.isConnectionLoss == true { throw .unreachable(host: profile.host, detail: "") }
            throw .unsupportedServer(detail: "")
        }
        return Opened(server: SFTPServer(files: files), passphrase: connection.unlockedPassphrase) { if !isShared { await connection.close() } }
    }

    private func adopt(_ opened: Opened) async {
        attempt = nil
        self.opened = opened
        if let failure = login.commit(passphrase: opened.passphrase, current: services.access(profile)) ?? keyFailure.map({ "\($0) Použilo se heslo." }) { notice = failure }
        phase = .connected
        if home == nil { home = await perform { try await $0.home() } }
        transfers.resume()
        let start = folder ?? home ?? "/"
        await visit(start)
        // I do složky, která se nepovedla vypsat, jde nahrávat a odejít z ní.
        if folder == nil { folder = start }
    }

    /// Spojení se přerušilo. Fronta počká, až se uživatel připojí znovu.
    private func lost() {
        guard phase == .connected else { return }
        generation += 1
        transfers.pause()
        let opened = opened
        self.opened = nil
        phase = .ended(.connectionLost(detail: ""))
        forgetIfTemporary()
        Task { await opened?.close() }
    }

    public func close() async {
        generation += 1
        attempt?.cancel()
        attempt = nil
        login.reset()
        key.reset()
        let opened = opened
        // Dočasný soubor na serveru smaže ještě rozdělaný přenos.
        await transfers.close()
        self.opened = nil
        phase = .idle
        if let staging { try? FileManager.default.removeItem(at: staging) }
        await opened?.close()
    }

    /// Heslo rychlého připojení nepřežije relaci, ani když její okno zůstane otevřené.
    private func forgetIfTemporary() {
        guard isTemporary else { return }
        login.reset()
        key.reset()
    }

    public func forgetImportedKey() {
        key.forgetImported()
        login.forgetPassphrase()
    }

    // MARK: - Procházení

    /// Provede práci na serveru. Chybu ukáže a vrátí nil.
    private func perform<Value>(_ work: (any FileServer) async throws -> Value) async -> Value? {
        guard let server = opened?.server else { return nil }
        let generation = generation
        workCount += 1
        defer { workCount -= 1 }
        do {
            return try await work(server)
        } catch is CancellationError {
            return nil
        } catch {
            guard self.generation == generation else { return nil }
            if error as? FileError == .connectionLost { lost() } else { notice = error.localizedDescription }
            return nil
        }
    }

    /// Ukáže složku. Když ji server nevypíše, zůstane ta dosavadní.
    public func visit(_ path: String) async {
        visit += 1
        let visit = visit
        guard let listing = await perform({ try await $0.list(path) }), visit == self.visit else { return }
        if folder != path { selection = [] }
        folder = path
        files = Self.sorted(listing.files)
        // Vybraný soubor mohl mezitím zmizet.
        selection.formIntersection(files.map(\.id))
        (isShortened, unusableCount) = (!listing.isComplete, listing.unusableCount)
    }

    /// Otevře složku, i přes symbolický odkaz.
    /// - Returns: False, když to složka není.
    public func visit(_ file: RemoteFile) async -> Bool {
        var file = file
        if file.kind == .link, let target = await perform({ try await $0.file(at: file.path, followsLink: true) }), let target { file = target }
        guard file.kind == .folder else { return false }
        await visit(file.path)
        return true
    }

    public func refresh() async { if let folder { await visit(folder) } }
    public func visitHome() async { if let home { await visit(home) } }

    static func sorted(_ files: [RemoteFile]) -> [RemoteFile] {
        files.sorted {
            if ($0.kind == .folder) != ($1.kind == .folder) { return $0.kind == .folder }
            let order = $0.name.localizedStandardCompare($1.name)
            return order == .orderedSame ? $0.name < $1.name : order == .orderedAscending
        }
    }

    // MARK: - Úpravy

    /// - Returns: Cesta nové složky, nil když nevznikla.
    public func makeFolder(named name: String) async -> String? {
        guard let folder, isUsable(name) else { return nil }
        let path = RemotePath.joined(folder, name)
        let isDone = await perform {
            if try await $0.file(at: path, followsLink: false) != nil { throw FileError.other("„\(name)“ už tu je.") }
            try await $0.makeFolder(path)
            return true
        }
        await refresh()
        return isDone == true ? path : nil
    }

    public func rename(_ file: RemoteFile, to name: String) async {
        guard name != file.name, isUsable(name), let folder = RemotePath.parent(file.path) else { return }
        let path = RemotePath.joined(folder, name)
        _ = await perform {
            // Na Macu a ve Windows je to při změně velikosti písmen pořád tentýž soubor.
            if name.lowercased() != file.name.lowercased(), try await $0.file(at: path, followsLink: false) != nil { throw FileError.other("„\(name)“ už tu je.") }
            try await $0.move(file.path, to: path, replacing: false)
        }
        await refresh()
    }

    private func isUsable(_ name: String) -> Bool {
        guard let problem = FileNames.problem(name) else { return true }
        notice = problem
        return false
    }

    /// Co se má smazat, pro potvrzení.
    public struct Deletion: Sendable {
        public let files: [RemoteFile]
        /// Některá ze složek není prázdná. Obsah se smaže, jen když to uživatel výslovně potvrdí.
        public let hasContents: Bool
    }

    /// Zjistí, jestli mazané složky nejsou prázdné.
    public func deletion(of files: [RemoteFile]) async -> Deletion? {
        guard !files.isEmpty else { return nil }
        return await perform { server in
            var hasContents = false
            for file in files where file.kind == .folder && !hasContents { hasContents = try await !server.list(file.path).files.isEmpty }
            return Deletion(files: files, hasContents: hasContents)
        }
    }

    public func delete(_ deletion: Deletion) async {
        _ = await perform { server in
            for file in deletion.files { try await FileRemoval.remove(file.path, withContents: deletion.hasContents, server: server) }
        }
        await refresh()
    }

    // MARK: - Přenosy

    /// Nahraje soubory do složky, která je vidět.
    public func upload(_ urls: [URL]) {
        guard let folder else { return }
        // Přístup k vybraným souborům by po návratu z téhle metody mohl skončit.
        let sources = urls.map(ScopedFile.init)
        transfers.prepare { [weak self] in await self?.add(sources, to: folder) }
    }

    private func add(_ sources: [ScopedFile], to folder: String) async {
        let batch = Transfers.Batch(sources.count)
        var refused: [String] = []
        let present = await spellings(in: folder, for: sources.map(\.url.lastPathComponent))
        for source in sources {
            batch.remaining -= 1
            // Na disku Macu je háček často uložený zvlášť a na serveru by se takové jméno nedalo napsat.
            let name = source.url.lastPathComponent.precomposedStringWithCanonicalMapping
            let values = try? source.url.resourceValues(forKeys: [.isDirectoryKey, .fileSizeKey])
            guard FileNames.isSingle(name), values?.isDirectory != true else {
                refused.append(FileNames.shown(name))
                continue
            }
            // Bez spojení nejde zjistit, co v cíli je.
            guard opened != nil else {
                notice = "Spojení se přerušilo, zbylé soubory vyber znovu."
                return
            }
            let found = await perform { server in
                try await transfers.destination(for: name, in: batch) { RemotePath.joined(folder, $0) } occupant: {
                    let path = RemotePath.joined(folder, present[$0] ?? $0)
                    guard let found = try await server.file(at: path, followsLink: false) else { return nil }
                    let target = found.kind == .link ? try await server.file(at: path, followsLink: true) : found
                    return target?.kind == .folder ? .folder : .file
                }
            }
            guard case .some(.some(let destination)) = found else { continue }
            let target = RemotePath.joined(folder, destination.replaces ? present[destination.name] ?? destination.name : destination.name), temporary = FileNames.temporary()
            transfers.add(.upload, name: destination.name, target: target, total: values?.fileSize.map(UInt64.init)) { [weak self] progress in
                guard let server = await self?.server else { throw FileError.connectionLost }
                try await FileCopy.upload(source, to: target, replacing: destination.replaces, temporary: temporary, server: server, progress: progress)
            }
        }
        if !refused.isEmpty { notice = "Složky přenést nejde, jen soubory v nich. Vynechalo se: \(refused.joined(separator: ", "))." }
    }

    /// Jak jména ve složce opravdu zapisuje server. Linux bere složenou a rozloženou diakritiku jako dva soubory, takže by se na
    /// přepsání nezeptal a vedle sebe by ležely dva, které vypadají stejně.
    private func spellings(in folder: String, for names: [String]) async -> [String: String] {
        guard names.contains(where: { !$0.utf8.allSatisfy { $0 < 0x80 } }) else { return [:] }
        // Složka, která jde jen zapisovat, se vypsat nedá a nahrávat do ní jde dál.
        let listed = await perform { (try? await $0.list(folder))?.files.map(\.name) } ?? []
        // Složený zápis má přednost, kdyby na serveru byly oba.
        return Dictionary((listed ?? []).map { ($0, $0) }) { $0.unicodeScalars.elementsEqual($0.precomposedStringWithCanonicalMapping.unicodeScalars) ? $0 : $1 }
    }

    private var server: (any FileServer)? { opened?.server }

    /// Stáhne soubory do složky, kterou uživatel vybral.
    public func download(_ files: [RemoteFile], into folder: URL) {
        let place = ScopedFile(folder)
        transfers.prepare { [weak self] in await self?.add(files, into: place) }
    }

    private func add(_ files: [RemoteFile], into place: ScopedFile) async {
        let batch = Transfers.Batch(files.count)
        var refused: [String] = []
        for file in files {
            batch.remaining -= 1
            guard file.kind != .folder, file.kind != .other else {
                refused.append(file.shownName)
                continue
            }
            do {
                guard let name = FileNames.local(file.name) else { throw FileError.unusableName(file.shownName) }
                let destination = try await transfers.destination(for: name, in: batch, target: { Self.target($0, in: place.url) }) { Self.occupant($0, in: place.url) }
                if let destination { add(file, into: place, as: destination) }
            } catch {
                notice = FileError(local: error).errorDescription
            }
        }
        if !refused.isEmpty { notice = "Stáhnout jdou jen soubory. Vynechalo se: \(refused.joined(separator: ", "))." }
    }

    @discardableResult
    private func add(_ file: RemoteFile, into place: ScopedFile, as destination: Transfers.Destination, canRetry: Bool = true) -> Int {
        let temporary = FileNames.temporary()
        return transfers.add(
            .download, name: destination.name, target: Self.target(destination.name, in: place.url), total: file.size, canRetry: canRetry
        ) { [weak self] progress in
            guard let server = await self?.server else { throw FileError.connectionLost }
            try await FileCopy.download(file.path, into: place, as: destination.name, replacing: destination.replaces, temporary: temporary, server: server, progress: progress)
        }
    }

    /// Běžné disky nerozlišují velikost písmen, server ano.
    static func target(_ name: String, in folder: URL) -> String { folder.appending(path: name).standardizedFileURL.path.precomposedStringWithCanonicalMapping.lowercased() }

    static func occupant(_ name: String, in folder: URL) -> Transfers.Occupant? {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: folder.appending(path: name).path) else { return nil }
        return attributes[.type] as? FileAttributeType == .typeDirectory ? .folder : .file
    }

    #if os(macOS)
    /// Stáhne soubor pro systém, který si ho po přetažení z okna sám přesune na místo.
    public func copyForDrag(_ file: RemoteFile) async throws -> URL {
        guard let name = FileNames.local(file.name) else { throw FileError.unusableName(file.shownName) }
        // Každý zvlášť, aby se stejná jména nepotkala.
        let root = staging ?? FileManager.default.temporaryDirectory.appending(path: "remoteapps-\(UUID().uuidString)", directoryHint: .isDirectory)
        staging = root
        let folder = root.appending(path: UUID().uuidString, directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let id = add(file, into: ScopedFile(folder), as: Transfers.Destination(name: name, replaces: false), canRetry: false)
        switch await transfers.outcome(of: id) {
        case .finished: return folder.appending(path: name)
        case .failed(let text): throw FileError.other(text)
        case .canceled, .waiting, .running: throw CancellationError()
        }
    }
    #endif

    /// Nahraný soubor má být v seznamu hned vidět. Při dlouhé frontě se složka nečte po každém znovu.
    private func transferred(_ item: Transfers.Item) {
        guard item.direction == .upload, item.state == .finished, RemotePath.parent(item.target) == folder, !isWorking || !transfers.isActive else { return }
        Task { await refresh() }
    }
}
