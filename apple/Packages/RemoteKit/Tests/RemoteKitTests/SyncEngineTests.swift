import Foundation
import Testing
@testable import RemoteKit

struct SyncEngineTests {
    typealias Record = SyncRecord<ConnectionFolder>
    typealias Cloud = SyncEngine.Cloud<ConnectionFolder>
    typealias Outcome = SyncEngine.Outcome<ConnectionFolder>

    static let day: Int64 = 24 * 3600 * 1000
    let now: Int64 = 1_800_000_000_000
    let id = UUID()

    private func folder(_ name: String) -> ConnectionFolder { ConnectionFolder(id: id, name: name) }
    private func record(_ name: String?, _ modified: Int64, _ device: String = "B") -> Record {
        Record(modified: modified, device: device, item: name.map(folder))
    }

    private func merge(
        local: (String, Int64)? = nil, known: Record? = nil, cloud: Cloud? = nil, locked: Bool = false, now: Int64? = nil
    ) -> Outcome {
        SyncEngine.merge(
            local: local.map { [id: SyncEngine.Local(item: folder($0.0), modified: $0.1)] } ?? [:], locked: locked ? [id] : [],
            known: known.map { [id: $0] } ?? [:], cloud: cloud.map { [id: $0] } ?? [:], now: now ?? self.now, device: "A"
        )
    }

    private func expect(
        _ outcome: Outcome, known: Record?, writes: Record? = nil, deletes: Bool = false, uploads: Record? = nil,
        _ location: SourceLocation = #_sourceLocation
    ) {
        #expect(outcome.known == (known.map { [id: $0] } ?? [:]), sourceLocation: location)
        #expect(outcome.localWrites == (writes.map { [$0] } ?? []), sourceLocation: location)
        #expect(outcome.localDeletes == (deletes ? [id] : []), sourceLocation: location)
        #expect(outcome.cloudWrites == (uploads.map { [id: $0] } ?? [:]), sourceLocation: location)
    }

    @Test func aNewItemGoesUp() {
        let mine = record("a", now - 5, "A")
        expect(merge(local: ("a", now - 5)), known: mine, uploads: mine)
        // Čas souboru z budoucnosti by přebil úpravy ostatních.
        expect(merge(local: ("a", now + 99)), known: record("a", now, "A"), uploads: record("a", now, "A"))
    }

    @Test func aNewCloudItemComesDown() {
        expect(merge(cloud: .record(record("a", 10))), known: record("a", 10), writes: record("a", 10))
    }

    @Test func nothingHappensWhenNothingChanged() {
        let same = record("a", 10)
        expect(merge(local: ("a", 500), known: same, cloud: .record(same)), known: same)
    }

    /// Odhlášení, jiný účet a prázdné první stažení vypadají stejně: v iCloudu nic není.
    @Test func aMissingCloudEntryNeverDeletes() {
        let known = record("a", 10)
        expect(merge(local: ("a", 5), known: known), known: known, uploads: known)
        expect(merge(known: record(nil, 10)), known: record(nil, 10))
    }

    @Test func aVanishedFileIsNotADeletion() {
        let known = record("a", 10)
        expect(merge(known: known, cloud: .record(known)), known: known, writes: known)
        expect(merge(known: known), known: nil)
        expect(merge(known: known, cloud: .record(record(nil, now))), known: record(nil, now))
    }

    @Test func theNewestChangeWins() {
        let known = record("a", 10), theirs = record("b", 20)
        expect(merge(local: ("a", 5), known: known, cloud: .record(theirs)), known: theirs, writes: theirs)
        expect(merge(local: ("c", 15), known: known, cloud: .record(theirs)), known: theirs, writes: theirs)
        let mine = record("c", 25, "A")
        expect(merge(local: ("c", 25), known: known, cloud: .record(theirs)), known: mine, uploads: mine)
        // První sloučení, zařízení si o položce nic nepamatuje.
        expect(merge(local: ("c", 15), cloud: .record(theirs)), known: theirs, writes: theirs)
        expect(merge(local: ("c", 25), cloud: .record(theirs)), known: mine, uploads: mine)
    }

    @Test func theSameContentIsNotRewritten() {
        let theirs = record("a", 20)
        expect(merge(local: ("a", 20), cloud: .record(theirs)), known: theirs)
        expect(merge(local: ("a", 15), known: record("old", 10), cloud: .record(theirs)), known: theirs)
        // Tahle úprava je naopak novější než všechno, co zařízení vidělo.
        let mine = record("a", 900, "A")
        expect(merge(local: ("a", 900), known: record("b", 30), cloud: .record(theirs)), known: mine, uploads: mine)
    }

