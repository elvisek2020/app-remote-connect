import Foundation

/// Kam v seznamu položku pustit.
public enum Placement: Hashable, Sendable {
    case before(UUID)
    case after(UUID)

    var target: UUID {
        switch self {
        case .before(let id), .after(let id): id
        }
    }
}

/// Co se řadí ručně mezi sourozenci.
protocol Sortable: Identifiable where ID == UUID {
    var order: Int? { get set }
}

extension ConnectionProfile: Sortable {}
extension ConnectionFolder: Sortable {}

/// Složky a připojení, jak se mají ukázat, podle pravidel v docs/FORMAT.md. Jen počítá: úpravy vrací jako položky k uložení.
///
/// Data z jiných zařízení můžou mít cyklus, moc úrovní nebo odkaz na složku, která tu není. Zobrazení se s tím vyrovná všude
/// stejně a soubory se kvůli tomu nemění.
public struct ConnectionTree: Sendable {
    /// Kolik úrovní složek se nejvýš ukáže.
    public static let deepest = 8
    private static let step = 1024

    /// Složka s tím, co je přímo v ní.
    public struct Section: Identifiable, Sendable {
        /// Nil jsou připojení bez složky.
        public let folder: ConnectionFolder?
        /// 1 až `deepest`.
        public let level: Int
        public let profiles: [ConnectionProfile]
        /// Kolik připojení je v ní i v podsložkách.
        public let count: Int
        public var id: UUID? { folder?.id }
    }

    private let folders: [UUID: ConnectionFolder]
    private let profiles: [UUID: ConnectionProfile]
    /// Zobrazená nadřazená složka; chybí u složek na nejvyšší úrovni.
    private let parents: [UUID: UUID]
    private let subfolders: [UUID?: [UUID]]
    private let contents: [UUID?: [UUID]]
    /// Všechny složky odshora dolů.
    private let ordered: [UUID]
    /// Úroveň složky a kolik připojení je v ní i v podsložkách. Seznam se na obojí ptá u každého řádku.
    private let levels: [UUID: Int], counts: [UUID: Int]
    /// Kolikátá položka je mezi sousedy. Jestli jde posunout, se seznam ptá taky u každého řádku.
    private let folderPositions: [UUID: Int], profilePositions: [UUID: Int]

    /// - Parameters: Složky a připojení podle názvu, jak je drží úložiště.
    init(folders: [ConnectionFolder], profiles: [ConnectionProfile]) {
        self.folders = Dictionary(uniqueKeysWithValues: folders.map { ($0.id, $0) })
        self.profiles = Dictionary(uniqueKeysWithValues: profiles.map { ($0.id, $0) })
        let known = self.folders, parents = Self.parents(folders)
        self.parents = parents
        let subfolders = Dictionary(grouping: folders) { parents[$0.id] }.mapValues { Self.sorted($0).map(\.id) }
        let contents = Dictionary(grouping: profiles) { $0.folder.flatMap { known[$0]?.id } }.mapValues { Self.sorted($0).map(\.id) }
        var ordered: [UUID] = [], levels: [UUID: Int] = [:], counts: [UUID: Int] = [:]
        /// - Returns: Kolik připojení je v těchhle složkách.
        func visit(_ folders: [UUID], _ level: Int) -> Int {
            folders.reduce(0) { total, id in
                ordered.append(id)
                levels[id] = level
                let count = visit(subfolders[id] ?? [], level + 1) + (contents[id]?.count ?? 0)
                counts[id] = count
                return total + count
            }
        }
        _ = visit(subfolders[nil] ?? [], 1)
        (self.subfolders, self.contents) = (subfolders, contents)
        (self.ordered, self.levels, self.counts) = (ordered, levels, counts)
        (folderPositions, profilePositions) = (Self.positions(subfolders), Self.positions(contents))
    }

    /// Nejdřív podle čísla, za nimi bez čísla. Shodu rozhodne název, podle kterého už seřazené jsou.
    private static func sorted<Item: Sortable>(_ items: [Item]) -> [Item] {
        items.enumerated().sorted { ($0.element.order ?? .max, $0.offset) < ($1.element.order ?? .max, $1.offset) }.map(\.element)
    }

    private static func positions(_ lists: [UUID?: [UUID]]) -> [UUID: Int] {
        Dictionary(uniqueKeysWithValues: lists.values.flatMap { $0.enumerated().map { ($0.element, $0.offset) } })
    }

