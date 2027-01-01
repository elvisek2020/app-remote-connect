import Foundation
import Observation

/// Pojmenovaná skupina připojení. Popis formátu je v docs/FORMAT.md.
public struct ConnectionFolder: Sendable, Hashable, Identifiable {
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
    /// Nadřazená složka. Když neexistuje, je složka na nejvyšší úrovni, ale údaj zůstane.
    public var parent: UUID?
    /// Ruční pořadí mezi sousedními složkami.
    public var order: Int?
    var unknownFields = UnknownFields()

    public init(id: UUID = UUID(), name: String, icon: Icon = .folder, color: Color = .blue, parent: UUID? = nil) {
        self.id = id
        self.name = name
        self.icon = icon.rawValue
        self.color = color.rawValue
        self.parent = parent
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
        let name = text.trimmed
        return !name.isEmpty && name.isPlain(upTo: longestName) ? name : nil
    }

    /// Úpravy z editoru, přenesené na verzi, kterou mezitím uložilo jiné zařízení. Zařazení se mění zvlášť.
    func rebased(from original: ConnectionFolder, onto current: ConnectionFolder) -> ConnectionFolder {
        var result = current
        if name != original.name { result.name = name }
        if icon != original.icon { result.icon = icon }
        if color != original.color { result.color = color }
        return result
    }
}

extension ConnectionFolder: Codable {
    private enum CodingKeys: CodingKey, CaseIterable { case schema, id, name, icon, color, parent, order }

    public init(from decoder: any Decoder) throws {
        let fields = try decoder.container(keyedBy: CodingKeys.self)
        schema = try fields.decode(Int.self, forKey: .schema)
        id = try fields.decode(UUID.self, forKey: .id)
        name = try fields.decode(String.self, forKey: .name)
        icon = try fields.decode(String.self, forKey: .icon)
        color = try fields.decode(String.self, forKey: .color)
        parent = try fields.decodeIfPresent(UUID.self, forKey: .parent)
        order = ConnectionProfile.order(fields, .order)
        unknownFields = try UnknownFields(from: decoder, known: CodingKeys.names)
    }

    public func encode(to encoder: any Encoder) throws {
        try unknownFields.encode(to: encoder, known: CodingKeys.names)
        var fields = encoder.container(keyedBy: CodingKeys.self)
        try fields.encode(schema, forKey: .schema)
        try fields.encode(id, forKey: .id)
        try fields.encode(name, forKey: .name)
        try fields.encode(icon, forKey: .icon)
        try fields.encode(color, forKey: .color)
        try fields.encodeIfPresent(parent, forKey: .parent)
        try fields.encodeIfPresent(order, forKey: .order)
    }
}

extension ConnectionFolder: StoredItem {
    public var displayName: String { name }
    public var isWellFormed: Bool {
        Self.validName(name) == name && icon.isPlain(upTo: 64) && color.isPlain(upTo: 64) && ConnectionProfile.isOrder(order)
    }
}

/// Složky na disku. Jak jsou zanořené a v jakém pořadí se ukážou, počítá `ConnectionTree`.
@Observable
public final class FolderStore: ItemStore<ConnectionFolder> {
    public var folders: [ConnectionFolder] { items }

    public static func defaultDirectory() -> URL { .remoteApps("Folders") }

    /// Mezery na krajích názvu odstraní; nepoužitelný název odmítne s `ProfileStoreError.folderName`.
    override func checked(_ item: ConnectionFolder) throws -> ConnectionFolder {
        guard let name = ConnectionFolder.validName(item.name) else { throw ProfileStoreError.folderName }
        var folder = item
        folder.name = name
        return folder
    }
}
