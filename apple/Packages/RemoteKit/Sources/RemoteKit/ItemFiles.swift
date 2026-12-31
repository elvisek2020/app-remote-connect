import Foundation

/// Co se ukládá po jednom do souborů JSON a synchronizuje mezi zařízeními.
protocol StoredItem: Codable, Sendable, Hashable, Identifiable where ID == UUID {
    /// Verze formátu souboru. Novější formát aplikace neotevře ani nepřepíše.
    static var currentSchema: Int { get }
    var displayName: String { get }
    /// Údaje jsou v mezích, jaké vyrobí tahle aplikace. Kontroluje se u všeho, co nepřišlo z jejích úprav.
    var isWellFormed: Bool { get }
}

public enum ProfileStoreError: Error, LocalizedError, Equatable {
    /// Soubor zapsala novější verze aplikace.
    case newerSchema(Int)
    /// Na místě souboru je jiný, který nejde přečíst.
    case unreadable
    /// Název složky je prázdný nebo moc dlouhý.
    case folderName

    public var errorDescription: String? {
        switch self {
        case .newerSchema: "Soubor uložila novější verze aplikace. Tahle ho nepřepíše, nejdřív ji aktualizuj."
        case .unreadable: "Uložený soubor je poškozený, takže ho aplikace nepřepíše."
        case .folderName: "Název složky musí mít 1 až \(ConnectionFolder.longestName) znaků."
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
}

struct SchemaHeader: Decodable { var schema: Int }

/// Jeden soubor JSON na položku. Poškozený nebo novější soubor zůstane beze změny a ostatní se načtou.
struct ItemFiles<Item: StoredItem> {
    let directory: URL

    func load() -> (items: [Item], unreadable: [String]) {
        var loaded: [Item] = []
        var unreadable: [String] = []
        let files = (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? []
        for file in files where file.pathExtension == "json" {
            // Jméno souboru je klíč: kopie pod jiným jménem by přepisovala originál.
            if let item = try? Self.decode(Data(contentsOf: file)), file.deletingPathExtension().lastPathComponent == item.id.uuidString {
                loaded.append(item)
            } else {
                unreadable.append(file.lastPathComponent)
            }
        }
        return (Self.sorted(loaded), unreadable.sorted())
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
    /// Bez znaků, které něco předstírají, a ne delší. Jeden viditelný znak může mít libovolně mnoho bajtů, proto se hlídá
    /// obojí.
    func isPlain(upTo length: Int) -> Bool {
        utf8.count <= length * 32 && count <= length && !unicodeScalars.contains(where: \.isDeceptive)
    }
}
