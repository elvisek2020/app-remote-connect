import Foundation
import RemoteDesktopCore
import Security
import Testing
@testable import RemoteKit

/// Připojení, jak ho ukládala verze, která měla tunel v něm.
struct OldMac {
    let id = UUID()
    var name = "Mac"
    var host = "mac.local"
    var tunnel: (host: String, port: Int, username: String) = ("brana.example", 22, "tunel")

    private var item: [String: Any] {
        ["schema": 1, "id": id.uuidString, "kind": "macScreenSharing", "name": name, "host": host, "port": 5900, "username": "jana", "pictureMode": "standard",
         "sharesClipboard": true, "tunnel": ["host": tunnel.host, "port": tunnel.port, "username": tunnel.username]]
    }

    var file: Data { try! JSONSerialization.data(withJSONObject: item) }
    var tunnelID: UUID { OldTunnel(host: tunnel.host, port: UInt16(tunnel.port), username: tunnel.username).saved(for: host).id }

    func record(_ modified: Date) -> Data {
        try! JSONSerialization.data(withJSONObject: ["schema": 1, "modified": Int64(modified.timeIntervalSince1970 * 1000), "deleted": false, "device": "stará", "item": item])
    }
}

extension TestDevice {
    /// Soubor od starší verze, jako by ji uživatel zrovna aktualizoval. Načte se po `restart`.
    func putOld(_ mac: OldMac) throws {
        let directory = directory.appending(path: "Profiles"), file = directory.appending(path: "\(mac.id.uuidString).json")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        try mac.file.write(to: file)
        try FileManager.default.setAttributes([.modificationDate: clock.now + skew], ofItemAtPath: file.path)
    }

    /// Záznam, který poslalo zařízení se starší verzí.
    func receiveOld(_ mac: OldMac) throws { try CloudStore(keychain: keychain).set(mac.record(clock.now), for: "profile.\(mac.id.uuidString)") }

    func file(of mac: OldMac) throws -> String { try String(contentsOf: directory.appending(path: "Profiles/\(mac.id.uuidString).json"), encoding: .utf8) }
    func tunnelPassword(_ id: UUID) throws -> String? { try passwords.credentials(for: id, kind: .ssh)?.password }
}

@MainActor
struct OldTunnelTests {
    private let clock = TestClock()
    private let mac = OldMac()
    private let gate = credentials("k tunelu", server: "brana.example:22", username: "tunel")

    private func pair() -> (TestDevice, TestDevice) {
        let devices = (TestDevice(clock), TestDevice(clock))
        devices.0.sync.setEnabled(true)
        devices.1.sync.setEnabled(true)
        return devices
    }

    /// Čísla spočítaná jinde. Kdyby se změnila, udělala by každá verze aplikace ze stejného tunelu jinou položku.
    @Test func theIdentifierIsFixed() {
        let first = OldTunnel(host: "Brána.example", port: 22, username: "tunel").saved(for: "mac")
        #expect(first.id.uuidString == "F760D9DB-80EE-858B-815C-7A28D240628E" && first.name == "Brána.example" && first.host == "Brána.example")
        let id = UUID(uuidString: "BC54402A-37DA-8E6B-9797-35F4163A3476")
        #expect(OldTunnel(host: "", port: 2222, username: "jiří".decomposedStringWithCanonicalMapping).saved(for: "Brana.example").id == id)
        #expect(OldTunnel(host: " brana.example ", port: 2222, username: " jiří ").saved(for: "x").id == id)
        let long = OldTunnel(host: String(repeating: "a", count: 255), port: 22, username: "a").saved(for: "x")
        #expect(long.isWellFormed && long.name.count == 60)
    }

