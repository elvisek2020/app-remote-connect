import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Synchronization
import Testing
@testable import RemoteKit

@MainActor
struct FilesModelTests {
    private let folder: TemporaryFolder
    private let profile = ConnectionProfile(kind: .ssh, host: "server.example", username: "jana")
    init() throws { folder = try TemporaryFolder() }

    private func wait(_ what: String, until condition: () -> Bool) async {
        for _ in 0..<1000 {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(5))
        }
        Issue.record("nedočkal jsem se: \(what)")
    }

    private func model(_ server: any FileServer, closed: @escaping @Sendable () -> Void = {}) -> FilesModel {
        FilesModel(profile: profile, services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore())) { _, _ throws(ConnectionFailure) in
            .init(server: server, passphrase: nil) { closed() }
        }
    }

    private func connected(_ server: any FileServer) async -> FilesModel {
        let model = model(server)
        model.connect()
        await wait("výpis") { model.phase == .connected && model.folder != nil && !model.isWorking }
        return model
    }

    private static let home: [String: MemoryFileServer.Node] = [
        "/home": .folder, "/home/jana": .folder, "/home/jana/b.txt": .text("b"), "/home/jana/A.txt": .text("a"), "/home/jana/složka": .folder, "/home/jana/složka/uvnitř": .text("x"),
        "/home/jana/odkaz": .link("/home/jana/složka"), "/home/jana/prázdná": .folder,
    ]

    // MARK: - Procházení

    @Test func startsInTheHomeFolderWithFoldersFirst() async {
        let model = await connected(MemoryFileServer(Self.home))
        #expect(model.folder == "/home/jana" && model.status == .connected)
        #expect(model.files.map(\.name) == ["prázdná", "složka", "A.txt", "b.txt", "odkaz"])
        #expect(model.files[2].size == 1)
        await model.visit("/home")
        #expect(model.files.map(\.name) == ["jana"])
        await model.visitHome()
        #expect(model.folder == "/home/jana")
        model.notice = "Zkouška"
        #expect(model.status == .asking)
        model.notice = nil
        await model.close()
        #expect(model.status == .idle)
    }

    /// Výběr patří relaci, aby přežil přepnutí záložky. Jinde a po zmizení souboru neplatí.
    @Test func theSelectionFollowsTheFolder() async throws {
        let model = await connected(MemoryFileServer(Self.home))
        func id(_ name: String) throws -> RemoteFile.ID { try #require(model.files.first { $0.name == name }).id }
        model.selection = [try id("A.txt"), try id("b.txt")]
        await model.refresh()
        #expect(model.selection.count == 2)
        let removed = try #require(await model.deletion(of: model.files.filter { $0.name == "b.txt" }))
        await model.delete(removed)
        #expect(model.selection == [try id("A.txt")])
        await model.visit("/home")
        #expect(model.selection.isEmpty)
        await model.close()
    }

    @Test func aLinkToAFolderOpensAndAFileDoesNot() async throws {
        let model = await connected(MemoryFileServer(Self.home))
        #expect(await !model.visit(try #require(model.files.first { $0.name == "b.txt" })))
        #expect(await model.visit(try #require(model.files.first { $0.name == "odkaz" })))
        // O úroveň výš se jde tam, kde je odkaz.
        #expect(model.folder == "/home/jana/odkaz" && model.files.map(\.name) == ["uvnitř"])
    }

    @Test func aFolderThatCannotBeListedKeepsTheCurrentOne() async {
        let model = await connected(MemoryFileServer(Self.home) { call, path in if call == "list", path == "/home" { throw FileError.notAllowed } })
        await model.visit("/home")
        #expect(model.folder == "/home/jana" && model.files.count == 5 && model.notice == FileError.notAllowed.errorDescription)
        #expect(model.phase == .connected)
    }

    /// Pomalejší odpověď na dřívější kliknutí nesmí přepsat novější složku.
    @Test func aLateAnswerDoesNotReplaceTheNewerFolder() async {
        let model = await connected(MemoryFileServer(Self.home) { call, path in if call == "list", path == "/home" { try await Task.sleep(for: .milliseconds(150)) } })
        async let slow: Void = model.visit("/home")
        try? await Task.sleep(for: .milliseconds(20))
        await model.visit("/home/jana/složka")
        await slow
        #expect(model.folder == "/home/jana/složka")
    }

    // MARK: - Úpravy

    @Test func foldersAreMadeAndRenamed() async throws {
        let server = MemoryFileServer(Self.home), model = await connected(server)
        #expect(await model.makeFolder(named: "nová") == "/home/jana/nová")
        #expect(model.files.contains { $0.name == "nová" })
        #expect(await model.makeFolder(named: "b.txt") == nil)
        #expect(model.notice != nil)
        for name in ["../ven", "", "..", "a\u{202E}b"] { #expect(await model.makeFolder(named: name) == nil) }
        #expect(server.calls.filter { $0.hasPrefix("mkdir") } == ["mkdir /home/jana/nová"])

        let file = try #require(model.files.first { $0.name == "b.txt" })
        await model.rename(file, to: "A.txt")
        #expect(server.nodes["/home/jana/A.txt"] == .text("a") && server.nodes["/home/jana/b.txt"] != nil)
        await model.rename(file, to: "c.txt")
        #expect(server.nodes["/home/jana/c.txt"] == .text("b") && server.nodes["/home/jana/b.txt"] == nil)
    }

    @Test func deletingAsksAboutContents() async throws {
        let server = MemoryFileServer(Self.home), model = await connected(server)
        func files(_ names: [String]) -> [RemoteFile] { model.files.filter { names.contains($0.name) } }
        let empty = try #require(await model.deletion(of: files(["prázdná", "b.txt"])))
        #expect(!empty.hasContents)
        await model.delete(empty)
        #expect(!model.files.contains { ["prázdná", "b.txt"].contains($0.name) })

        let full = try #require(await model.deletion(of: files(["složka", "odkaz"])))
        #expect(full.hasContents)
        #expect(server.nodes["/home/jana/složka/uvnitř"] != nil)
        await model.delete(full)
        #expect(server.nodes.keys.sorted() == ["/", "/home", "/home/jana", "/home/jana/A.txt"])
    }

    /// Do prázdné složky mohl mezi otázkou a potvrzením někdo něco uložit.
    @Test func aFolderFilledMeanwhileIsNotDeleted() async throws {
        let server = MemoryFileServer(Self.home), model = await connected(server)
        let deletion = try #require(await model.deletion(of: model.files.filter { $0.name == "prázdná" }))
        server.put(.text("nové"), at: "/home/jana/prázdná/nové")
        await model.delete(deletion)
        #expect(server.nodes["/home/jana/prázdná/nové"] != nil && model.notice == FileError.refused.errorDescription)
    }

    // MARK: - Přenosy

    @Test func uploadsLandInTheFolderThatWasOpen() async throws {
        let server = MemoryFileServer(Self.home), model = await connected(server)
        let inside = folder.url.appending(path: "podsložka", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: inside, withIntermediateDirectories: true)
        model.upload([try folder.write("nový", "nový.txt"), try folder.write("novější b", "b.txt"), inside])
        await model.visit("/home")
        await wait("otázka") { model.transfers.conflict != nil }
        #expect(model.status == .asking)
        #expect(model.transfers.conflict?.name == "b.txt")
        model.transfers.answer(.keepBoth)
        await model.transfers.untilPrepared()
        await wait("přenos") { !model.transfers.isActive }
        #expect(server.nodes["/home/jana/nový.txt"]?.kind == .file(Data("nový".utf8)))
        #expect(server.nodes["/home/jana/b 2.txt"]?.kind == .file(Data("novější b".utf8)) && server.nodes["/home/jana/b.txt"] == .text("b"))
        #expect(model.notice?.contains("podsložka") == true)
        #expect(!server.nodes.keys.contains { $0.contains("remoteapps") })
    }

    /// Na Linuxu je složená a rozložená diakritika jiný soubor, na obrazovce vypadají stejně.
    @Test func aFileSpelledDifferentlyIsNoticed() async throws {
        let path = "/home/jana/" + "zpráva.txt".decomposedStringWithCanonicalMapping
        let server = MemoryFileServer(Self.home.merging([path: .text("stará")]) { $1 }), model = await connected(ByteExactServer(base: server))
        model.upload([try folder.write("nová", "zpráva.txt")])
        await wait("otázka") { model.transfers.conflict != nil }
        model.transfers.answer(.replace)
        await model.transfers.untilPrepared()
        await wait("přenos") { !model.transfers.isActive }
        #expect(server.nodes[path]?.kind == .file(Data("nová".utf8)))
        #expect(server.calls.contains { $0.utf8.elementsEqual("replace \(path)".utf8) })
    }

    @Test func bothSpellingsAreListed() {
        let composed = "á.txt".precomposedStringWithCanonicalMapping, decomposed = "á.txt".decomposedStringWithCanonicalMapping
        let usable = SFTPServer.usable([composed, decomposed, composed, "..", "a/b", "x"]) { $0 }
        #expect(usable.map { Array($0.utf8) } == [composed, decomposed, "x"].map { Array($0.utf8) })
        #expect(RemoteFile(path: "/" + composed, kind: .file).id != RemoteFile(path: "/" + decomposed, kind: .file).id)
    }

    @Test func anUploadedFileShowsUpInTheList() async throws {
        let model = await connected(MemoryFileServer(Self.home))
        model.upload([try folder.write("nový", "nový.txt")])
        await wait("soubor v seznamu") { model.files.contains { $0.name == "nový.txt" } }
    }

    @Test func downloadsIgnoreWhatCannotBeSaved() async throws {
        let model = await connected(MemoryFileServer(["/a\\b": .text("x"), "/dobrý\u{202E}txt": .text("y"), "/složka": .folder]))
        #expect(model.files.count == 3)
        model.download(model.files, into: folder.url)
        await model.transfers.untilPrepared()
        await wait("přenos") { !model.transfers.isActive }
        #expect(folder.names == ["dobrý_txt"])
        #expect(model.notice != nil)
    }

    /// Server rozlišuje velikost písmen, disk zařízení obvykle ne.
    @Test func twoNamesForOneLocalFileAreNoticed() async throws {
        let model = await connected(MemoryFileServer(["/a.txt": .text("malé"), "/A.txt": .text("velké")]) { call, _ in if call == "fetch" { try await Task.sleep(for: .milliseconds(50)) } })
        model.download(model.files, into: folder.url)
        await wait("otázka") { model.transfers.conflict != nil }
        #expect(model.transfers.conflict?.canReplace == false)
        model.transfers.answer(.keepBoth)
        await model.transfers.untilPrepared()
        await wait("přenos") { !model.transfers.isActive }
        #expect(Set(folder.names.compactMap(folder.text)) == ["malé", "velké"])
    }

    #if os(macOS)
    @Test func aDraggedFileIsReadyWhenTheSystemAsks() async throws {
        let model = await connected(MemoryFileServer(["/a.txt": .text("obsah")]))
        let copy = try await model.copyForDrag(model.files[0])
        #expect(copy.lastPathComponent == "a.txt")
        #expect(try String(contentsOf: copy, encoding: .utf8) == "obsah")
        await model.close()
        #expect(!FileManager.default.fileExists(atPath: copy.path))
    }
    #endif

    // MARK: - Spojení

    @Test func aTransferGoesOnAfterReconnecting() async throws {
        let isDown = Mutex(true)
        let server = MemoryFileServer(Self.home) { call, _ in if call == "send", isDown.withLock({ $0 }) { throw FileError.connectionLost } }
        let model = await connected(server)
        await model.visit("/home")
        model.upload([try folder.write("nový", "nový.txt")])
        await wait("přerušení") { model.phase == .ended(.connectionLost(detail: "")) }
        // Čeká na uživatele, takže displej se kvůli tomu svítit nemá.
        #expect(model.transfers.items.map(\.state) == [.waiting] && model.transfers.isActive && !model.isTransferring)
        isDown.withLock { $0 = false }
        model.connect()
        await wait("přenos") { model.transfers.items.map(\.state) == [.finished] }
        #expect(model.folder == "/home" && server.nodes["/home/nový.txt"] != nil)
    }

    @Test func closingCancelsTransfersAndCleansUpTheServer() async throws {
        let server = MemoryFileServer(Self.home) { call, _ in if call == "send" { try await Task.sleep(for: .seconds(60)) } }
        let isClosed = Mutex(false), model = model(server) { isClosed.withLock { $0 = true } }
        model.connect()
        await wait("připojení") { model.folder != nil }
        model.upload([try folder.write("nový", "nový.txt")])
        await wait("začátek") { server.calls.contains { $0.hasPrefix("send") } }
        await model.close()
        #expect(isClosed.withLock { $0 } && model.phase == .idle)
        #expect(server.nodes.keys.sorted() == ["/"] + Self.home.keys.sorted())
    }

    @Test func aServerWithoutFilesSaysSo() async {
        let model = FilesModel(profile: profile, services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore())) { _, _ throws(ConnectionFailure) in
            throw .unsupportedServer(detail: "")
        }
        model.connect()
        await wait("odmítnutí") { model.phase == .failed(.unsupportedServer(detail: "")) }
        #expect(ConnectionFailure.unsupportedServer(detail: "").title(for: .ssh) == "Server neumí přenášet soubory")
        #expect(ConnectionFailure.unsupportedServer(detail: "").advice(for: .ssh).contains("SFTP"))
    }
}

