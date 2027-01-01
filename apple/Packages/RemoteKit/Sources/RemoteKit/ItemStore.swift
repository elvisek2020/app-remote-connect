import Foundation
import Observation

/// Položky na disku, jeden soubor JSON na položku. Poškozený nebo novější soubor zůstane beze změny a ostatní se načtou.
@MainActor
@Observable
public class ItemStore<Item: StoredItem> {
    /// Podle názvu.
    public private(set) var items: [Item] = []
    /// Názvy souborů, které se nepodařilo přečíst.
    public private(set) var unreadableFiles: [String] = []
    /// Položky z nich, které uložila novější verze aplikace. Ostatní jsou poškozené.
    public private(set) var newerItems: Set<UUID> = []

    @ObservationIgnored let files: ItemFiles<Item>
    @ObservationIgnored var onEvent: ((StoreEvent) -> Void)?
    @ObservationIgnored private var isInBatch = false

    public init(directory: URL) {
        files = ItemFiles(directory: directory)
        reload()
    }

    public subscript(id: UUID) -> Item? { items.first { $0.id == id } }

    public func reload() {
        (items, unreadableFiles, newerItems) = files.load { inspect($0, $1) }
        onEvent?(.changed)
    }

    /// Položka a soubor, ze kterého se zrovna načetla.
    func inspect(_ item: Item, _ data: Data) {}

    /// Položka v podobě k uložení, nebo důvod, proč uložit nejde.
    func checked(_ item: Item) throws -> Item { item }

    /// Soubor, který tahle verze nedokáže přečíst, nepřepíše a vyhodí `ProfileStoreError`.
    public func save(_ item: Item) throws { try write(checked(item), modified: nil) }

    func write(_ item: Item, modified: Date?) throws {
        try files.write(item, modified: modified)
        items = items.filter { $0.id != item.id } + [item]
        if !isInBatch { finish() }
    }

    /// Víc uložení najednou: seřadí a ohlásí je až nakonec.
    func together(_ work: () throws -> Void) rethrows {
        guard !isInBatch else { return try work() }
        isInBatch = true
        defer {
            isInBatch = false
            finish()
        }
        try work()
    }

    private func finish() {
        items = ItemFiles.sorted(items)
        onEvent?(.changed)
    }

    /// Soubory, které nejde přečíst, protože jsou poškozené.
    public var damagedFiles: [String] { unreadableFiles.filter { newerItems.isDisjoint(with: ItemFiles<Item>.ids(of: [$0])) } }

    /// Čemu patří soubory, které nejde přečíst. Do takových se nesmí zapisovat.
    var unreadableIDs: Set<UUID> { ItemFiles<Item>.ids(of: unreadableFiles) }

    public func delete(_ id: UUID) throws {
        onEvent?(.deleting(id))
        try files.remove(id)
        items.removeAll { $0.id == id }
    }
}

extension URL {
    static func remoteApps(_ directory: String) -> URL {
        URL.applicationSupportDirectory.appending(path: "RemoteApps/\(directory)", directoryHint: .isDirectory)
    }
}
