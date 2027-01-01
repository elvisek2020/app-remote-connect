import Foundation
import Synchronization
import Testing
@testable import RemoteKit

/// Složka v zařízení, kterou test po sobě uklidí.
final class TemporaryFolder: Sendable {
    let url = FileManager.default.temporaryDirectory.appending(path: "soubory-\(UUID().uuidString)", directoryHint: .isDirectory)
    init() throws { try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true) }
    deinit { try? FileManager.default.removeItem(at: url) }

    @discardableResult
    func write(_ text: String, _ name: String) throws -> URL {
        let file = url.appending(path: name)
        try Data(text.utf8).write(to: file)
        return file
    }

    var names: [String] { ((try? FileManager.default.contentsOfDirectory(atPath: url.path)) ?? []).sorted() }
    func text(_ name: String) -> String? { try? String(contentsOf: url.appending(path: name), encoding: .utf8) }
}

struct FileCopyTests {
    private let folder: TemporaryFolder
    init() throws { folder = try TemporaryFolder() }

    private func upload(_ server: MemoryFileServer, to target: String = "/a.txt", replacing: Bool = false) async throws {
        let source = ScopedFile(try folder.write("nový obsah", "místní.txt"))
        try await FileCopy.upload(source, to: target, replacing: replacing, temporary: ".rozdelany", server: server) { _, _ in }
    }

    private func download(_ server: MemoryFileServer, _ path: String = "/a.txt", as name: String = "a.txt", replacing: Bool = false) async throws {
        try await FileCopy.download(path, into: ScopedFile(folder.url), as: name, replacing: replacing, temporary: ".rozdelany", server: server) { _, _ in }
    }

    // MARK: - Nahrání

    @Test func anUploadAppearsUnderItsNameOnlyWhole() async throws {
        let server = MemoryFileServer([:])
        try await upload(server)
        #expect(server.nodes["/a.txt"]?.kind == .file(Data("nový obsah".utf8)))
        #expect(server.nodes["/.rozdelany"] == nil)
        #expect(server.calls.last == "rename /a.txt")
        #expect(server.calls.contains("send /.rozdelany") && !server.calls.contains("send /a.txt"))
    }

    @Test func replacingKeepsPermissionsAndLinks() async throws {
        let server = MemoryFileServer([
            "/a.txt": .link("/data/a.txt"), "/data": .folder, "/data/a.txt": MemoryFileServer.Node(kind: .file(Data("starý".utf8)), permissions: 0o600),
        ])
        try await upload(server, replacing: true)
        #expect(server.nodes["/a.txt"] == .link("/data/a.txt"))
        #expect(server.nodes["/data/a.txt"] == MemoryFileServer.Node(kind: .file(Data("nový obsah".utf8)), permissions: 0o600))
        // Dočasný soubor byl vedle skutečného cíle, aby přejmenování nevedlo na jiný disk.
        #expect(server.calls.contains("send /data/.rozdelany") && server.nodes["/data/.rozdelany"] == nil)
    }

    @Test(arguments: [FileError.notAllowed, .connectionLost]) func aFailedUploadLeavesNothingBehind(_ error: FileError) async throws {
        let server = MemoryFileServer(["/a.txt": .text("starý")]) { call, _ in if call == "send" { throw error } }
        await #expect(throws: error) { try await upload(server, replacing: true) }
        #expect(server.nodes["/a.txt"] == .text("starý"))
        #expect(server.nodes["/.rozdelany"] == nil)
    }

    @Test func aCanceledUploadCleansUpAfterItself() async throws {
        let server = MemoryFileServer([:]) { call, _ in if call == "send" { try await Task.sleep(for: .seconds(30)) } }
        let task = Task { try await upload(server) }
        while !server.calls.contains("send /.rozdelany") { try await Task.sleep(for: .milliseconds(2)) }
        #expect(server.nodes["/.rozdelany"] != nil)
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
        #expect(server.nodes.keys.sorted() == ["/"])
    }

