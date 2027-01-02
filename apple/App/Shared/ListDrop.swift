import Foundation
import RemoteKit

/// Řádek seznamu. Zároveň místo, na které jde něco pustit.
enum ListRow: Hashable {
    case favoritesHeader
    /// Připojení ukázané v Oblíbených; ve své složce je navíc.
    case favorite(UUID)
    case folder(UUID)
    case profile(UUID)
    /// Řádek „Prázdná složka“.
    case empty(UUID)
    case looseHeader

    /// Připojení, které řádek ukazuje.
    var profile: UUID? {
        switch self {
        case .profile(let id), .favorite(let id): id
        default: nil
        }
    }
}

/// Složka na nejvyšší úrovni se vším, co je z ní vidět.
struct ShownFolder: Identifiable {
    struct Row: Identifiable {
        let row: ListRow
        /// 1 až `ConnectionTree.deepest` u složky, o jednu víc u toho, co v ní je.
        let level: Int
        /// Složka, ve které řádek je. Nil má jen složka na nejvyšší úrovni.
        let folder: UUID?
        var id: ListRow { row }
    }

    let id: UUID
    let rows: [Row]

    static func list(_ tree: ConnectionTree, collapsed: Set<UUID>) -> [ShownFolder] {
        func rows(_ folder: ConnectionFolder, _ level: Int, in parent: UUID?) -> [Row] {
            let header = Row(row: .folder(folder.id), level: level, folder: parent)
            guard !collapsed.contains(folder.id) else { return [header] }
            let content = tree.folders(in: folder.id).flatMap { rows($0, level + 1, in: folder.id) }
                + tree.profiles(in: folder.id).map { Row(row: .profile($0.id), level: level + 1, folder: folder.id) }
            return [header] + (content.isEmpty ? [Row(row: .empty(folder.id), level: level + 1, folder: folder.id)] : content)
        }
        return tree.folders(in: nil).map { ShownFolder(id: $0.id, rows: rows($0, 1, in: nil)) }
    }
}

enum DraggedItem: Hashable { case profile(ConnectionProfile), folder(UUID) }

/// Co se stane, když uživatel položku pustí, a jak mu to ukázat předem.
struct DropPlan: Equatable {
    enum Step: Equatable {
        case placeProfile(UUID, Placement)
        /// Nil je bez složky.
        case putProfile(UUID, into: UUID?)
        case placeFolder(UUID, Placement)
        /// Nil je nejvyšší úroveň.
        case putFolder(UUID, into: UUID?)
        case addFavorite(UUID)
    }

    enum Mark: Equatable {
        case above(ListRow), below(ListRow)
        case inside(ListRow)
    }

    let step: Step
    let mark: Mark
    /// Úroveň, na které položka skončí; podle ní je odsazená čára.
    var level = 1

    /// - Parameters:
    ///   - row: Řádek pod prstem nebo myší.
    ///   - height: Jak vysoko v něm: 0 je horní okraj, 1 dolní.
    ///   - shown: Složky, jak jsou zrovna rozbalené.
    /// - Returns: Nil, když sem položka patřit nemůže, nebo tu už je.
    static func make(_ item: DraggedItem, over row: ListRow, at height: Double, shown: [ShownFolder], in tree: ConnectionTree) -> DropPlan? {
        switch item {
        case .profile(let profile): make(profile, over: row, at: height, shown: shown, in: tree)
        case .folder(let id): make(folder: id, over: row, at: height, shown: shown, in: tree)
        }
    }

    private static func make(_ profile: ConnectionProfile, over row: ListRow, at height: Double, shown: [ShownFolder], in tree: ConnectionTree) -> DropPlan? {
        let current = tree.folder(of: profile)?.id
        switch row {
        case .favoritesHeader, .favorite:
            return profile.isFavorite ? nil : DropPlan(step: .addFavorite(profile.id), mark: .inside(.favoritesHeader))
        case .folder(let folder), .empty(let folder):
            if current != folder { return DropPlan(step: .putProfile(profile.id, into: folder), mark: .inside(.folder(folder))) }
            // Na záhlaví vlastní složky znamená na začátek, jinak by místo těsně nad prvním řádkem nedělalo nic.
            guard let first = tree.profiles(in: folder).first?.id, first != profile.id, shown.contains(where: { $0.rows.contains { $0.row == .profile(first) } }) else { return nil }
            return DropPlan(step: .placeProfile(profile.id, .before(first)), mark: .above(.profile(first)), level: tree.level(of: folder) + 1)
        case .looseHeader:
            return current == nil ? nil : DropPlan(step: .putProfile(profile.id, into: nil), mark: .inside(.looseHeader))
        case .profile(let target):
            guard target != profile.id else { return nil }
            let level = shown.lazy.flatMap(\.rows).first { $0.row == row }?.level ?? 1
            return height < 0.5
                ? DropPlan(step: .placeProfile(profile.id, .before(target)), mark: .above(row), level: level)
                : DropPlan(step: .placeProfile(profile.id, .after(target)), mark: .below(row), level: level)
        }
    }

    private static func make(folder id: UUID, over row: ListRow, at height: Double, shown: [ShownFolder], in tree: ConnectionTree) -> DropPlan? {
        func put(into parent: UUID?) -> DropPlan? {
            guard tree.parent(of: id) != parent, tree.canMove(folder: id, to: parent) else { return nil }
            return DropPlan(step: .putFolder(id, into: parent), mark: .inside(parent.map(ListRow.folder) ?? .looseHeader))
        }
        func place(_ placement: Placement, by target: UUID, _ mark: Mark) -> DropPlan? {
            guard target != id, tree.canMove(folder: id, to: tree.parent(of: target)) else { return nil }
            return DropPlan(step: .placeFolder(id, placement), mark: mark, level: tree.level(of: target))
        }
        /// Místo pod složkami. Složce z nejvyšší úrovně patří až za poslední z nich.
        func putBelow() -> DropPlan? {
            guard tree.parent(of: id) == nil else { return put(into: nil) }
            return shown.last.flatMap { last in last.rows.last.flatMap { place(.after(last.id), by: last.id, .below($0.row)) } }
        }
        let block = shown.first { $0.rows.contains { $0.row == row } }
        let index = block?.rows.firstIndex { $0.row == row }
        switch row {
        case .favoritesHeader, .favorite: return nil
        case .looseHeader: return putBelow()
        case .folder(let target):
            guard let block, let index else { return nil }
            let inside = put(into: target)
            // Když dovnitř nejde, patří každé půlce jedna strana. Rozbalená složka má pod sebou obsah a čára by ukazovala do něj.
            let edge = inside == nil ? 0.5 : 0.25
            let isExpanded = index + 1 < block.rows.count && block.rows[index + 1].level > block.rows[index].level
            if height < edge { return place(.before(target), by: target, .above(row)) }
            if height > 1 - edge, !isExpanded { return place(.after(target), by: target, .below(row)) }
            return inside
        case .empty, .profile:
            guard let block, let index else { return putBelow() }
            // Pod posledním řádkem rozbalené složky je místo za ní, jinak by tam nešlo nic položit.
            if height > 0.5, index == block.rows.count - 1 { return place(.after(block.id), by: block.id, .below(row)) }
            return put(into: block.rows[index].folder)
        }
    }
}
