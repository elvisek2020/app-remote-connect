import Foundation
import Testing
@testable import RemoteKit

private func makeTree(_ folders: [ConnectionFolder], _ profiles: [ConnectionProfile] = []) -> ConnectionTree {
    ConnectionTree(folders: ItemFiles.sorted(folders), profiles: ItemFiles.sorted(profiles))
}

/// Složky vnořené jedna do druhé, `Fixture.id(1)` je nahoře.
private func chain(_ length: Int) -> [ConnectionFolder] {
    (1...length).map { ConnectionFolder(id: Fixture.id($0), name: "\($0)", parent: $0 > 1 ? Fixture.id($0 - 1) : nil) }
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
        #expect(cases.count > 300 && cases.flatMap(\.rows).compactMap(\.level).max() == ConnectionTree.deepest)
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
        // Do sebe a do vlastní podsložky to nejde.
        #expect(!tree.canMove(folder: home.id, to: home.id) && !tree.canMove(folder: home.id, to: rack.id))
    }

    /// Osm úrovní jde vytvořit i přesunout, devátá ne.
    @Test func foldersFitOnlyToTheDeepestLevel() {
        let last = ConnectionTree.deepest, other = ConnectionFolder(name: "Jinde"), inner = ConnectionFolder(name: "Uvnitř", parent: other.id)
        #expect(last == 8)
        let tree = makeTree(chain(last) + [other, inner])
        #expect(tree.level(of: Fixture.id(last)) == last && tree.path(to: Fixture.id(last)).count == last && tree.level(of: UUID()) == 0)
        #expect(tree.canAddFolder(to: Fixture.id(last - 1)) && !tree.canAddFolder(to: Fixture.id(last)))
        // Přesouvá se i s podsložkami.
        #expect(tree.canMove(folder: inner.id, to: Fixture.id(last - 1)) && !tree.canMove(folder: inner.id, to: Fixture.id(last)))
        #expect(tree.canMove(folder: other.id, to: Fixture.id(last - 2)) && !tree.canMove(folder: other.id, to: Fixture.id(last - 1)))
        #expect(!tree.canMove(folder: Fixture.id(1), to: other.id) && tree.moving(folder: Fixture.id(1), to: other.id) == nil && tree.moving(folder: Fixture.id(1), .after(inner.id)) == nil)
        #expect(tree.canMove(folder: Fixture.id(2), to: other.id) && !tree.canMove(folder: Fixture.id(2), to: inner.id) && tree.canMove(folder: Fixture.id(2), to: nil))
    }

    /// Složka z deváté úrovně se ukazuje vedle své nadřazené. Když ta zmizí, zůstane, kde je vidět.
    @Test func deletingKeepsAFolderFromBelowTheDeepestLevel() {
        let last = ConnectionTree.deepest, tree = makeTree(chain(last + 1))
        #expect(tree.parent(of: Fixture.id(last + 1)) == Fixture.id(last - 1) && tree.level(of: Fixture.id(last + 1)) == last)
        #expect(tree.deleting(folder: Fixture.id(last)).folders == [ConnectionFolder(id: Fixture.id(last + 1), name: "\(last + 1)", parent: Fixture.id(last - 1))])
    }

    /// Řetěz ze souborů od jinud může být libovolně dlouhý, i do kruhu.
    @Test func aVeryLongChainStaysInTheDeepestLevel() {
        var folders = chain(2000)
        let last = ConnectionTree.deepest
        for _ in 0..<2 {
            let tree = makeTree(folders)
            #expect(tree.folders(in: nil).map(\.id) == [Fixture.id(1)] && tree.folders(in: Fixture.id(last - 1)).count == 2000 - last + 1)
            #expect(tree.level(of: Fixture.id(2000)) == last && tree.parent(of: Fixture.id(2000)) == Fixture.id(last - 1) && tree.allFolders.count == 2000)
            folders[0].parent = Fixture.id(2000)
        }
    }

    /// 2000 připojení a 500 složek v osmi úrovních. Měří se proti jednomu sestavení stromu, takže na rychlosti počítače nezáleží:
    /// na co se seznam ptá u každého řádku, to musí být i pro všechny řádky dohromady zlomek. Kolikrát se strom kvůli seznamu
    /// sestaví, hlídá zkouška okna (`ScreenSelfTest`).
    @Test func aBigLibraryIsFast() {
        var random = SeededRandom(state: 7)
        let folders = (1...500).map { number in
            ConnectionFolder(id: Fixture.id(number), name: "Složka \(number)", parent: number > 20 ? Fixture.id(Int.random(in: max(1, number - 60)..<number, using: &random)) : nil)
        }
        let profiles = (1...2000).map { number in
            ConnectionProfile(id: Fixture.id(1000 + number), name: "Server \(number)", host: "s\(number).example", folder: Fixture.id(Int.random(in: 1...520, using: &random)))
        }
        let sortedFolders = ItemFiles.sorted(folders), sortedProfiles = ItemFiles.sorted(profiles), clock = ContinuousClock()
        /// Nejlepší z několika pokusů, ostatní mohl zdržet jiný program.
        func best(_ work: () -> Void) -> Duration { (0..<5).map { _ in clock.measure(work) }.min() ?? .zero }
        var tree = ConnectionTree(folders: [], profiles: [])
        let build = best { tree = ConnectionTree(folders: sortedFolders, profiles: sortedProfiles) }
        let rows = best { #expect(sortedFolders.allSatisfy { tree.folder($0.id) != nil && tree.level(of: $0.id) > 0 && tree.count(in: $0.id) >= 0 }) }
        let profileRows = best { #expect(sortedProfiles.allSatisfy { tree.profile($0.id) != nil }) }
        // Nejhorší případ: všechna připojení v jedné složce.
        let flat = ConnectionTree(folders: [], profiles: sortedProfiles)
        let moves = best { #expect(sortedProfiles.count { flat.canMove(profile: $0.id, up: true) } == 1999) }
        let list = best { #expect(tree.sections.map(\.profiles.count).reduce(0, +) == 2000 && tree.sections.map(\.level).max() == ConnectionTree.deepest) }
        let targets = best { #expect(tree.allFolders.count { tree.canMove(folder: Fixture.id(1), to: $0.id) } < 500) }
        let search = best { #expect(tree.search("server slozka").count > 1000) }
        let move = best { #expect(tree.moving(folder: Fixture.id(500), to: nil)?.count == 1) }
        print("Velký strom: sestavení \(build), složky \(rows), připojení \(profileRows), posuny \(moves), seznam \(list), kam přesunout \(targets), hledání \(search), přesun \(move)")
        #expect(rows * 8 < build && profileRows < build && moves < build)
        #expect(list < build * 3 && targets < build * 3 && move < build * 3 && search < build * 30)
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
        #expect(tree.parent(of: top) == nil && tree.parent(of: deleted) == middle && tree.parent(of: inner) == deleted)
        child.parent = middle
        child.order = nil
        #expect(tree.deleting(folder: deleted).folders == [child])
    }

    @Test(arguments: 0..<300) func movesMatchASimpleModel(_ seed: Int) {
        var random = SeededRandom(state: UInt64(seed) &* 6151)
        // V každém třetím případu jsou složky hluboko, jinak by na poslední úroveň skoro nedošlo.
        let isDeep = seed.isMultiple(of: 3), ids = (0..<(isDeep ? 14 : 9)).map { Fixture.id($0 + 1) }
        // Rozbitá data z jiných zařízení: cykly, moc úrovní, odkazy do prázdna.
        var folders = ids.prefix(Int.random(in: isDeep ? 9...14 : 1...9, using: &random)).enumerated().map { index, id in
            let parent = isDeep && index > 0 && Int.random(in: 0..<12, using: &random) > 0 ? ids[max(0, index - Int.random(in: 1...2, using: &random))]
                : Bool.random(using: &random) ? ids.randomElement(using: &random) : nil
            var folder = ConnectionFolder(id: id, name: "\(Int.random(in: 0..<20, using: &random))", parent: parent)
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
                let allowed = fits && model.depth(parent) + model.height(folder) <= ConnectionTree.deepest || parent == nil
                guard let changed = tree.moving(folder: folder, place) else {
                    #expect(!allowed)
                    continue
                }
                #expect(allowed)
                folders = applying(changed, to: folders)
                Model.move(folder, place, &model.folders)
            case 5:
                let target = Bool.random(using: &random) ? other : nil
                let allowed = target.map { !model.isInside($0, folder) && model.depth($0) + model.height(folder) <= ConnectionTree.deepest } ?? true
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
