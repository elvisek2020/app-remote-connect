import Foundation
import Testing
@testable import RemoteKit

private func makeTree(_ folders: [ConnectionFolder], _ profiles: [ConnectionProfile] = []) -> ConnectionTree {
    ConnectionTree(folders: ItemFiles.sorted(folders), profiles: ItemFiles.sorted(profiles))
}

/// Uloží změny ze stromu, jak to dělá aplikace.
private func applying<Item: StoredItem>(_ changed: [Item], to items: [Item]) -> [Item] {
    items.map { item in changed.first { $0.id == item.id } ?? item } + changed.filter { item in !items.contains { $0.id == item.id } }
}

struct ConnectionTreeTests {
    private struct Case: Decodable {
        struct Folder: Decodable { var id: UUID, name: String, parent: UUID?, order: Int? }
        struct Profile: Decodable { var id: UUID, name: String, host: String, folder: UUID?, order: Int? }
        struct Row: Decodable, Equatable {
            var folder: UUID?, level: Int?, parent: UUID?
            var profile: UUID?, inside: UUID?
            enum CodingKeys: String, CodingKey { case folder, level, parent, profile, inside = "in" }
        }
        var name: String, folders: [Folder], profiles: [Profile], rows: [Row]
    }

    private struct Cases: Decodable { var cases: [Case] }

