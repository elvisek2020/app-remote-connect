#if DEBUG
import Foundation
import RemoteDesktopCore
import Synchronization

/// Server se soubory v paměti, pro testy a zkoušení obrazovek. Ve vydané aplikaci není.
final class MemoryFileServer: FileServer {
    struct Node: Sendable, Equatable {
        enum Kind: Sendable, Equatable { case file(Data), folder, link(String) }
        var kind: Kind
        var permissions: UInt16 = 0o644

        static func text(_ text: String) -> Node { Node(kind: .file(Data(text.utf8))) }
        static let folder = Node(kind: .folder, permissions: 0o755)
        static func link(_ target: String) -> Node { Node(kind: .link(target)) }
    }

    private struct State {
        var nodes: [String: Node]
        var calls: [String] = []
    }

    private let state: Mutex<State>
    /// Před každým voláním; chybou ho nechá selhat. Dostane jméno volání a cestu.
    private let hook: @Sendable (_ call: String, _ path: String) async throws -> Void
    /// Co o složce server řekne místo pravdy.
    private let lie: @Sendable (_ folder: String, [RemoteFile]) -> [RemoteFile]

    init(
        _ nodes: [String: Node], hook: @escaping @Sendable (String, String) async throws -> Void = { _, _ in },
        lie: @escaping @Sendable (String, [RemoteFile]) -> [RemoteFile] = { $1 }
    ) {
        state = Mutex(State(nodes: nodes.merging(["/": .folder]) { $1 }))
        (self.lie, self.hook) = (lie, hook)
    }

    var nodes: [String: Node] { state.withLock { $0.nodes } }
    var calls: [String] { state.withLock { $0.calls } }
    func put(_ node: Node, at path: String) { state.withLock { $0.nodes[path] = node } }

    private func enter(_ call: String, _ path: String) async throws {
        state.withLock { $0.calls.append("\(call) \(path)") }
        try await hook(call, path)
    }

    private func described(_ path: String, _ node: Node) -> RemoteFile {
        switch node.kind {
        case .file(let data): RemoteFile(path: path, kind: .file, size: UInt64(data.count), modified: Date(timeIntervalSince1970: 1_790_000_000), permissions: node.permissions)
        case .folder: RemoteFile(path: path, kind: .folder, permissions: node.permissions)
        case .link: RemoteFile(path: path, kind: .link)
        }
    }

    private func target(of path: String) -> String {
        if case .link(let target) = nodes[path]?.kind { target } else { path }
    }

    func home() async throws -> String {
        try await enter("home", "")
        return nodes["/home/jana"] == nil ? "/" : "/home/jana"
    }

    func list(_ folder: String) async throws -> FolderListing {
        try await enter("list", folder)
        let nodes = nodes, folder = target(of: folder)
        guard nodes[folder]?.kind == .folder else { throw FileError.missing }
        return FolderListing(files: lie(folder, nodes.filter { RemotePath.parent($0.key) == folder }.sorted { $0.key < $1.key }.map { described($0.key, $0.value) }))
    }

    func file(at path: String, followsLink: Bool) async throws -> RemoteFile? {
        try await enter("stat", path)
        guard let node = nodes[followsLink ? target(of: path) : path] else { return nil }
        return described(path, node)
    }

    func resolve(_ path: String) async throws -> String {
        try await enter("resolve", path)
        return target(of: path)
    }

    func makeFolder(_ path: String) async throws {
        try await enter("mkdir", path)
        put(.folder, at: path)
    }

    func removeFile(_ path: String) async throws {
        try await enter("rm", path)
        try state.withLock {
            guard let node = $0.nodes[path] else { throw FileError.missing }
            if node.kind == .folder { throw FileError.refused }
            $0.nodes[path] = nil
        }
    }

    func removeEmptyFolder(_ path: String) async throws {
        try await enter("rmdir", path)
        try state.withLock {
            guard $0.nodes[path]?.kind == .folder, !$0.nodes.keys.contains(where: { RemotePath.parent($0) == path }) else { throw FileError.refused }
            $0.nodes[path] = nil
        }
    }

    func move(_ path: String, to destination: String, replacing: Bool) async throws {
        try await enter(replacing ? "replace" : "rename", destination)
        try state.withLock {
            guard let node = $0.nodes[path] else { throw FileError.missing }
            if !replacing, $0.nodes[destination] != nil { throw FileError.refused }
            $0.nodes[path] = nil
            $0.nodes[destination] = node
            for (inside, node) in $0.nodes where inside.hasPrefix(path + "/") {
                $0.nodes[inside] = nil
                $0.nodes[destination + inside.dropFirst(path.count)] = node
            }
        }
    }

    func send(_ file: URL, to path: String, permissions: UInt16, progress: @escaping @Sendable (UInt64) -> Void) async throws {
        let data = try Data(contentsOf: file)
        put(Node(kind: .file(data.prefix(data.count / 2)), permissions: permissions), at: path)
        progress(UInt64(data.count / 2))
        try await enter("send", path)
        put(Node(kind: .file(data), permissions: permissions), at: path)
        progress(UInt64(data.count))
    }

    func fetch(_ path: String, to file: URL, progress: @escaping @Sendable (UInt64) -> Void) async throws {
        guard case .file(let data) = nodes[target(of: path)]?.kind else { throw FileError.missing }
        try data.prefix(data.count / 2).write(to: file)
        do {
            try await enter("fetch", path)
        } catch {
            try? FileManager.default.removeItem(at: file)
            throw error
        }
        try data.write(to: file)
        progress(UInt64(data.count))
    }
}

extension FilesModel {
    /// Smyšlené soubory, pro zkoušení obrazovek bez serveru.
    public static func example(_ profile: ConnectionProfile, services: SessionServices) -> FilesModel {
        let server = MemoryFileServer([
            "/home": .folder, "/home/jana": .folder, "/home/jana/Dokumenty": .folder, "/home/jana/Dokumenty/smlouva.pdf": .text("smlouva"), "/home/jana/Zálohy": .folder,
            "/home/jana/.bashrc": .text("# nastavení"), "/home/jana/zpráva.txt": .text("Ahoj"), "/home/jana/fotka z dovolené, hodně dlouhý název souboru.jpeg": .text("obrázek"),
            "/home/jana/web": .link("/home/jana/Dokumenty"),
        ]) { call, _ in if call == "send" || call == "fetch" { try await Task.sleep(for: .milliseconds(300)) } }
        return FilesModel(profile: profile, services: services) { _, _ throws(ConnectionFailure) in Opened(server: server, passphrase: nil) {} }
    }
}
#endif