    /// Totéž uložené později je nová verze: náhrobek, který je mezi nimi a ještě nedorazil, ji nesmí smazat.
    @Test func theSameContentSavedLaterSurvivesALateTombstone() {
        let mine = record("a", 900, "A"), late = record(nil, 500)
        for known in [nil, record("old", 10)] {
            expect(merge(local: ("a", 900), known: known, cloud: .record(record("a", 20))), known: mine, uploads: mine)
        }
        expect(merge(local: ("a", 900), known: mine, cloud: .record(late)), known: mine, uploads: mine)
    }

    /// Nová položka ze souboru s připojeními (čas 0) prohraje s živou na iCloudu, náhrobek ale přebije.
    @Test func anImportedItemLosesToALiveOne() {
        let theirs = record("b", 20), mine = record("a", 0, "A"), tombstone = record(nil, 30)
        expect(merge(local: ("a", 0), cloud: .record(theirs)), known: theirs, writes: theirs)
        expect(merge(local: ("a", 0), cloud: .record(record("a", 20))), known: record("a", 20))
        // Smazaná s vypnutou synchronizací a pak naimportovaná.
        expect(merge(local: ("a", 0), known: theirs, cloud: .record(theirs)), known: theirs, writes: theirs)
        // Na iCloud zatím nic nedorazilo. Živá i náhrobek, které přijdou potom, platí.
        expect(merge(local: ("a", 0)), known: mine, uploads: mine)
        expect(merge(local: ("a", 0), known: mine, cloud: .record(theirs)), known: theirs, writes: theirs)
        expect(merge(local: ("a", 0), known: mine, cloud: .record(tombstone)), known: tombstone, deletes: true)
        let again = record("a", 31, "A")
        expect(merge(local: ("a", 0), cloud: .record(tombstone)), known: again, uploads: again)
        expect(merge(local: ("a", 0), known: record(nil, 25), cloud: .record(tombstone)), known: again, uploads: again)
        expect(merge(local: ("a", 0), known: tombstone, cloud: .record(record("b", 40))), known: record("b", 40), writes: record("b", 40))
    }

    @Test func tiesAreDecidedTheSameWayEverywhere() {
        #expect(record("x", 5, "A") < record("y", 5, "B"))
        #expect(record(nil, 5, "B") < record("y", 5, "A"))
        #expect(record("x", 5, "B") < record(nil, 6, "A"))
        // Stejná verze s jiným obsahem: platí iCloud a nic se nepřepisuje.
        expect(merge(local: ("x", 5), known: record("x", 5), cloud: .record(record("y", 5))), known: record("y", 5), writes: record("y", 5))
    }

    @Test func deletionTravelsAsATombstone() {
        let tombstone: Record = SyncEngine.deletion(of: record("a", 10), now: now, device: "A")
        #expect(tombstone == record(nil, now, "A"))
        expect(merge(known: tombstone, cloud: .record(record("a", 10))), known: tombstone, uploads: tombstone)
        expect(merge(local: ("a", 5), known: record("a", 10), cloud: .record(tombstone)), known: tombstone, deletes: true)
        expect(merge(known: tombstone, cloud: .record(tombstone)), known: tombstone)
    }

    @Test func aNewerEditRevives() {
        let start = now - 1000
        let tombstone = record(nil, start + 100)
        let mine = record("b", start + 200, "A")
        expect(merge(local: ("b", start + 200), known: record("a", 10), cloud: .record(tombstone)), known: mine, uploads: mine)
        expect(merge(local: ("b", start + 50), known: record("a", 10), cloud: .record(tombstone)), known: tombstone, deletes: true)
        let theirs = record("c", start + 101)
        expect(merge(known: tombstone, cloud: .record(theirs)), known: theirs, writes: theirs)
        // Znovu importované připojení je novější než jeho náhrobek, i když soubor vypadá starší.
        let again = record("a", start + 101, "A")
        expect(merge(local: ("a", 7), known: tombstone, cloud: .record(tombstone)), known: again, uploads: again)
    }