    @Test func aFileIsConvertedOnce() throws {
        let device = TestDevice(clock)
        try device.putOld(mac)
        let time = try #require(device.profiles.files.modified(mac.id))
        try device.passwords.save(gate, for: mac.id, kind: .ssh)
        clock.pass(100)
        device.restart()
        let tunnel = try #require(device.tunnels.tunnels.first)
        #expect(tunnel.id == mac.tunnelID && tunnel.host == "brana.example" && tunnel.username == "tunel" && device.tunnels.tunnels.count == 1)
        #expect(device.profiles[mac.id]?.sshTunnel == tunnel.id && device.profiles.files.modified(mac.id) == time)
        #expect(try device.file(of: mac).contains(#""schema" : 2"#) && !device.file(of: mac).contains(#""tunnel""#))
        #expect(try device.tunnelPassword(tunnel.id) == "k tunelu" && device.tunnelPassword(mac.id) == nil && !device.keychain.askedICloud)
        #expect(device.library.access(for: device.profiles[mac.id]!).tunnel?.server == Endpoint(host: "brana.example", port: 22))

        // Smazaný tunel se po dalším spuštění nevrátí a připojení se bez něj nepřipojí.
        try device.library.delete(tunnel: tunnel.id)
        device.restart()
        #expect(device.tunnels.tunnels.isEmpty && device.library.access(for: device.profiles[mac.id]!).route == .blocked(.missingTunnel))
    }

    @Test func theSameTunnelIsOneItem() throws {
        let device = TestDevice(clock)
        var second = OldMac(), direct = OldMac()
        second.tunnel.host = "BRANA.example"
        (direct.host, direct.tunnel.host) = ("brana.example", "")
        for item in [mac, second, direct] { try device.putOld(item) }
        // Platí heslo uložené později, k jinému účtu se nepřesouvá.
        try device.passwords.save(gate, for: mac.id, kind: .ssh)
        clock.pass(10)
        try device.passwords.save(credentials("novější", server: "brana.example:22", username: "tunel"), for: second.id, kind: .ssh)
        clock.pass(10)
        try device.passwords.save(credentials("cizí", server: "brana.example:22", username: "jiný"), for: direct.id, kind: .ssh)
        device.restart()
        #expect(device.tunnels.tunnels.count == 1 && device.profiles.profiles.allSatisfy { $0.sshTunnel == mac.tunnelID })
        #expect(try device.tunnelPassword(mac.tunnelID) == "novější" && device.tunnelPassword(mac.id) == nil && device.tunnelPassword(second.id) == nil)
        #expect(try device.tunnelPassword(direct.id) == "cizí")
        // Tunel k témuž počítači vede na něj samotný.
        #expect(device.library.access(for: device.profiles[direct.id]!).tunnel?.hostFromServer == "127.0.0.1")
        #expect(device.library.access(for: device.profiles[mac.id]!).tunnel?.hostFromServer == "mac.local")
    }

    /// Klíčenka je zamčená, nebo aplikace skončila mezi kteroukoli dvojicí kroků. Heslo se neztratí a dá se použít hned.
    @Test func thePasswordSurvivesEveryInterruption() throws {
        let device = TestDevice(clock)
        try device.putOld(mac)
        try device.passwords.save(gate, for: mac.id, kind: .ssh)
        device.fail(device: errSecInteractionNotAllowed)
        device.restart()
        #expect(device.tunnels.tunnels.count == 1)
        device.fail()
        #expect(try device.tunnelPassword(mac.id) == "k tunelu" && device.tunnelPassword(mac.tunnelID) == nil)
        let tunnel = try #require(device.tunnels.tunnels.first)
        #expect(try device.library.hasPassword(tunnel))
        // Zápis k tunelu proběhl, odebrání z připojení už ne.
        try device.passwords.save(gate, for: mac.tunnelID, kind: .ssh)
        device.restart()
        #expect(try device.tunnelPassword(mac.tunnelID) == "k tunelu" && device.tunnelPassword(mac.id) == nil)
        // Tunel vznikl, soubor s připojením se přepsat nestihl.
        try device.putOld(mac)
        try device.passwords.save(credentials("jiné", server: "brana.example:22", username: "tunel"), for: mac.id, kind: .ssh)
        device.restart()
        #expect(try device.tunnels.tunnels == [tunnel] && device.tunnelPassword(mac.tunnelID) == "k tunelu" && device.tunnelPassword(mac.id) == nil)
        #expect(try device.file(of: mac).contains(#""schema" : 2"#))
    }

    /// Tunel se nepodařilo založit, takže se připojení nepřepíše a příště se to zkusí znovu.
    @Test func aFailedConversionIsRepeated() throws {
        let device = TestDevice(clock)
        try device.putOld(mac)
        let blocker = device.directory.appending(path: "Tunnels")
        try Data().write(to: blocker)
        device.restart()
        #expect(device.tunnels.tunnels.isEmpty && device.library.access(for: device.profiles[mac.id]!).route == .blocked(.missingTunnel))
        #expect(try device.file(of: mac).contains(#""tunnel""#))
        try FileManager.default.removeItem(at: blocker)
        device.restart()
        #expect(device.tunnels.tunnels.count == 1 && device.library.access(for: device.profiles[mac.id]!).tunnel != nil)
    }