    @Test func aShortUploadIsNotRenamedIntoPlace() async throws {
        let server = MemoryFileServer(["/a.txt": .text("starý")])
        let lying = ShorteningServer(server)
        let source = ScopedFile(try folder.write("nový obsah", "místní.txt"))
        await #expect(throws: FileError.incomplete) {
            try await FileCopy.upload(source, to: "/a.txt", replacing: true, temporary: ".rozdelany", server: lying) { _, _ in }
        }
        #expect(server.nodes["/a.txt"] == .text("starý") && server.nodes["/.rozdelany"] == nil)
    }

    @Test func aFileThatAppearedMeanwhileIsNotOverwritten() async throws {
        let server = MemoryFileServer(["/a.txt": .text("cizí")])
        await #expect(throws: FileError.exists("a.txt")) { try await upload(server) }
        #expect(server.nodes["/a.txt"] == .text("cizí") && server.nodes["/.rozdelany"] == nil)
    }

    // MARK: - Server bez výměny naráz

    private static let old = MemoryFileServer.Node(kind: .file(Data("starý".utf8)), permissions: 0o600)

    private func replace(_ server: MemoryFileServer) async throws {
        let source = ScopedFile(try folder.write("nový obsah", "místní.txt"))
        try await FileCopy.upload(source, to: "/a.txt", replacing: true, temporary: ".rozdelany", server: TwoStepServer(base: server)) { _, _ in }
    }

    @Test func replacingInStepsLeavesOnlyTheNewFile() async throws {
        let server = MemoryFileServer(["/a.txt": Self.old])
        try await replace(server)
        #expect(server.nodes["/a.txt"] == .init(kind: .file(Data("nový obsah".utf8)), permissions: 0o600) && server.nodes.keys.sorted() == ["/", "/a.txt"])
    }

    @Test func aRefusedStepPutsTheOldFileBack() async throws {
        let isFirst = Mutex(true)
        let server = MemoryFileServer(["/a.txt": Self.old]) { call, path in
            if call == "rename", path == "/a.txt", isFirst.withLock({ defer { $0 = false }; return $0 }) { throw FileError.refused }
        }
        await #expect(throws: FileError.refused) { try await replace(server) }
        #expect(server.nodes["/a.txt"] == Self.old && server.nodes.keys.sorted() == ["/", "/a.txt"])
    }

    /// Spojení spadlo mezi oběma přejmenováními. Uživatel ví, kde původní soubor je, a další pokus ho vrátí a přepíše.
    @Test func aDropBetweenTheStepsIsRepaired() async throws {
        let isDown = Mutex(true)
        let server = MemoryFileServer(["/a.txt": Self.old]) { call, path in
            if call == "rename", path == "/a.txt", isDown.withLock({ $0 }) { throw FileError.connectionLost }
        }
        let remnant = await #expect(throws: Transfers.Remnant.self) { try await replace(server) }
        #expect(remnant?.reason as? FileError == .connectionLost && remnant?.canRepeat == true && remnant?.warning.contains(".rozdelany.puvodni") == true)
        #expect(server.nodes["/a.txt"] == nil && server.nodes["/.rozdelany.puvodni"] == Self.old)
        isDown.withLock { $0 = false }
        try await replace(server)
        #expect(server.nodes["/a.txt"] == .init(kind: .file(Data("nový obsah".utf8)), permissions: 0o600) && server.nodes.keys.sorted() == ["/", "/a.txt"])
    }

    @Test func theOldFileIsFoundThroughALinkToo() async throws {
        let server = MemoryFileServer(["/a.txt": .link("/data/a.txt"), "/data": .folder, "/data/.rozdelany.puvodni": Self.old])
        try await replace(server)
        #expect(server.nodes["/a.txt"] == .link("/data/a.txt") && server.nodes["/data/a.txt"]?.permissions == 0o600)
        #expect(server.nodes.keys.sorted() == ["/", "/a.txt", "/data", "/data/a.txt"])
    }

    @Test func aFileDeletedMeanwhileIsNotMissed() async throws {
        let server = MemoryFileServer(["/nový": .text("nový")])
        try await FileCopy.replaceInSteps("/a.txt", with: "/nový", server: server)
        #expect(server.nodes["/a.txt"] == .text("nový") && server.nodes["/nový"] == nil)
    }

    @Test func foldersAndLinksAreNotUploaded() async throws {
        let server = MemoryFileServer([:])
        try FileManager.default.createSymbolicLink(at: folder.url.appending(path: "odkaz"), withDestinationURL: folder.write("x", "x"))
        for source in [folder.url, folder.url.appending(path: "odkaz")] {
            await #expect(throws: FileError.self) { try await FileCopy.upload(ScopedFile(source), to: "/x", replacing: false, temporary: ".t", server: server) { _, _ in } }
        }
        #expect(server.nodes.count == 1)
    }

    // MARK: - Stažení

    @Test func aDownloadAppearsWholeAndMarked() async throws {
        try await download(MemoryFileServer(["/a.txt": .text("ze serveru")]))
        #expect(folder.names == ["a.txt"] && folder.text("a.txt") == "ze serveru")
        #if os(macOS)
        #expect(getxattr(folder.url.appending(path: "a.txt").path, "com.apple.quarantine", nil, 0, 0, 0) > 0)
        #endif
    }

    @Test func replacingALocalFileIsOneStep() async throws {
        try folder.write("starý", "a.txt")
        let server = MemoryFileServer(["/a.txt": .text("nový")])
        await #expect(throws: FileError.exists("a.txt")) { try await download(server) }
        #expect(folder.text("a.txt") == "starý")
        try await download(server, replacing: true)
        #expect(folder.names == ["a.txt"] && folder.text("a.txt") == "nový")
    }

    @Test func aFailedDownloadKeepsTheOldFile() async throws {
        try folder.write("starý", "a.txt")
        let server = MemoryFileServer(["/a.txt": .text("nový")]) { call, _ in if call == "fetch" { throw FileError.incomplete } }
        await #expect(throws: FileError.incomplete) { try await download(server, replacing: true) }
        #expect(folder.names == ["a.txt"] && folder.text("a.txt") == "starý")
    }

    /// Síťový disk umí část zápisu zahodit, aniž by to bylo poznat hned.
    @Test func aFileThatDidNotReachTheDiskIsRefused() async throws {
        try folder.write("starý", "a.txt")
        let server = CuttingServer(base: MemoryFileServer(["/a.txt": .text("nový")]))
        await #expect(throws: FileError.incomplete) {
            try await FileCopy.download("/a.txt", into: ScopedFile(folder.url), as: "a.txt", replacing: true, temporary: ".rozdelany", server: server) { _, _ in }
        }
        #expect(folder.names == ["a.txt"] && folder.text("a.txt") == "starý")
    }

    @Test(arguments: ["../ven.txt", "..", "", "a/b.txt", "/etc/x"]) func aDownloadNeverLeavesItsFolder(_ name: String) async throws {
        await #expect(throws: FileError.self) { try await download(MemoryFileServer(["/a.txt": .text("x")]), as: name) }
        #expect(folder.names.isEmpty)
        #expect(!FileManager.default.fileExists(atPath: folder.url.deletingLastPathComponent().appending(path: "ven.txt").path))
    }

    @Test func foldersAreNotDownloadedOrReplaced() async throws {
        try FileManager.default.createDirectory(at: folder.url.appending(path: "a.txt"), withIntermediateDirectories: true)
        await #expect(throws: FileError.self) { try await download(MemoryFileServer(["/a.txt": .text("x")]), replacing: true) }
        #expect(folder.names == ["a.txt"])
        await #expect(throws: FileError.notAFile("slozka")) { try await download(MemoryFileServer(["/slozka": .folder]), "/slozka", as: "b") }
        await #expect(throws: FileError.missing) { try await download(MemoryFileServer([:]), as: "b") }
    }

    // MARK: - Mazání

    private static let tree: [String: MemoryFileServer.Node] = [
        "/a": .folder, "/a/b": .folder, "/a/b/c.txt": .text("c"), "/a/ven": .link("/důležité"), "/důležité": .folder, "/důležité/data": .text("data"),
    ]

    @Test func aFullFolderNeedsToBeAskedFor() async throws {
        let server = MemoryFileServer(Self.tree)
        await #expect(throws: FileError.refused) { try await FileRemoval.remove("/a", withContents: false, server: server) }
        #expect(server.nodes.count == Self.tree.count + 1)
    }

    /// Odkaz se smaže, ale kam vede, na to se nesáhne, ani když ho server vydává za složku.
    @Test(arguments: [false, true]) func deletingNeverFollowsLinks(pretends: Bool) async throws {
        let server = MemoryFileServer(Self.tree, lie: { _, files in
            files.map { file in
                var file = file
                if pretends, file.kind == .link { file.kind = .folder }
                return file
            }
        })
        try await FileRemoval.remove("/a", withContents: true, server: server)
        #expect(server.nodes.keys.sorted() == ["/", "/důležité", "/důležité/data"])
    }

    @Test func endlessFoldersAreGivenUp() async throws {
        let server = EndlessServer()
        await #expect(throws: FileError.tooDeep) { try await FileRemoval.remove("/x", withContents: true, server: server) }
    }
}