/// Hledá po bajtech jako Linux. Základ bere oba zápisy diakritiky za stejné.
private struct ByteExactServer: ForwardingServer {
    let base: any FileServer
    func file(at path: String, followsLink: Bool) async throws -> RemoteFile? {
        guard let folder = RemotePath.parent(path), try await base.list(folder).files.contains(where: { $0.path.utf8.elementsEqual(path.utf8) }) else { return nil }
        return try await base.file(at: path, followsLink: followsLink)
    }
}

/// Totéž proti OpenSSH z testing/ssh/test.sh.
@MainActor
@Suite(.serialized, .enabled(if: LiveSSH.port != nil))
struct LiveFilesTests {
    private let folder: TemporaryFolder
    private let profile = ConnectionProfile(kind: .ssh, host: "127.0.0.1", port: LiveSSH.port, username: "tester")
    private let services = SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore(), reconnectDelays: [.milliseconds(20)])
    init() throws { folder = try TemporaryFolder() }

    private func wait(_ what: String, until condition: () -> Bool) async {
        for _ in 0..<1200 {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(10))
        }
        Issue.record("nedočkal jsem se: \(what)")
    }

    private func answer(_ model: any RemoteConnection) {
        switch model.pendingPrompt?.prompt {
        case .hostKey: model.answerPrompt(.trustHostKey(remember: true))
        case .credentials: model.answerPrompt(.credentials(username: "tester", password: LiveSSH.password))
        default: break
        }
    }

    /// Připojí se a otevře novou prázdnou složku.
    private func connected() async throws -> FilesModel {
        let model = FilesModel(profile: profile, services: services)
        model.connect()
        await wait("připojení") {
            answer(model)
            return model.phase == .connected && model.folder != nil && !model.isWorking
        }
        #expect(model.folder == "/home/tester")
        await model.visit(try #require(await model.makeFolder(named: "zkouška \(UUID().uuidString.prefix(6))")))
        return model
    }

    private func upload(_ files: [URL], _ model: FilesModel) async {
        model.upload(files)
        await model.transfers.untilPrepared()
        await wait("přenos") { !model.transfers.isActive }
        await model.refresh()
    }

    @Test func filesGoThereAndBack() async throws {
        let model = try await connected()
        let big = folder.url.appending(path: "velký soubor.bin"), data = Data((0..<8_000_000).map { UInt8(truncatingIfNeeded: $0 &* 31 &+ ($0 >> 9)) })
        try data.write(to: big)
        await upload([big, try folder.write("Příliš žluťoučký kůň", "žluťoučký kůň.txt"), try folder.write("", "prázdný")], model)
        #expect(model.transfers.items.allSatisfy { $0.state == .finished })
        #expect(Set(model.files.map(\.name)) == ["velký soubor.bin", "žluťoučký kůň.txt", "prázdný"])

        let back = try TemporaryFolder()
        model.download(model.files, into: back.url)
        await model.transfers.untilPrepared()
        await wait("stažení") { !model.transfers.isActive }
        #expect(try Data(contentsOf: back.url.appending(path: "velký soubor.bin")) == data)
        #expect(back.text("žluťoučký kůň.txt") == "Příliš žluťoučký kůň" && back.text("prázdný") == "")

        let deletion = try #require(await model.deletion(of: [RemoteFile(path: model.folder!, kind: .folder)]))
        #expect(deletion.hasContents)
        await model.visitHome()
        await model.delete(deletion)
        #expect(!model.files.contains { $0.path == deletion.files[0].path })
        await model.close()
    }

    /// Přepsaný soubor si nechá práva a po zrušeném nahrání nic nezbude.
    @Test func replacingAndCanceling() async throws {
        let model = try await connected()
        let secret = try folder.write("první", "tajné")
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: secret.path)
        await upload([secret], model)
        try folder.write("druhý", "tajné")
        try FileManager.default.setAttributes([.posixPermissions: 0o644], ofItemAtPath: secret.path)
        model.upload([secret])
        await wait("otázka") { model.transfers.conflict != nil }
        model.transfers.answer(.replace)
        await wait("přenos") { model.transfers.items.count == 2 && !model.transfers.isActive }
        await model.refresh()
        #expect(model.files.map(\.permissions) == [0o600] && model.files.map(\.size) == [UInt64("druhý".utf8.count)])

        let big = folder.url.appending(path: "velký")
        try Data(count: 200_000_000).write(to: big)
        model.upload([big])
        await wait("začátek") { model.transfers.items.last?.done ?? 0 > 0 }
        model.transfers.cancelAll()
        await wait("zrušení") { !model.transfers.isActive }
        await model.refresh()
        #expect(model.files.map(\.name) == ["tajné"])
        await model.close()
    }

    /// Dva soubory, které se liší jen zápisem diakritiky, jsou vidět oba a smažou se oba.
    @Test func bothSpellingsCanBeSeenAndDeleted() async throws {
        let model = try await connected(), names = ["á".precomposedStringWithCanonicalMapping, "á".decomposedStringWithCanonicalMapping]
        for name in names { #expect(await model.makeFolder(named: name) != nil) }
        #expect(model.files.count == 2 && model.unusableCount == 0 && Set(model.files.map(\.id)).count == 2)
        let deletion = try #require(await model.deletion(of: [RemoteFile(path: model.folder!, kind: .folder)]))
        await model.visitHome()
        await model.delete(deletion)
        #expect(!model.files.contains { $0.path == deletion.files[0].path } && model.notice == nil)
        await model.close()
    }

    /// Heslo zadané v terminálu se podruhé nechce a zavřený terminál soubory nezavře.
    @Test func theTerminalsPasswordIsEnough() async throws {
        let terminal = TerminalModel(profile: profile, services: services)
        terminal.connect()
        await wait("terminál") {
            answer(terminal)
            return terminal.phase == .connected
        }
        let model = FilesModel(profile: profile, services: services, terminal: terminal)
        model.connect()
        await wait("soubory") { model.phase == .connected && model.folder != nil || model.pendingPrompt != nil }
        #expect(model.pendingPrompt == nil && model.phase == .connected)
        await terminal.close()
        await model.visit("/etc")
        #expect(model.files.contains { $0.name == "hostname" } && model.phase == .connected)
        await model.visit("/root")
        #expect(model.folder == "/etc" && model.notice == FileError.notAllowed.errorDescription)
        await model.close()
    }

    /// Server, který soubory neumí, se přihlásí a pak to řekne.
    @Test func aServerWithoutSFTP() async {
        let port = LiveSSH.environment["SSH_TEST_RUDE_PORT"].flatMap(UInt16.init)
        let model = FilesModel(profile: ConnectionProfile(kind: .ssh, host: "127.0.0.1", port: port, username: "refuse"), services: services)
        model.connect()
        await wait("odmítnutí") {
            answer(model)
            if case .failed = model.phase { return true } else { return false }
        }
        #expect(model.phase == .failed(.unsupportedServer(detail: "")))
    }
}