    @Test func aSlowClockDoesNotLoseEdits() {
        let known = record("a", now + 1000 * Self.day)
        let mine = record("b", known.modified + 1, "A")
        let outcome = merge(local: ("b", now), known: known, cloud: .record(known))
        expect(outcome, known: mine, uploads: mine)
        expect(merge(local: ("b", now), known: mine, cloud: .record(mine)), known: mine)
        #expect(SyncEngine.deletion(of: known, now: now, device: "A").modified == known.modified + 1)
        // Na konci rozsahu už čas neroste, ale nic nespadne.
        #expect(SyncEngine.deletion(of: record("a", Record.latest - 1), now: now, device: "A").modified == Record.latest - 1)
    }

    @Test func unreadableEntriesStayUntouched() {
        expect(merge(cloud: .unreadable), known: nil)
        expect(merge(local: ("a", 5), known: record("a", 10), cloud: .unreadable), known: record("a", 10))
        expect(merge(local: ("b", 20), known: record("a", 10), cloud: .unreadable), known: record("b", 20, "A"))
        expect(merge(known: record(nil, 10), cloud: .unreadable), known: record(nil, 10))
    }

    @Test func anUnreadableLocalFileStaysUntouched() {
        expect(merge(known: record("a", 10), cloud: .record(record("b", 20)), locked: true), known: record("a", 10))
        expect(merge(cloud: .record(record(nil, 20)), locked: true), known: nil)
        expect(merge(known: record("a", 10), locked: true), known: record("a", 10))
    }

    /// Stáří náhrobku se podle hodin poznat nedá, můžou jít o roky napřed.
    @Test func oldTombstonesStay() {
        let tombstone = record(nil, now - 1000 * Self.day)
        expect(merge(known: tombstone, cloud: .record(tombstone)), known: tombstone)
        expect(merge(local: ("a", 1), known: record("a", 10), cloud: .record(tombstone)), known: tombstone, deletes: true)
        expect(merge(known: tombstone), known: tombstone)
        expect(merge(known: tombstone, cloud: .record(record("a", 10))), known: tombstone, uploads: tombstone)
    }

    @Test func recordsSurviveEncodingAndRefuseRubbish() throws {
        for record in [record("a", 10), record(nil, 10)] {
            #expect(try JSONDecoder().decode(Record.self, from: JSONEncoder().encode(record)) == record)
        }
        let item = String(decoding: try JSONEncoder().encode(folder("a")), as: UTF8.self)
        func isReadable(_ json: String) -> Bool { (try? JSONDecoder().decode(Record.self, from: Data(json.utf8))) != nil }
        #expect(isReadable(#"{"schema":1,"modified":5,"deleted":false,"device":"A","item":\#(item),"budoucnost":1}"#))
        for bad in [
            #"{"schema":2,"modified":5,"deleted":false,"device":"A","item":\#(item)}"#,
            #"{"schema":1,"modified":5,"deleted":false,"device":"A","item":\#(item.replacingOccurrences(of: "\"schema\":1", with: "\"schema\":2"))}"#,
            #"{"schema":1,"modified":5,"deleted":false,"device":"A"}"#, #"{"schema":1,"modified":5,"device":"A","item":\#(item)}"#,
            #"{"schema":1,"modified":-5,"deleted":true,"device":"A"}"#, #"{"schema":1,"modified":9223372036854775807,"deleted":true,"device":"A"}"#,
            #"{"schema":1,"modified":5,"deleted":false,"device":"A","item":{"schema":1}}"#, "", "[]",
        ] { #expect(!isReadable(bad), "\(bad)") }
    }
}

// MARK: - Víc zařízení

/// Opakovatelná náhoda.
struct SeededRandom: RandomNumberGenerator {
    var state: UInt64
    mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var z = state
        z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
        z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
        return z ^ (z >> 31)
    }
}

/// Zařízení s vlastními hodinami a vlastním, opožděným obrazem iCloudu.
private struct Device {
    typealias Record = SyncRecord<ConnectionFolder>
    let name: String
    /// O kolik jdou hodiny napřed.
    let skew: Int64
    var local: [UUID: SyncEngine.Local<ConnectionFolder>] = [:]
    var known: [UUID: Record] = [:]
    var view: [UUID: Record] = [:]
    /// Zápisy, které se ještě neodeslaly.
    var outbox: [UUID: Record] = [:]

    /// - Returns: Jestli se něco změnilo.
    @discardableResult
    mutating func merge(_ time: Int64) -> Bool {
        let outcome = SyncEngine.merge(local: local, locked: [], known: known, cloud: view.mapValues { .record($0) }, now: time + skew, device: name)
        known = outcome.known
        for record in outcome.localWrites { local[record.item!.id] = .init(item: record.item!, modified: record.modified) }
        for id in outcome.localDeletes { local[id] = nil }
        for (id, record) in outcome.cloudWrites { view[id] = record; outbox[id] = record }
        return !outcome.localWrites.isEmpty || !outcome.localDeletes.isEmpty || !outcome.cloudWrites.isEmpty
    }