    /// Případy z testing/export/tree-cases.mjs. Musí je projít i aplikace pro Windows, aby seznam vypadal všude stejně.
    @Test func matchesTheSharedCases() throws {
        let cases = try JSONDecoder().decode(Cases.self, from: Fixture.file("tree-cases.json")).cases
        #expect(cases.count > 200)
        for item in cases {
            let tree = makeTree(item.folders.map {
                var folder = ConnectionFolder(id: $0.id, name: $0.name, parent: $0.parent)
                folder.order = $0.order
                return folder
            }, item.profiles.map {
                var profile = ConnectionProfile(id: $0.id, name: $0.name, host: $0.host, folder: $0.folder)
                profile.order = $0.order
                return profile
            })
            func rows(_ folder: UUID?) -> [Case.Row] {
                tree.folders(in: folder).flatMap { [Case.Row(folder: $0.id, level: tree.level(of: $0.id), parent: tree.parent(of: $0.id))] + rows($0.id) }
                    + tree.profiles(in: folder).map { Case.Row(profile: $0.id, inside: folder) }
            }
            #expect(rows(nil) == item.rows, "\(item.name)")
            let sections = tree.sections
            #expect(sections.compactMap(\.id) == item.rows.compactMap(\.folder) && sections.map(\.profiles.count).reduce(0, +) == item.profiles.count, "\(item.name)")
            for section in sections { if let id = section.id { #expect(section.count == tree.count(in: id) && section.level == tree.level(of: id)) } }
        }
    }

    @Test func searchesNamesAddressesAndFolders() {
        let home = ConnectionFolder(name: "Domácí síť"), rack = ConnectionFolder(name: "Skříň", parent: home.id), lost = UUID()
        let nas = ConnectionProfile(kind: .web, name: "Úložiště", folder: rack.id, url: "https://nas.example.com:5001/web")
        let pi = ConnectionProfile(kind: .ssh, name: "Malina", host: "pi.local", username: "eva", folder: home.id)
        let pc = ConnectionProfile(kind: .windows, host: "PC.local", port: 3390, folder: lost)
        let tree = makeTree([home, rack], [nas, pi, pc])
        func found(_ text: String) -> [UUID] { tree.search(text).map(\.id) }
        // Bez ohledu na diakritiku a velikost, v názvu, adrese i nadřazených složkách. Výsledek je podle názvu.
        #expect(found("uloziste") == [nas.id] && found("ÚLOŽ") == [nas.id] && found("u\u{301}loz") == [nas.id])
        #expect(found("local") == [pi.id, pc.id] && found(":3390") == [pc.id] && found("5001/web") == [nas.id])
        #expect(found("domaci") == [pi.id, nas.id] && found("skrin") == [nas.id])
        // Všechna slova, v jakémkoli pořadí a každé klidně jinde.
        #expect(found(" sit  malina ") == [pi.id] && found("malina skrin").isEmpty && found("eva").isEmpty)
        // Slovo nesmí sednout přes hranici dvou údajů.
        #expect(found("malinapi").isEmpty && found("").isEmpty && found(" \n").isEmpty)
        // Obvyklý port v seznamu není, hledat ho ale jde.
        #expect(pi.address == "pi.local" && found("pi.local:22") == [pi.id] && pc.address == "PC.local:3390")
    }

    @Test func listsAFolderWithItsSubfolders() {
        let home = ConnectionFolder(name: "Doma"), rack = ConnectionFolder(name: "Skříň", parent: home.id), other = ConnectionFolder(name: "Jinde")
        let a = ConnectionProfile(name: "a", host: "x", folder: home.id), b = ConnectionProfile(name: "b", host: "x", folder: rack.id)
        let tree = makeTree([home, rack, other], [a, b, ConnectionProfile(name: "c", host: "x", folder: other.id), ConnectionProfile(name: "d", host: "x")])
        #expect(tree.allProfiles(in: home.id).map(\.id) == [b.id, a.id] && tree.allProfiles(in: rack.id) == [b] && tree.allProfiles(in: UUID()).isEmpty)
    }

    @Test func countsPathsAndFavorites() {
        let home = ConnectionFolder(name: "Doma"), rack = ConnectionFolder(name: "Skříň", parent: home.id), lost = ConnectionFolder(name: "Ztracená", parent: UUID())
        var star = ConnectionProfile(name: "b", host: "x", folder: rack.id)
        star.isFavorite = true
        var other = ConnectionProfile(name: "a", host: "x")
        other.isFavorite = true
        let tree = makeTree([home, rack, lost], [star, other, ConnectionProfile(name: "c", host: "x", folder: home.id)])
        #expect(tree.count(in: home.id) == 2 && tree.path(to: rack.id).map(\.name) == ["Doma", "Skříň"] && tree.level(of: lost.id) == 1)
        #expect(tree.sections.map(\.folder?.name) == ["Doma", "Skříň", "Ztracená", nil] && tree.sections.map(\.count) == [2, 1, 0, 1])
        #expect(tree.favorites == [other, star] && tree.folder(of: star) == rack && tree.folder(of: other) == nil)
        #expect(tree.canAddFolder(to: nil) && tree.canAddFolder(to: rack.id) && !tree.canAddFolder(to: UUID()))
        #expect(tree.canMove(folder: lost.id, to: rack.id) && tree.canMove(folder: home.id, to: lost.id))
        // Do sebe, do vlastní podsložky a tam, kde by podsložky vyšly moc hluboko, to nejde.
        #expect(!tree.canMove(folder: home.id, to: home.id) && !tree.canMove(folder: home.id, to: rack.id))
        let deep = makeTree([home, rack, lost, ConnectionFolder(id: Fixture.id(1), name: "Police", parent: rack.id)])
        #expect(!deep.canAddFolder(to: Fixture.id(1)) && !deep.canMove(folder: home.id, to: lost.id) && deep.moving(folder: home.id, to: lost.id) == nil)
        #expect(deep.canMove(folder: rack.id, to: lost.id) && deep.canMove(folder: rack.id, to: nil))
    }

    @Test func numbersFollowTheFormat() {
        func profile(_ name: String, _ order: Int?) -> ConnectionProfile {
            var profile = ConnectionProfile(name: name, host: "x")
            profile.order = order
            return profile
        }
        let a = profile("a", nil), b = profile("b", nil), c = profile("c", nil)
        // Bez čísel se očíslují všichni po 1024.
        let first = makeTree([], [a, b, c]).moving(profile: c.id, .before(b.id))
        #expect(first.map(\.name) == ["a", "c", "b"] && first.map(\.order) == [1024, 2048, 3072])
        // Pak už jen přesunutá položka, uprostřed mezi sousedy.
        let numbered = applying(first, to: [a, b, c])
        #expect(makeTree([], numbered).moving(profile: b.id, .after(a.id)).map(\.order) == [1536])
        #expect(makeTree([], numbered).moving(profile: b.id, .before(a.id)).map(\.order) == [512])
        #expect(makeTree([], numbered).moving(profile: a.id, .after(b.id)).map(\.order) == [4096])
        // Když mezi sousedy není místo, uloží se jen ti, kterým se číslo změnilo.
        let tight = [profile("a", 1024), profile("b", 1025), profile("c", nil)]
        let moved = makeTree([], tight).moving(profile: tight[2].id, .before(tight[1].id))
        #expect(moved.map(\.name) == ["c", "b"] && moved.map(\.order) == [2048, 3072])
        let edge = [profile("a", 0), profile("b", ConnectionProfile.largestOrder)]
        #expect(makeTree([], edge).moving(profile: edge[1].id, .before(edge[0].id)).map(\.order) == [1024, 2048])
        #expect(makeTree([], edge).moving(profile: edge[0].id, .after(edge[1].id)).map(\.order) == [1024, 2048])
        // Na místo, kde už je, se nic neukládá.
        #expect(makeTree([], numbered).moving(profile: c.id, .after(a.id)).isEmpty && makeTree([], numbered).moving(profile: c.id, .before(c.id)).isEmpty)
        #expect(makeTree([], numbered).sortingProfiles(in: nil).map(\.order) == [nil, nil, nil] && makeTree([], [a, b]).sortingProfiles(in: nil).isEmpty)
    }

    @Test func deletingAFolderMovesItsContentsUp() {
        let home = ConnectionFolder(name: "Doma"), rack = ConnectionFolder(name: "Skříň", parent: home.id)
        var shelf = ConnectionFolder(name: "Police", parent: rack.id)
        shelf.order = 5
        let inside = ConnectionProfile(name: "a", host: "x", folder: rack.id)
        let tree = makeTree([home, rack, shelf], [inside])
        let changes = tree.deleting(folder: rack.id)
        #expect(changes.folders.map(\.parent) == [home.id] && changes.folders.map(\.order) == [nil] && changes.profiles.map(\.folder) == [home.id])
        let top = tree.deleting(folder: home.id)
        #expect(top.folders.isEmpty && top.profiles.isEmpty)
        // Cyklus: ta druhá se nesmí stát sama sobě nadřazenou.
        let one = ConnectionFolder(id: Fixture.id(1), name: "1", parent: Fixture.id(2)), two = ConnectionFolder(id: Fixture.id(2), name: "2", parent: Fixture.id(1))
        #expect(makeTree([one, two]).deleting(folder: two.id).folders.isEmpty)
    }

    /// Prostý model: seznamy v seznamech. Strom musí po každém přesunu vypadat stejně.
    private struct Model: Equatable {
        var folders: [UUID?: [UUID]] = [:]
        var profiles: [UUID?: [UUID]] = [:]

        init(_ tree: ConnectionTree) {
            for folder in [nil] + tree.allFolders.map({ Optional($0.id) }) {
                folders[folder] = tree.folders(in: folder).map(\.id)
                profiles[folder] = tree.profiles(in: folder).map(\.id)
            }
        }

        static func move(_ id: UUID, _ placement: Placement, _ lists: inout [UUID?: [UUID]]) {
            guard id != placement.target else { return }
            for key in lists.keys { lists[key]?.removeAll { $0 == id } }
            for (key, list) in lists {
                guard let index = list.firstIndex(of: placement.target) else { continue }
                if case .before = placement { lists[key]?.insert(id, at: index) } else { lists[key]?.insert(id, at: index + 1) }
            }
        }

        func height(_ id: UUID) -> Int { 1 + ((folders[id] ?? []).map(height).max() ?? 0) }
        func depth(_ id: UUID?) -> Int { id.map { id in 1 + depth(folders.first { $0.value.contains(id) }?.key) } ?? 0 }
        func isInside(_ id: UUID, _ outer: UUID) -> Bool { id == outer || (folders.first { $0.value.contains(id) }?.key).map { isInside($0, outer) } ?? false }
    }

    /// Složka z cyklu, kterou zobrazení samo dalo nahoru, se mazáním jiné nemění. Jinak by ji každá aplikace uložila jinak.
    @Test func deletingLeavesTheTopOfACycleAlone() {
        let top = Fixture.id(1), middle = Fixture.id(2), deleted = Fixture.id(3), inner = Fixture.id(4)
        var first = ConnectionFolder(id: top, name: "1", parent: deleted), child = ConnectionFolder(id: inner, name: "4", parent: deleted)
        (first.order, child.order) = (5, 6)
        let tree = makeTree([first, ConnectionFolder(id: middle, name: "2", parent: top), ConnectionFolder(id: deleted, name: "3", parent: middle), child], [])
        #expect(tree.parent(of: top) == nil && tree.parent(of: deleted) == middle && tree.parent(of: inner) == middle)
        child.parent = middle
        child.order = nil
        #expect(tree.deleting(folder: deleted).folders == [child])
    }

    @Test(arguments: 0..<300) func movesMatchASimpleModel(_ seed: Int) {
        var random = SeededRandom(state: UInt64(seed) &* 6151)
        let ids = (0..<9).map { Fixture.id($0 + 1) }
        // Rozbitá data z jiných zařízení: cykly, moc úrovní, odkazy do prázdna.
        var folders = ids.prefix(Int.random(in: 1...9, using: &random)).enumerated().map { index, id in
            var folder = ConnectionFolder(id: id, name: "\(Int.random(in: 0..<20, using: &random))", parent: Bool.random(using: &random) ? ids.randomElement(using: &random) : nil)
            folder.order = Bool.random(using: &random) ? Int.random(in: 0..<6, using: &random) : nil
            return folder
        }
        var profiles = (0..<Int.random(in: 1...12, using: &random)).map { index in
            var profile = ConnectionProfile(id: Fixture.id(100 + index), name: "\(Int.random(in: 0..<20, using: &random))", host: "x", folder: Bool.random(using: &random) ? ids.randomElement(using: &random) : nil)
            profile.order = Bool.random(using: &random) ? Int.random(in: 0..<6, using: &random) : nil
            return profile
        }
        for _ in 0..<60 {
            let tree = makeTree(folders, profiles)
            var model = Model(tree)
            let folder = folders.randomElement(using: &random)!.id, other = folders.randomElement(using: &random)!.id
            let profile = profiles.randomElement(using: &random)!.id, neighbour = profiles.randomElement(using: &random)!.id
            let placement = Bool.random(using: &random) ? Placement.before(neighbour) : .after(neighbour)
            var sortedByName: UUID??
            switch Int.random(in: 0..<8, using: &random) {
            case 0, 1:
                profiles = applying(tree.moving(profile: profile, placement), to: profiles)
                Model.move(profile, placement, &model.profiles)
            case 2:
                let up = Bool.random(using: &random), changed = tree.moving(profile: profile, up: up)
                profiles = applying(changed, to: profiles)
                for (key, list) in model.profiles {
                    guard let index = list.firstIndex(of: profile), list.indices.contains(up ? index - 1 : index + 1) else { continue }
                    model.profiles[key]?.swapAt(index, up ? index - 1 : index + 1)
                }
                #expect(tree.canMove(profile: profile, up: up) == !changed.isEmpty)
            case 3:
                let target = Bool.random(using: &random) ? other : nil
                let changed = tree.moving(profile: profile, to: target)
                #expect(changed.allSatisfy { $0.order == nil })
                profiles = applying(changed, to: profiles)
                sortedByName = .some(target)
            case 4:
                let place = Bool.random(using: &random) ? Placement.before(other) : .after(other)
                let parent = model.folders.first { $0.value.contains(other) }!.key
                let fits = parent.map { !model.isInside($0, folder) } ?? true
                let allowed = fits && model.depth(parent) + model.height(folder) <= 3 || parent == nil
                guard let changed = tree.moving(folder: folder, place) else {
                    #expect(!allowed)
                    continue
                }
                #expect(allowed)
                folders = applying(changed, to: folders)
                Model.move(folder, place, &model.folders)
            case 5:
                let target = Bool.random(using: &random) ? other : nil
                let allowed = target.map { !model.isInside($0, folder) && model.depth($0) + model.height(folder) <= 3 } ?? true
                guard let changed = tree.moving(folder: folder, to: target) else {
                    #expect(!allowed)
                    continue
                }
                #expect(allowed)
                folders = applying(changed, to: folders)
                let parents = Dictionary(uniqueKeysWithValues: tree.allFolders.map { ($0.id, tree.parent(of: $0.id)) })
                let after = makeTree(folders, profiles)
                // Nikde jinde se nic nehnulo.
                for item in after.allFolders { #expect(after.parent(of: item.id) == (item.id == folder ? target : parents[item.id]!)) }
                continue
            case 6:
                let up = Bool.random(using: &random), changed = tree.moving(folder: folder, up: up)
                folders = applying(changed, to: folders)
                for (key, list) in model.folders {
                    guard let index = list.firstIndex(of: folder), list.indices.contains(up ? index - 1 : index + 1) else { continue }
                    model.folders[key]?.swapAt(index, up ? index - 1 : index + 1)
                }
                #expect(tree.canMove(folder: folder, up: up) == !changed.isEmpty)
            default:
                profiles = applying(tree.sortingProfiles(in: other), to: profiles)
                let sorted = ItemFiles.sorted(profiles).map(\.id)
                model.profiles[other]?.sort { sorted.firstIndex(of: $0)! < sorted.firstIndex(of: $1)! }
            }
            let after = Model(makeTree(folders, profiles))
            if let target = sortedByName {
                #expect(after.profiles[target]?.contains(profile) == true && after.folders == model.folders)
            } else {
                #expect(after == model)
            }
            #expect(folders.allSatisfy(\.isWellFormed) && profiles.allSatisfy(\.isWellFormed))
        }
    }
}
