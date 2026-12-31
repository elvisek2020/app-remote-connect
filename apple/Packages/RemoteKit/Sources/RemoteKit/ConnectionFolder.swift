import Foundation
import Observation

/// Pojmenovaná skupina připojení. Popis formátu je v docs/FORMAT.md.
public struct ConnectionFolder: Codable, Sendable, Hashable, Identifiable {
    public static let currentSchema = 1
    public static let longestName = 60

    public enum Icon: String, Sendable, CaseIterable {
        case folder, home, work, server, desktop, laptop, phone, tv, cloud, globe, network, terminal, code, storage, camera, lightbulb,
             wrench, gear, lock, key, star, heart, people, game
    }

    public enum Color: String, Sendable, CaseIterable {
        case blue, teal, green, yellow, orange, red, pink, purple, brown, gray

        /// Barva jako 0xRRGGBB ve světlém a tmavém režimu.
        public var rgb: (light: UInt32, dark: UInt32) {
            switch self {
            case .blue: (0x0A66D8, 0x4C9BFF)
            case .teal: (0x0B7A8A, 0x3CC0D2)
            case .green: (0x23803A, 0x4CC76A)
            case .yellow: (0x946200, 0xF2C230)
            case .orange: (0xB8500A, 0xFF9A45)
            case .red: (0xC22F2F, 0xFF6B63)
            case .pink: (0xBF2F72, 0xFF77AE)
            case .purple: (0x7A3FC4, 0xB98AFF)
            case .brown: (0x80573A, 0xC89B78)
            case .gray: (0x5F6773, 0xA3ABB8)
            }
        }
    }

    public var schema = Self.currentSchema
    public var id: UUID
    public var name: String
    /// Jména, jak jsou v souboru. Hodnotu z novější verze aplikace je potřeba zachovat, proto to nejsou výčty.
    public private(set) var icon: String
    public private(set) var color: String

    public init(id: UUID = UUID(), name: String, icon: Icon = .folder, color: Color = .blue) {
        self.id = id
        self.name = name
        self.icon = icon.rawValue
        self.color = color.rawValue
    }

    /// Ikona k zobrazení; neznámá se ukáže jako složka. Změní se jen přiřazením.
    public var knownIcon: Icon {
        get { Icon(rawValue: icon) ?? .folder }
        set { icon = newValue.rawValue }
    }

    /// Barva k zobrazení; neznámá se ukáže jako modrá. Změní se jen přiřazením.
    public var knownColor: Color {
        get { Color(rawValue: color) ?? .blue }
        set { color = newValue.rawValue }
    }

    /// Název bez mezer na krajích, nebo nil, když ho nejde použít.
    public static func validName(_ text: String) -> String? {
        let name = text.trimmingCharacters(in: .whitespacesAndNewlines)
        return !name.isEmpty && name.isPlain(upTo: longestName) ? name : nil
    }
}

extension ConnectionFolder: StoredItem {
    var displayName: String { name }
    var isWellFormed: Bool { Self.validName(name) == name && icon.isPlain(upTo: 64) && color.isPlain(upTo: 64) }
}

/// Složky na disku se stejnými zárukami jako `ProfileStore`.
@MainActor
@Observable
public final class FolderStore {
    public struct Section: Identifiable {
        /// Nil jsou připojení bez složky.
        public let folder: ConnectionFolder?
        public let profiles: [ConnectionProfile]
        public var id: UUID? { folder?.id }
    }

    /// Podle názvu.
    public private(set) var folders: [ConnectionFolder] = []
    public private(set) var unreadableFiles: [String] = []

    @ObservationIgnored let files: ItemFiles<ConnectionFolder>
    @ObservationIgnored var onEvent: ((StoreEvent) -> Void)?
    @ObservationIgnored private var isInBatch = false

    public init(directory: URL) {
        files = ItemFiles(directory: directory)
        reload()
    }

    public static func defaultDirectory() -> URL {
        URL.applicationSupportDirectory.appending(path: "RemoteApps/Folders", directoryHint: .isDirectory)
    }

    public subscript(id: UUID) -> ConnectionFolder? { folders.first { $0.id == id } }

    public func reload() {
        (folders, unreadableFiles) = files.load()
        onEvent?(.changed)
    }

    /// Mezery na krajích názvu odstraní; nepoužitelný název odmítne s `ProfileStoreError.folderName`.
    public func save(_ folder: ConnectionFolder) throws {
        guard let name = ConnectionFolder.validName(folder.name) else { throw ProfileStoreError.folderName }
        var folder = folder
        folder.name = name
        try write(folder, modified: nil)
    }

    func write(_ folder: ConnectionFolder, modified: Date?) throws {
        try files.write(folder, modified: modified)
        folders = folders.filter { $0.id != folder.id } + [folder]
        if !isInBatch { finish() }
    }

    /// Víc uložení najednou: seřadí a ohlásí je až nakonec.
    func together(_ work: () -> Void) {
        isInBatch = true
        work()
        isInBatch = false
        finish()
    }

    private func finish() {
        folders = ItemFiles.sorted(folders)
        onEvent?(.changed)
    }

    /// Čemu patří soubory, které nejde přečíst. Do takových se nesmí zapisovat.
    var unreadableIDs: Set<UUID> { ItemFiles<ConnectionFolder>.ids(of: unreadableFiles) }

    /// Připojení ze smazané složky zůstanou a jsou bez složky; jejich údaj `folder` se nemění.
    public func delete(_ id: UUID) throws {
        onEvent?(.deleting(id))
        try files.remove(id)
        folders.removeAll { $0.id == id }
    }

    /// Připojení rozdělená do složek v pořadí pro seznam, i s prázdnými složkami. Připojení bez složky jsou poslední
    /// a jejich oddíl chybí, když žádné není.
    public func sections(of profiles: [ConnectionProfile]) -> [Section] {
        let known = Set(folders.map(\.id))
        let groups = Dictionary(grouping: profiles) { $0.folder.flatMap { known.contains($0) ? $0 : nil } }
        return folders.map { Section(folder: $0, profiles: groups[$0.id] ?? []) }
            + (groups[nil].map { [Section(folder: nil, profiles: $0)] } ?? [])
    }
}