    @Test func aConversionIsNotAnEdit() throws {
        let (ipad, phone) = pair()
        // iPad už převedl a uživatel v něm tunel přejmenoval. iPhone se aktualizuje až teď.
        try ipad.putOld(mac)
        try ipad.passwords.save(gate, for: mac.id, kind: .ssh)
        ipad.restart()
        clock.pass(100)
        var tunnel = try #require(ipad.tunnels[mac.tunnelID])
        tunnel.name = "Domů"
        try ipad.save(tunnel)
        var profile = try #require(ipad.profiles[mac.id])
        profile.name = "Přejmenovaný"
        try ipad.save(profile)
        try ipad.passwords.save(credentials("nové", server: "brana.example:22", username: "tunel"), for: tunnel.id, kind: .ssh)
        ipad.sync.merge()
        clock.pass(100)
        try phone.putOld(mac)
        try FileManager.default.setAttributes([.modificationDate: clock.now - 1000], ofItemAtPath: phone.directory.appending(path: "Profiles/\(mac.id.uuidString).json").path)
        phone.restart()
        #expect(phone.tunnels[tunnel.id]?.name == "brana.example")
        exchange(ipad, phone)
        for device in [ipad, phone] {
            #expect(try device.tunnels.tunnels == [tunnel] && device.profiles.profiles == [profile] && device.tunnelPassword(tunnel.id) == "nové" && device.tunnelPassword(mac.id) == nil)
        }
    }