    private static func parents(_ folders: [ConnectionFolder]) -> [UUID: UUID] {
        let known = Set(folders.map(\.id))
        var parents: [UUID: UUID] = [:]
        for folder in folders {
            if let parent = folder.parent, parent != folder.id, known.contains(parent) { parents[folder.id] = parent }
        }
        // Cyklus se rozpojí u složky s nejmenším id.
        var finished: Set<UUID> = []
        for folder in folders {
            var path: [UUID] = [], positions: [UUID: Int] = [:]
            var next: UUID? = folder.id
            while let id = next, !finished.contains(id) {
                if let start = positions[id] {
                    if let first = path[start...].min(by: { $0.uuidString < $1.uuidString }) { parents[first] = nil }
                    break
                }
                positions[id] = path.count
                path.append(id)
                next = parents[id]
            }
            finished.formUnion(path)
        }
        // Co je moc hluboko, patří pod svého předka z předposlední povolené úrovně.
        var depths: [UUID: Int] = [:], anchors: [UUID: UUID] = [:]
        for folder in folders {
            var path: [UUID] = []
            var next: UUID? = folder.id
            while let id = next, depths[id] == nil {
                path.append(id)
                next = parents[id]
            }
            for id in path.reversed() {
                let parent = parents[id], depth = parent.flatMap { depths[$0] }.map { $0 + 1 } ?? 1
                depths[id] = depth
                anchors[id] = depth == deepest - 1 ? id : parent.flatMap { anchors[$0] }
            }
        }
        for (id, depth) in depths where depth > deepest { parents[id] = anchors[id] }
        return parents
    }

    // MARK: - Zobrazení

    /// Složka a připojení podle id. Na rozdíl od úložiště je nehledá mezi všemi, seznam se ptá u každého řádku.
    public func folder(_ id: UUID) -> ConnectionFolder? { folders[id] }
    public func profile(_ id: UUID) -> ConnectionProfile? { profiles[id] }

    /// Podsložky ve složce, nil je nejvyšší úroveň.
    public func folders(in folder: UUID?) -> [ConnectionFolder] { (subfolders[folder] ?? []).compactMap { folders[$0] } }

    /// Připojení přímo ve složce, nil jsou připojení bez složky.
    public func profiles(in folder: UUID?) -> [ConnectionProfile] { (contents[folder] ?? []).compactMap { profiles[$0] } }

    /// Všechny složky odshora dolů, podsložky hned za svou složkou.
    public var allFolders: [ConnectionFolder] { ordered.compactMap { folders[$0] } }

    /// Celý seznam po složkách, i prázdných. Připojení bez složky jsou poslední a jejich oddíl chybí, když žádné není.
    public var sections: [Section] {
        let loose = profiles(in: nil)
        return allFolders.map { Section(folder: $0, level: level(of: $0.id), profiles: profiles(in: $0.id), count: count(in: $0.id)) }
            + (loose.isEmpty ? [] : [Section(folder: nil, level: 1, profiles: loose, count: loose.count)])
    }

    /// Oblíbená připojení ze všech složek podle názvu.
    public var favorites: [ConnectionProfile] { ItemFiles.sorted(profiles.values.filter(\.isFavorite)) }

    /// Kolik připojení je ve složce i v podsložkách.
    public func count(in folder: UUID) -> Int { counts[folder] ?? 0 }

    /// Připojení ve složce i v podsložkách v pořadí, v jakém jsou v rozbaleném seznamu.
    public func allProfiles(in folder: UUID) -> [ConnectionProfile] {
        var all: [ConnectionProfile] = []
        func add(_ folder: UUID) {
            subfolders[folder]?.forEach(add)
            all += profiles(in: folder)
        }
        add(folder)
        return all
    }

    /// Připojení ze všech složek, která mají každé slovo v názvu, v adrese nebo v názvu některé nadřazené složky. Jsou podle
    /// názvu, protože ruční pořadí platí jen uvnitř složky.
    public func search(_ text: String) -> [ConnectionProfile] {
        let words = text.searchable.split(whereSeparator: \.isWhitespace)
        guard !words.isEmpty else { return [] }
        return ItemFiles.sorted(profiles.values.filter { profile in
            let path = folder(of: profile).map { self.path(to: $0.id).map(\.name) } ?? []
            // Oddělené řádkem, aby slovo nesedělo přes hranici dvou údajů.
            let all = ([profile.displayName, profile.address, profile.endpoint.description] + path).joined(separator: "\n").searchable
            return words.allSatisfy { all.contains($0) }
        })
    }

    /// 1 až `deepest`, 0 u složky, která tu není.
    public func level(of folder: UUID) -> Int { levels[folder] ?? 0 }