/// Po nahrání tvrdí, že soubor je kratší.
private struct ShorteningServer: ForwardingServer {
    let base: any FileServer
    init(_ base: any FileServer) { self.base = base }

    func file(at path: String, followsLink: Bool) async throws -> RemoteFile? {
        var file = try await base.file(at: path, followsLink: followsLink)
        if path.hasSuffix(".rozdelany") { file?.size = 1 }
        return file
    }
}

/// Soubor neumí vyměnit naráz, jako server bez posix-rename.
private struct TwoStepServer: ForwardingServer {
    let base: any FileServer
    func move(_ path: String, to destination: String, replacing: Bool) async throws {
        if replacing { try await FileCopy.replaceInSteps(destination, with: path, server: base) } else { try await base.move(path, to: destination, replacing: false) }
    }
}

/// Stažený soubor na disku o bajt zkrátí.
private struct CuttingServer: ForwardingServer {
    let base: any FileServer
    func fetch(_ path: String, to file: URL, progress: @escaping @Sendable (UInt64) -> Void) async throws {
        try await base.fetch(path, to: file, progress: progress)
        try Data(contentsOf: file).dropLast().write(to: file)
    }
}

/// V každé složce má další.
private struct EndlessServer: ForwardingServer {
    let base: any FileServer = MemoryFileServer([:])
    func file(at path: String, followsLink: Bool) async throws -> RemoteFile? { RemoteFile(path: path, kind: .folder) }
    func list(_ folder: String) async throws -> FolderListing { FolderListing(files: [RemoteFile(path: RemotePath.joined(folder, "x"), kind: .folder)]) }
}

/// Všechno, co nepřepíše, předá dál.
protocol ForwardingServer: FileServer { var base: any FileServer { get } }

extension ForwardingServer {
    func home() async throws -> String { try await base.home() }
    func list(_ folder: String) async throws -> FolderListing { try await base.list(folder) }
    func file(at path: String, followsLink: Bool) async throws -> RemoteFile? { try await base.file(at: path, followsLink: followsLink) }
    func resolve(_ path: String) async throws -> String { try await base.resolve(path) }
    func makeFolder(_ path: String) async throws { try await base.makeFolder(path) }
    func removeFile(_ path: String) async throws { try await base.removeFile(path) }
    func removeEmptyFolder(_ path: String) async throws { try await base.removeEmptyFolder(path) }
    func move(_ path: String, to destination: String, replacing: Bool) async throws { try await base.move(path, to: destination, replacing: replacing) }
    func send(_ file: URL, to path: String, permissions: UInt16, progress: @escaping @Sendable (UInt64) -> Void) async throws {
        try await base.send(file, to: path, permissions: permissions, progress: progress)
    }
    func fetch(_ path: String, to file: URL, progress: @escaping @Sendable (UInt64) -> Void) async throws { try await base.fetch(path, to: file, progress: progress) }
}