    /// Smazaný tunel převodem na jiném zařízení neožije.
    @Test(arguments: [true, false]) func aConversionDoesNotBringADeletedTunnelBack(seenBefore: Bool) throws {
        let (ipad, phone) = pair()
        try ipad.putOld(mac)
        ipad.restart()
        if seenBefore { exchange(ipad, phone) }
        clock.pass(100)
        try ipad.library.delete(tunnel: mac.tunnelID)
        exchange(ipad, phone)
        clock.pass(100)
        try phone.putOld(mac)
        phone.restart()
        exchange(ipad, phone)
        for device in [ipad, phone] { #expect(device.tunnels.tunnels.isEmpty && device.profiles[mac.id]?.sshTunnel == mac.tunnelID) }
    }

    // MARK: Zařízení se starší verzí

    @Test func anOldRecordBringsItsTunnel() throws {
        let (ipad, phone) = pair()
        ipad.sync.merge()
        try ipad.receiveOld(mac)
        let record = ipad.keychain.shared["profile.\(mac.id.uuidString)"]?.data
        ipad.sync.merge()
        #expect(ipad.tunnels[mac.tunnelID] != nil && ipad.profiles[mac.id]?.sshTunnel == mac.tunnelID && ipad.changes.last?.access == true)
        exchange(ipad, phone)
        #expect(phone.tunnels.tunnels == ipad.tunnels.tunnels && phone.profiles.profiles == ipad.profiles.profiles)
        // Převod záznam nepřepisuje, takže se starší zařízení připojí dál.
        #expect(ipad.keychain.shared["profile.\(mac.id.uuidString)"]?.data == record)

        // Heslo uložené starší verzí se přesune k tunelu, jakmile dorazí.
        let password = SyncRecord(modified: Int64(clock.now.timeIntervalSince1970 * 1000), device: "stará", item: SyncedPassword(id: mac.id, username: "tunel", password: "ze staré", server: "brana.example:22"))
        try CloudStore(keychain: ipad.keychain).set(JSONEncoder().encode(password), for: "secret.ssh.\(mac.id.uuidString)")
        exchange(ipad, phone)
        for device in [ipad, phone] { #expect(try device.tunnelPassword(mac.tunnelID) == "ze staré" && device.tunnelPassword(mac.id) == nil) }

        // Uživatel ve starší verzi vybral jiný tunel.
        clock.pass(100)
        var changed = mac
        changed.tunnel = ("jina.example", 2222, "eva")
        try ipad.keychain.entries.withLock {
            let key = try #require($0.keys.first { $0.account == "profile.\(mac.id.uuidString)" })
            $0[key] = .init(data: try JSONSerialization.data(withJSONObject: {
                var record = try JSONSerialization.jsonObject(with: changed.record(clock.now)) as! [String: Any]
                var item = record["item"] as! [String: Any]
                item["id"] = mac.id.uuidString
                record["item"] = item
                return record
            }()), generic: nil, label: nil, comment: nil, modified: clock.now)
        }
        exchange(ipad, phone)
        for device in [ipad, phone] { #expect(device.profiles[mac.id]?.sshTunnel == changed.tunnelID && device.tunnels.tunnels.count == 2) }
    }

    /// Zařízení se starší verzí o hesle u tunelu neví a nové heslo uloží zase k připojení. Platí to uložené později.
    @Test(arguments: [true, false]) func aLaterPasswordFromTheOldVersionWins(isLater: Bool) throws {
        let (ipad, phone) = pair()
        try ipad.receiveOld(mac)
        exchange(ipad, phone)
        try ipad.passwords.save(gate, for: mac.tunnelID, kind: .ssh)
        exchange(ipad, phone)
        clock.pass(100)
        let time = Int64(clock.now.timeIntervalSince1970 * 1000) - (isLater ? 0 : 1_000_000)
        let password = SyncRecord(modified: time, device: "stará", item: SyncedPassword(id: mac.id, username: "tunel", password: "ze staré", server: "brana.example:22"))
        // Náhrobek po přesunu prvního hesla má starší čas.
        try CloudStore(keychain: ipad.keychain).set(JSONEncoder().encode(password), for: "secret.ssh.\(mac.id.uuidString)")
        exchange(ipad, phone)
        for device in [ipad, phone] { #expect(try device.tunnelPassword(mac.tunnelID) == (isLater ? "ze staré" : "k tunelu") && device.tunnelPassword(mac.id) == nil) }
        // Uložené potom u tunelu zase přebije to dřívější.
        clock.pass(100)
        try phone.passwords.save(credentials("poslední", server: "brana.example:22", username: "tunel"), for: mac.tunnelID, kind: .ssh)
        exchange(ipad, phone)
        #expect(try ipad.tunnelPassword(mac.tunnelID) == "poslední")
    }

    /// Tunel smazaný uživatelem záznam ze starší verze nevrátí. Aplikace skončila dřív, než smazání odešlo.
    @Test func anOldRecordDoesNotReviveADeletedTunnel() throws {
        let (ipad, _) = pair()
        try ipad.receiveOld(mac)
        ipad.sync.merge()
        ipad.sync.merge()
        try ipad.library.delete(tunnel: mac.tunnelID)
        ipad.restart(flushed: false)
        clock.pass(100)
        try ipad.receiveOld(mac)
        ipad.sync.merge()
        ipad.sync.merge()
        #expect(ipad.tunnels.tunnels.isEmpty && ipad.profiles[mac.id] != nil && ipad.sync.state == .on)
    }

    /// Neúplný tunel ve starém záznamu nesmí synchronizaci zastavit ani se tvářit jako přímé připojení.
    @Test func anIncompleteOldTunnelBlocksOnlyItsConnection() throws {
        let (ipad, _) = pair()
        var broken = OldMac()
        broken.tunnel.username = ""
        ipad.sync.merge()
        try ipad.receiveOld(broken)
        ipad.sync.merge()
        #expect(ipad.sync.state == .on && ipad.tunnels.tunnels.isEmpty && ipad.library.access(for: ipad.profiles[broken.id]!).route == .blocked(.missingTunnel))
    }

    /// Paměť synchronizace ze starší verze nemá přístupové údaje ani tunely. Neodeslané smazání v ní se nesmí ztratit.
    @Test func theMemoryOfTheOldVersionIsKept() throws {
        let (ipad, phone) = pair()
        let profile = ConnectionProfile(kind: .ssh, host: "a", username: "jana")
        try ipad.save(profile)
        exchange(ipad, phone)
        try ipad.profiles.delete(profile.id)
        ipad.sync.stop()
        let file = ipad.directory.appending(path: "sync.json")
        var memory = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as! [String: Any]
        for key in ["logins", "tunnels"] { #expect(memory.removeValue(forKey: key) != nil) }
        try JSONSerialization.data(withJSONObject: memory).write(to: file)
        ipad.restart(flushed: false)
        exchange(ipad, phone)
        #expect(ipad.profiles.profiles.isEmpty && phone.profiles.profiles.isEmpty)
    }
}