    /// Zobrazená nadřazená složka.
    public func parent(of folder: UUID) -> UUID? { parents[folder] }

    /// Složka, ve které se připojení ukazuje.
    public func folder(of profile: ConnectionProfile) -> ConnectionFolder? { profile.folder.flatMap { folders[$0] } }

    /// Složky od nejvyšší úrovně až k téhle včetně.
    public func path(to folder: UUID) -> [ConnectionFolder] {
        var path: [ConnectionFolder] = []
        var next = folders[folder]
        while let found = next {
            path.insert(found, at: 0)
            next = parents[found.id].flatMap { folders[$0] }
        }
        return path
    }

    /// Kolik úrovní zabere složka s podsložkami.
    private func height(of folder: UUID) -> Int { 1 + ((subfolders[folder] ?? []).map(height).max() ?? 0) }

    /// Jestli se do složky vejde nová podsložka.
    public func canAddFolder(to parent: UUID?) -> Bool { parent.map { folders[$0] != nil && level(of: $0) < Self.deepest } ?? true }

    /// Jestli jde složka i s podsložkami přesunout do jiné. Nil je nejvyšší úroveň.
    public func canMove(folder id: UUID, to parent: UUID?) -> Bool {
        guard folders[id] != nil else { return false }
        guard let parent else { return true }
        let path = path(to: parent)
        return !path.isEmpty && !path.contains { $0.id == id } && path.count + height(of: id) <= Self.deepest
    }

    // MARK: - Připojení

    /// Přesun na konec jiné složky. Prázdný výsledek znamená, že už v ní je.
    public func moving(profile id: UUID, to folder: UUID?) -> [ConnectionProfile] {
        guard var profile = profiles[id], self.folder(of: profile)?.id != folder else { return [] }
        (profile.folder, profile.order) = (folder, nil)
        return [profile]
    }

    /// Přesun vedle jiného připojení, i do jeho složky.
    /// - Returns: Připojení, která se změnila a je potřeba uložit.
    public func moving(profile id: UUID, _ placement: Placement) -> [ConnectionProfile] {
        guard var profile = profiles[id], let target = profiles[placement.target], id != target.id else { return [] }
        let folder = folder(of: target)?.id
        let isMoved = self.folder(of: profile)?.id != folder
        if isMoved { (profile.folder, profile.order) = (folder, nil) }
        return Self.placing(profile, placement, among: profiles(in: folder), always: isMoved)
    }

    /// Posun o jedno místo mezi sousedy.
    public func moving(profile id: UUID, up: Bool) -> [ConnectionProfile] {
        guard let profile = profiles[id], let placement = neighbour(profilePositions[id], contents[folder(of: profile)?.id], up) else { return [] }
        return moving(profile: id, placement)
    }

    public func canMove(profile id: UUID, up: Bool) -> Bool {
        profiles[id].map { neighbour(profilePositions[id], contents[folder(of: $0)?.id], up) != nil } ?? false
    }

    /// Zruší ruční pořadí připojení ve složce.
    public func sortingProfiles(in folder: UUID?) -> [ConnectionProfile] { Self.unordered(profiles(in: folder)) }

    // MARK: - Složky

    /// Přesun na konec jiné složky. Nil je nejvyšší úroveň.
    /// - Returns: Složky, které se změnily a je potřeba uložit; nil, když se tam složka nevejde.
    public func moving(folder id: UUID, to parent: UUID?) -> [ConnectionFolder]? {
        guard canMove(folder: id, to: parent) else { return nil }
        guard var folder = folders[id], parents[id] != parent else { return [] }
        (folder.parent, folder.order) = (parent, nil)
        return keepingShape([folder], moved: id, to: parent)
    }

    /// Přesun vedle jiné složky, i pod její nadřazenou.
    public func moving(folder id: UUID, _ placement: Placement) -> [ConnectionFolder]? {
        guard folders[placement.target] != nil else { return nil }
        let parent = parents[placement.target]
        guard canMove(folder: id, to: parent) else { return nil }
        guard var folder = folders[id], id != placement.target else { return [] }
        let isMoved = parents[id] != parent
        if isMoved { (folder.parent, folder.order) = (parent, nil) }
        let changed = Self.placing(folder, placement, among: folders(in: parent), always: isMoved)
        return isMoved ? keepingShape(changed, moved: id, to: parent) : changed
    }

    public func moving(folder id: UUID, up: Bool) -> [ConnectionFolder] {
        guard let placement = neighbour(folderPositions[id], subfolders[parents[id]], up) else { return [] }
        return moving(folder: id, placement) ?? []
    }