    mutating func exchange(_ server: inout [UUID: Record]) {
        for (id, record) in outbox { server[id] = record }
        outbox = [:]
        view = server
    }
}

struct SyncConvergenceTests {
    @Test(arguments: 0..<300) func devicesAlwaysAgree(_ seed: Int) {
        var random = SeededRandom(state: UInt64(seed))
        let day = SyncEngineTests.day
        var time: Int64 = 1_800_000_000_000
        var server: [UUID: SyncRecord<ConnectionFolder>] = [:]
        var devices = (0..<Int.random(in: 2...5, using: &random)).map { Device(name: "\($0)", skew: Int64.random(in: -2 * day...2 * day, using: &random) + ($0 == 4 ? 400 * day : 0)) }
        let ids = (0..<6).map { _ in UUID() }

        for step in 0..<Int.random(in: 20...300, using: &random) {
            time += Int64.random(in: 0...day / 4, using: &random)
            let index = devices.indices.randomElement(using: &random)!
            let id = ids.randomElement(using: &random)!
            let clock = time + devices[index].skew
            switch Int.random(in: 0..<13, using: &random) {
            case 12: if devices[index].local[id] == nil { devices[index].local[id] = .init(item: ConnectionFolder(id: id, name: "import \(step)"), modified: 0) }
            case 0..<4: devices[index].local[id] = .init(item: ConnectionFolder(id: id, name: "\(step)"), modified: clock)
            case 4..<6:
                guard devices[index].local.removeValue(forKey: id) != nil else { continue }
                devices[index].known[id] = SyncEngine.deletion(of: devices[index].known[id], now: clock, device: devices[index].name)
            case 6: devices[index].local[id] = nil
            case 7:
                // Odhlášení nebo jiný účet: iCloud je najednou prázdný. Zařízení o nic nepřijde.
                let before = Set(devices[index].local.keys)
                devices[index].view = [:]
                devices[index].merge(time)
                #expect(Set(devices[index].local.keys) == before)
            case 8: devices[index].exchange(&server)
            default:
                devices[index].exchange(&server)
                devices[index].merge(time)
            }
        }

        // Uživatel přestal upravovat. Za pár kol se musí všechna zařízení shodnout a přestat zapisovat.
        for _ in 0..<4 {
            for index in devices.indices {
                devices[index].exchange(&server)
                devices[index].merge(time)
                devices[index].exchange(&server)
            }
        }
        for index in devices.indices {
            devices[index].exchange(&server)
            let isBusy = devices[index].merge(time)
            #expect(!isBusy)
            #expect(devices[index].local.mapValues(\.item) == devices[0].local.mapValues(\.item))
            #expect(devices[index].local.mapValues(\.item) == server.compactMapValues(\.item))
        }
    }

    /// Zařízení se vrátí po roce. Smazané připojení neobnoví.
    @Test func aLongAbsentDeviceDoesNotBringDeletedItemsBack() {
        let id = UUID(), year = 365 * SyncEngineTests.day
        var time: Int64 = 1_800_000_000_000
        var server: [UUID: SyncRecord<ConnectionFolder>] = [:]
        var home = Device(name: "home", skew: 0), away = Device(name: "away", skew: 0)
        func meet(_ device: inout Device) { device.exchange(&server); device.merge(time); device.exchange(&server) }

        home.local[id] = .init(item: ConnectionFolder(id: id, name: "a"), modified: time)
        meet(&home); meet(&away)
        #expect(away.local.count == 1)
        time += 1000
        home.local[id] = nil
        home.known[id] = SyncEngine.deletion(of: home.known[id], now: time, device: "home")
        meet(&home)
        time += year
        meet(&home); meet(&away); meet(&home)
        #expect(away.local.isEmpty && home.local.isEmpty && server.count == 1 && server[id]?.item == nil)

        // V prázdném účtu si nikdo nic nepamatuje, takže se položka vrátí. Neztratí se nic.
        var late = Device(name: "late", skew: 0), fresh = Device(name: "fresh", skew: 0)
        server = [:]
        late.local[id] = .init(item: ConnectionFolder(id: id, name: "a"), modified: 5)
        meet(&fresh); meet(&late); meet(&fresh)
        #expect(fresh.local.count == 1)
    }
}
