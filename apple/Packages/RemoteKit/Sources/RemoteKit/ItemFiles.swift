import Foundation

/// Co se ukládá po jednom do souborů JSON a synchronizuje mezi zařízeními.
public protocol StoredItem: Codable, Sendable, Hashable, Identifiable where ID == UUID {
    /// Verze formátu souboru. Novější formát aplikace neotevře ani nepřepíše.
    static var currentSchema: Int { get }
    var displayName: String { get }
    /// Údaje jsou v mezích, jaké vyrobí tahle aplikace. Kontroluje se u všeho, co nepřišlo z jejích úprav.
    var isWellFormed: Bool { get }
}

public enum ProfileStoreError: Error, LocalizedError, Equatable {
    /// Soubor zapsala novější verze aplikace.
    case newerSchema(Int)
    /// Totéž, jen má známou verzi a neznámý druh připojení. Zbytek položky je v pořádku.
    case newerKind(UUID)
    /// Na místě souboru je jiný, který nejde přečíst.
    case unreadable
    /// Název složky je prázdný nebo moc dlouhý.
    case folderName
    /// Totéž u přístupových údajů a tunelu.
    case name
    /// Přístupové údaje nemají účet, nebo je v něm něco, co tam nepatří.
    case username
    /// Tunelu chybí server nebo účet.
    case tunnel
    /// Odkaz nemá platnou adresu.
    case link
    /// Složka by vyšla hlouběji než na `ConnectionTree.deepest`, nebo sama do sebe.
    case folderDepth

    public var errorDescription: String? {
        switch self {
        case .newerSchema, .newerKind: "Soubor uložila novější verze aplikace. Tahle ho nepřepíše, nejdřív ji aktualizuj."
        case .unreadable: "Uložený soubor je poškozený, takže ho aplikace nepřepíše."
        case .folderName: "Název složky musí mít 1 až \(ConnectionFolder.longestName) znaků."
        case .name: "Název musí mít 1 až \(ConnectionFolder.longestName) znaků."
        case .username: "Vyplň uživatele, nejvýš 256 znaků."
        case .tunnel: "Vyplň adresu, port a uživatele SSH serveru, nebo vyber přístupové údaje."
        case .link: "Vyplň adresu webu, třeba https://nas.local. Jméno a heslo do ní nepatří."
        case .folderDepth: "Sem složka nejde přesunout. Složky můžou mít nejvýš \(ConnectionTree.deepest) úrovní."
        }
    }
}

extension ProfileStoreError {
    /// Položku `id` zapsala novější verze aplikace. O poškozené to neplatí.
    func isNewer(_ id: UUID) -> Bool {
        switch self {
        case .newerSchema: true
        case .newerKind(let found): found == id
        default: false
        }
    }
}

enum StoreEvent: Equatable {
    case changed
    /// Uživatel položku právě maže; hlásí se předem ze stejného důvodu jako `SecretChange.deleting`. Soubor, který jen zmizel,
    /// tuhle zprávu nevyvolá.
    case deleting(UUID)
}

extension Date {
    /// Čas nové položky ze souboru s připojeními. Jak je stará, se neví, takže při synchronizaci prohraje s tou na iCloudu.
    static let imported = Date(timeIntervalSince1970: 0)
    /// Čas položky, která vznikla převodem ze starší podoby. Prohraje s čímkoli na iCloudu, i se smazáním.
    static let converted = Date(timeIntervalSince1970: 1)
    /// Čas položky ze souboru, kterou už synchronizace viděla.
    static let mergedImport = Date(timeIntervalSince1970: 2)
}

struct SchemaHeader: Decodable { var schema: Int }

/// Jeden soubor JSON na položku. Poškozený nebo novější soubor zůstane beze změny a ostatní se načtou.
struct ItemFiles<Item: StoredItem> {
    let directory: URL