    public func canMove(folder id: UUID, up: Bool) -> Bool { neighbour(folderPositions[id], subfolders[parents[id]], up) != nil }

    /// Zruší ruční pořadí podsložek, nil jsou složky na nejvyšší úrovni.
    public func sortingFolders(in parent: UUID?) -> [ConnectionFolder] { Self.unordered(folders(in: parent)) }

    /// Co se změní smazáním složky: její obsah přejde do nadřazené. Když žádná není, nemění se nic, protože odkaz na složku,
    /// která není, znamená nejvyšší úroveň.
    func deleting(folder id: UUID) -> (folders: [ConnectionFolder], profiles: [ConnectionProfile]) {
        guard let parent = parents[id] else { return ([], []) }
        // Složka z cyklu, která je sama na nejvyšší úrovni, tam zůstane. Jinak by mohla skončit sama v sobě.
        let inner = folders.values.filter { $0.parent == id && parents[$0.id] != nil }.map { folder in
            var folder = folder
            (folder.parent, folder.order) = (parent, nil)
            return folder
        }
        return (inner, (contents[id] ?? []).flatMap { moving(profile: $0, to: parent) })
    }

    /// Doplní k přesunutým složkám další, které se musí změnit, aby zbytek stromu zůstal, jak byl vidět. Jindy než u cyklů a
    /// moc hlubokého zanoření žádné nejsou.
    private func keepingShape(_ changed: [ConnectionFolder], moved id: UUID, to parent: UUID?) -> [ConnectionFolder] {
        var wanted = parents, all = folders, saved: Set<UUID> = []
        wanted[id] = parent
        for folder in changed {
            all[folder.id] = folder
            saved.insert(folder.id)
        }
        while true {
            let shown = Self.parents(Array(all.values))
            let wrong = all.keys.filter { shown[$0] != wanted[$0] && all[$0]?.parent != wanted[$0] }
            if wrong.isEmpty { return saved.compactMap { all[$0] } }
            for id in wrong { all[id]?.parent = wanted[id] }
            saved.formUnion(wrong)
        }
    }

    // MARK: - Pořadí

    private func neighbour(_ index: Int?, _ siblings: [UUID]?, _ up: Bool) -> Placement? {
        guard let siblings, let index else { return nil }
        if up { return index > 0 ? .before(siblings[index - 1]) : nil }
        return index + 1 < siblings.count ? .after(siblings[index + 1]) : nil
    }

    private static func unordered<Item: Sortable>(_ items: [Item]) -> [Item] {
        items.filter { $0.order != nil }.map {
            var item = $0
            item.order = nil
            return item
        }
    }

    /// - Parameter always: Položka se mění i tehdy, když na tom místě skončí sama.
    private static func placing<Item: Sortable>(_ item: Item, _ placement: Placement, among siblings: [Item], always: Bool) -> [Item] {
        let others = siblings.filter { $0.id != item.id }
        guard let target = others.firstIndex(where: { $0.id == placement.target }) else { return [] }
        let index = if case .before = placement { target } else { target + 1 }
        if !always, siblings.firstIndex(where: { $0.id == item.id }) == index { return [] }
        var item = item
        if let order = order(between: index > 0 ? others[index - 1] : nil, index < others.count ? others[index] : nil) {
            item.order = order
            return [item]
        }
        var result = others
        result.insert(item, at: index)
        return result.enumerated().compactMap { position, sibling in
            let order = (position + 1) * step
            if sibling.order == order, sibling.id != item.id || !always { return nil }
            var sibling = sibling
            sibling.order = order
            return sibling
        }
    }

    /// Číslo mezi sousedy, nebo nil, když tam místo není.
    private static func order<Item: Sortable>(between previous: Item?, _ next: Item?) -> Int? {
        switch (previous.map(\.order), next.map(\.order)) {
        case (.some(let previous?), .some(let next?)): next - previous >= 2 ? previous + (next - previous) / 2 : nil
        case (nil, .some(let next?)): next > 0 ? next / 2 : nil
        case (.some(let previous?), nil): previous <= ConnectionProfile.largestOrder - step ? previous + step : nil
        default: nil
        }
    }
}

extension String {
    /// Text pro hledání: bez diakritiky a velkých písmen, stejně jako v aplikaci pro Windows.
    fileprivate var searchable: String {
        String(String.UnicodeScalarView(decomposedStringWithCanonicalMapping.unicodeScalars.filter { $0.properties.generalCategory != .nonspacingMark })).lowercased()
    }
}
