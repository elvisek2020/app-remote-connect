import Foundation
import RdpBackend

/// Složka z tohoto zařízení, kterou Windows uvidí jako disk RemoteApps.
public struct SharedFolder: Codable, Hashable, Sendable {
    public let name: String
    /// Na iPhonu a iPadu nese i povolení ke složce mimo aplikaci.
    private let bookmark: Data

    /// - Parameter url: Složka z okna systému.
    public init(_ url: URL) throws {
        let folder = ScopedFile(url)
        name = FileNames.shown(url.lastPathComponent)
        bookmark = try folder.url.bookmarkData()
    }

    /// Složka, jak je dostupná teď. Nil, když tu není. Síťový disk může odpovídat dlouho, proto mimo hlavní vlákno.
    ///
    /// - Returns: `renewed`, když se má záznam uložit znovu, aby fungoval i příště.
    @concurrent
    func open() async -> (folder: RdpSharedFolder, renewed: SharedFolder?)? {
        var isStale = false
        guard let url = try? URL(resolvingBookmarkData: bookmark, options: .withoutUI, bookmarkDataIsStale: &isStale) else { return nil }
        let access = ScopedFile(url)
        // Záznam jde za složkou i do koše.
        guard !url.pathComponents.contains(where: [".Trash", ".Trashes"].contains),
              (try? url.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true else { return nil }
        return (RdpSharedFolder(path: url.path(percentEncoded: false), access: access), isStale ? try? SharedFolder(url) : nil)
    }
}

/// Sdílené složky podle připojení. Jen v tomto zařízení: nesynchronizují se a export ani import o nich neví.
@MainActor
public final class SharedFolders {
    private struct Entry: Codable {
        /// Server, kterému uživatel složku povolil. Import i synchronizace můžou stejnému připojení změnit adresu a cizí
        /// počítač se k souborům dostat nesmí.
        let server: String
        let folder: SharedFolder
    }

    private static let key = "sharedFolders"
    private let defaults: UserDefaults

    public init(_ defaults: UserDefaults) { self.defaults = defaults }

    /// Složka, kterou připojení opravdu sdílí.
    public func folder(of profile: ConnectionProfile) -> SharedFolder? {
        guard profile.kind == .windows, let entry = entries[profile.id.uuidString], entry.server == profile.server(for: .screenSharing) else { return nil }
        return entry.folder
    }

    /// - Parameter profile: Připojení, jak ho uživatel viděl, když složku povolil.
    public func set(_ folder: SharedFolder?, for profile: ConnectionProfile) {
        entries[profile.id.uuidString] = folder.flatMap { folder in
            profile.kind == .windows ? profile.server(for: .screenSharing).map { Entry(server: $0, folder: folder) } : nil
        }
    }

    /// Zapomene složky připojení, která už nejsou. Kdyby se některé vrátilo importem nebo z jiného zařízení, nic sdílet nemá.
    public func keep(only profiles: [ConnectionProfile]) {
        let ids = Set(profiles.map(\.id.uuidString)), kept = entries.filter { ids.contains($0.key) }
        if kept.count != entries.count { entries = kept }
    }

    private var entries: [String: Entry] {
        get { defaults.data(forKey: Self.key).flatMap { try? JSONDecoder().decode([String: Entry].self, from: $0) } ?? [:] }
        set { defaults.set(newValue.isEmpty ? nil : try? JSONEncoder().encode(newValue), forKey: Self.key) }
    }
}