    /// - Parameter inspect: Dostane i původní obsah souboru, ve kterém může být něco ze starší verze.
    func load(inspect: (Item, Data) -> Void = { _, _ in }) -> (items: [Item], unreadable: [String], newer: Set<UUID>) {
        var loaded: [Item] = []
        var unreadable: [String] = []
        var newer: Set<UUID> = []
        let files = (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? []
        for file in files where file.pathExtension == "json" {
            // Jméno souboru je klíč: kopie pod jiným jménem by přepisovala originál.
            do {
                let data = try Data(contentsOf: file), item = try Self.decode(data)
                guard file.deletingPathExtension().lastPathComponent == item.id.uuidString else { throw ProfileStoreError.unreadable }
                loaded.append(item)
                inspect(item, data)
            } catch {
                unreadable.append(file.lastPathComponent)
                if let id = Self.ids(of: [file.lastPathComponent]).first, (error as? ProfileStoreError)?.isNewer(id) == true { newer.insert(id) }
            }
        }
        return (Self.sorted(loaded), unreadable.sorted(), newer)
    }

    /// - Parameter modified: Kdy položka vznikla na jiném zařízení, nebo `imported`.
    func write(_ item: Item, modified: Date? = nil) throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let file = url(for: item.id)
        if FileManager.default.fileExists(atPath: file.path) {
            do {
                guard try Self.decode(Data(contentsOf: file)).id == item.id else { throw ProfileStoreError.unreadable }
            } catch let error as ProfileStoreError { throw error } catch { throw ProfileStoreError.unreadable }
        }
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let modified else { return try encoder.encode(item).write(to: file, options: .atomic) }
        // Na místo se soubor dostane až se svým časem. S časem zápisu by po pádu aplikace vypadal jako pozdější úprava.
        let draft = directory.appending(path: "\(item.id.uuidString).tmp")
        do {
            try encoder.encode(item).write(to: draft)
            try FileManager.default.setAttributes([.modificationDate: modified], ofItemAtPath: draft.path)
            guard rename(draft.path, file.path) == 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        } catch {
            try? FileManager.default.removeItem(at: draft)
            throw error
        }
    }

    func remove(_ id: UUID) throws { try FileManager.default.removeItem(at: url(for: id)) }

    func modified(_ id: UUID) -> Date? {
        (try? FileManager.default.attributesOfItem(atPath: url(for: id).path))?[.modificationDate] as? Date
    }

    /// Změní jen čas, obsah nechá.
    func setModified(_ date: Date, _ id: UUID) throws { try FileManager.default.setAttributes([.modificationDate: date], ofItemAtPath: url(for: id).path) }

    static func decode(_ data: Data) throws -> Item {
        let schema = try JSONDecoder().decode(SchemaHeader.self, from: data).schema
        guard schema <= Item.currentSchema else { throw ProfileStoreError.newerSchema(schema) }
        return try JSONDecoder().decode(Item.self, from: data)
    }

    static func sorted(_ items: [Item]) -> [Item] {
        items.sorted {
            let order = $0.displayName.localizedStandardCompare($1.displayName)
            return order == .orderedSame ? $0.id.uuidString < $1.id.uuidString : order == .orderedAscending
        }
    }

    /// Položky, kterým patří nečitelné soubory. Velikost písmen ve jméně disk obvykle nerozlišuje.
    static func ids(of files: [String]) -> Set<UUID> {
        Set(files.compactMap { UUID(uuidString: String($0.dropLast(".json".count))) })
    }

    private func url(for id: UUID) -> URL { directory.appending(path: "\(id.uuidString).json") }
}

extension Unicode.Scalar {
    /// Řídicí znaky, konce řádků a přepínání směru textu: v názvu nebo adrese by jen něco předstíraly.
    var isDeceptive: Bool {
        properties.generalCategory == .control || "\u{2028}\u{2029}\u{202A}\u{202B}\u{202C}\u{202D}\u{202E}\u{2066}\u{2067}\u{2068}\u{2069}".unicodeScalars.contains(self)
    }
}

extension String {
    var trimmed: String { trimmingCharacters(in: .whitespacesAndNewlines) }

    /// Adresa počítače bez mezer a neviditelných znaků.
    var isHost: Bool { isPlain(upTo: 255) && !unicodeScalars.contains { $0.properties.isWhitespace || $0.properties.generalCategory == .format } }

    /// Bez znaků, které něco předstírají, a ne delší. Jeden viditelný znak může mít libovolně mnoho bajtů, proto se hlídá
    /// obojí.
    func isPlain(upTo length: Int) -> Bool {
        utf8.count <= length * 32 && count <= length && !unicodeScalars.contains(where: \.isDeceptive)
    }
}
