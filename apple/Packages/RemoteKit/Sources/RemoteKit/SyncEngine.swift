import Foundation

/// Poslední známá verze jedné položky. Pravdu má vždycky ta větší, takže se všechna zařízení shodnou, ať se verze
/// dozvědí v jakémkoli pořadí.
struct SyncRecord<Item: StoredItem>: Equatable, Sendable {
    /// Kdy se položka změnila, v milisekundách od roku 1970 podle hodin zařízení, které ji změnilo.
    var modified: Int64
    /// Zařízení, které ji změnilo. Rozhodne, když se čas shoduje.
    var device: String
    /// Nil je náhrobek: položku někdo smazal.
    var item: Item?

    /// Při stejném čase má úprava přednost před smazáním, aby se nic neztratilo.
    static func < (left: Self, right: Self) -> Bool {
        (left.modified, left.item == nil ? 0 : 1, left.device) < (right.modified, right.item == nil ? 0 : 1, right.device)
    }
}

/// Verze položky bez jejího obsahu. U hesel a klíčů si zařízení nic jiného nepamatuje.
struct SyncStamp: Codable, Equatable, Sendable {
    var modified: Int64
    var device: String
    var isDeleted = false

    /// Položka ze souboru s připojeními, kterou ještě žádné sloučení nevidělo.
    static let imported = SyncStamp(modified: 0, device: "import")

    init(modified: Int64, device: String) { (self.modified, self.device) = (modified, device) }

    init<Item>(_ record: SyncRecord<Item>) { (modified, device, isDeleted) = (record.modified, record.device, record.item == nil) }

    /// Podoba, ve které ji nese položka v Klíčence.
    var text: String { "\(modified) \(device)" }

    init?(_ text: String) {
        let parts = text.split(separator: " ").map(String.init)
        guard parts.count == 2, let modified = Int64(parts[0]), modified >= 0, parts[1].isPlain(upTo: 64) else { return nil }
        (self.modified, device) = (modified, parts[1])
    }
}

extension SyncRecord {
    init(_ stamp: SyncStamp, item: Item?) { self.init(modified: stamp.modified, device: stamp.device, item: item) }
}

extension SyncRecord: Codable {
    static var currentSchema: Int { 1 }
    /// Rok 2100. Pozdější čas je poškozený údaj; další úprava by ho neměla čím překonat.
    static var latest: Int64 { 4_102_444_800_000 }

    private enum Key: CodingKey { case schema, modified, deleted, device, item }

    init(from decoder: any Decoder) throws {
        let fields = try decoder.container(keyedBy: Key.self)
        let schema = try fields.decode(Int.self, forKey: .schema)
        guard schema >= Self.currentSchema else { throw ProfileStoreError.unreadable }
        guard schema == Self.currentSchema else { throw ProfileStoreError.newerSchema(schema) }
        modified = try fields.decode(Int64.self, forKey: .modified)
        device = try fields.decode(String.self, forKey: .device)
        guard (0..<Self.latest).contains(modified), device.isPlain(upTo: 64) else { throw ProfileStoreError.unreadable }
        if try !fields.decode(Bool.self, forKey: .deleted) {
            // Položku z novější verze by tahle při uložení ochudila.
            let schema = try fields.nestedContainer(keyedBy: Key.self, forKey: .item).decode(Int.self, forKey: .schema)
            guard schema <= Item.currentSchema else { throw ProfileStoreError.newerSchema(schema) }
            let item = try fields.decode(Item.self, forKey: .item)
            guard item.isWellFormed else { throw ProfileStoreError.unreadable }
            self.item = item
        }
    }

    func encode(to encoder: any Encoder) throws {
        var fields = encoder.container(keyedBy: Key.self)
        try fields.encode(Self.currentSchema, forKey: .schema)
        try fields.encode(modified, forKey: .modified)
        try fields.encode(item == nil, forKey: .deleted)
        try fields.encode(device, forKey: .device)
        try fields.encodeIfPresent(item, forKey: .item)
    }
}

/// Sloučí jedno zařízení s iCloudem. Jen počítá: nic nečte ani nezapisuje.
///
/// Zařízení si u každé položky pamatuje poslední verzi, kterou vidělo (`known`), a z ní pozná vlastní úpravy. U hesel a klíčů
/// zná jen její značku a úpravu pozná podle toho, že položka v Klíčence žádnou nemá. Pravidla:
/// - Maže jen náhrobek. Že položka v iCloudu chybí, neznamená nic: uživatel se mohl odhlásit, vypnout Klíčenku nebo se data
///   teprve stahují. Co v iCloudu není, to tam zařízení nahraje.
/// - Platí poslední změna. Čas nové verze je vždy větší než u té předchozí, takže úprava projde i na zařízení, kterému se
///   hodiny opožďují, a dvě zařízení si položku nepřepisují pořád dokola.
/// - Záznam, který tahle verze nedokáže přečíst, zůstane v iCloudu i v zařízení beze změny.
/// - Nová položka ze souboru s připojeními může být starší než ta na iCloudu, takže s ní prohraje. Náhrobek ale přebije,
///   jinak by import nevrátil, co uživatel smazal.
/// - Náhrobky na iCloudu zůstávají. Podle hodin se jejich stáří poznat nedá a zařízení, které o smazání ještě neví, by
///   položku nahrálo zpátky.
enum SyncEngine {
    struct Local<Item: StoredItem> {
        var item: Item
        /// Kdy se změnil soubor nebo položka v Klíčence; použije se, když zařízení o položce ještě nic neví nebo ji změnilo
        /// s vypnutou synchronizací. Nula je nová položka ze souboru s připojeními.
        var modified: Int64
    }

    enum Cloud<Item: StoredItem> {
        case record(SyncRecord<Item>)
        case unreadable
        /// Zapsala ho novější verze aplikace. Zachází se s ním stejně, jen se o něm uživatel dozví.
        case newer
    }

    struct Outcome<Item: StoredItem> {
        var known: [UUID: SyncRecord<Item>]
        /// Co uložit do zařízení.
        var localWrites: [SyncRecord<Item>] = []
        var localDeletes: [UUID] = []
        var cloudWrites: [UUID: SyncRecord<Item>] = [:]
    }

    /// - Parameters:
    ///   - locked: Položky, které v zařízení nejde přečíst.
    ///   - known: Verze po minulém sloučení a náhrobky z `deletion`.
    static func merge<Item: StoredItem>(
        local: [UUID: Local<Item>], locked: Set<UUID>, known: [UUID: SyncRecord<Item>], cloud: [UUID: Cloud<Item>], now: Int64, device: String
    ) -> Outcome<Item> {
        var outcome = Outcome(known: known)
        for id in Set(local.keys).union(known.keys).union(cloud.keys).subtracting(locked).sorted(by: { $0.uuidString < $1.uuidString }) {
            let here = local[id]
            var mine = known[id]
            if let here {
                if mine?.item != here.item {
                    let theirs: SyncRecord<Item>? = if case .record(let record) = cloud[id] { record } else { nil }
                    if let theirs, theirs.item == here.item, mine.map({ $0 < theirs }) ?? true, theirs.modified >= min(here.modified, now) {
                        // Stejný obsah už v iCloudu je, takže není co hlásit. Později uložený je ale nová verze: tu na
                        // iCloudu mohl mezitím někdo smazat.
                        mine = theirs
                    } else if here.modified == 0 {
                        let deleted = [mine, theirs].compactMap(\.self).filter { $0.item == nil }.max(by: <)
                        mine = SyncRecord(modified: next(after: deleted, at: 0), device: device, item: here.item)
                    } else {
                        mine = SyncRecord(modified: next(after: mine, at: min(here.modified, now)), device: device, item: here.item)
                    }
                }
            } else if mine?.item != nil {
                // Soubor zmizel, aniž by ho uživatel v aplikaci smazal. Když je v iCloudu, vrátí se.
                mine = nil
            }

            switch cloud[id] {
            case .unreadable, .newer: break
            case .record(let theirs):
                if let mine, theirs < mine {
                    outcome.cloudWrites[id] = mine
                } else {
                    if let item = theirs.item {
                        if item != here?.item { outcome.localWrites.append(theirs) }
                    } else if here != nil {
                        outcome.localDeletes.append(id)
                    }
                    mine = theirs
                }
            case nil:
                if let mine, mine.item != nil { outcome.cloudWrites[id] = mine }
            }
            outcome.known[id] = mine
        }
        return outcome
    }

    /// Náhrobek položky, kterou uživatel právě smazal.
    static func deletion<Item: StoredItem>(of known: SyncRecord<Item>?, now: Int64, device: String) -> SyncRecord<Item> {
        SyncRecord(modified: next(after: known, at: now), device: device)
    }

    private static func next<Item>(after known: SyncRecord<Item>?, at time: Int64) -> Int64 {
        min(max(time, (known?.modified ?? -1) + 1, 0), SyncRecord<Item>.latest - 1)
    }
}
