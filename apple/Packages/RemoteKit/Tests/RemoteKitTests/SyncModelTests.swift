import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Security
import Synchronization
import Testing
@testable import RemoteKit

/// Nastavení jen v paměti, aby testy nenechávaly soubory v knihovně uživatele.
private final class MemoryDefaults: UserDefaults {
    private var values: [String: Bool] = [:]
    override func bool(forKey name: String) -> Bool { values[name] ?? false }
    override func set(_ value: Bool, forKey name: String) { values[name] = value }
    override func removeObject(forKey name: String) { values[name] = nil }
}

final class TestClock: Sendable {
    private let time = Mutex(Date(timeIntervalSince1970: 1_800_000_000))
    var now: Date { time.withLock { $0 } }
    func pass(_ seconds: Double) { time.withLock { $0 += seconds } }
}

/// Zařízení s vlastními soubory, nastavením a Klíčenkou. Část na iCloudu si vyměňuje s ostatními.
@MainActor
final class TestDevice {
    let directory = temporaryDirectory()
    let keychain = InMemoryKeychain()
    let clock: TestClock
    /// O kolik jdou hodiny napřed.
    let skew: Double
    let interval: Duration
    private let defaults = MemoryDefaults()
    private(set) var profiles: ProfileStore
    private(set) var folders: FolderStore
    private(set) var passwords: KeychainSecretStore
    private(set) var keys: KeychainSSHKeyStore
    private(set) var sync: SyncModel
    var changes: [SyncModel.Changes] = []

    init(_ clock: TestClock = TestClock(), skew: Double = 0, interval: Duration = .seconds(3600)) {
        self.clock = clock
        self.skew = skew
        self.interval = interval
        keychain.clock.withLock { $0 = { clock.now + skew } }
        (profiles, folders, passwords, keys, sync) = Self.stores(directory, keychain, defaults, clock, skew, interval)
        watch()
    }

    private static func stores(
        _ directory: URL, _ keychain: InMemoryKeychain, _ defaults: UserDefaults, _ clock: TestClock, _ skew: Double, _ interval: Duration
    ) -> (ProfileStore, FolderStore, KeychainSecretStore, KeychainSSHKeyStore, SyncModel) {
        let profiles = ProfileStore(directory: directory.appending(path: "Profiles")), folders = FolderStore(directory: directory.appending(path: "Folders"))
        let passwords = KeychainSecretStore(keychain: keychain), keys = KeychainSSHKeyStore(keychain: keychain)
        let sync = SyncModel(
            profiles: profiles, folders: folders, passwords: passwords, keys: keys, cloud: CloudStore(keychain: keychain), defaults: defaults,
            file: directory.appending(path: "sync.json"), interval: interval, now: { clock.now + skew }
        )
        return (profiles, folders, passwords, keys, sync)
    }

    private func watch() { sync.onRemoteChange = { [weak self] in self?.changes.append($0) } }

    /// Aplikace skončila a spustila se znovu. - Parameter flushed: Jestli předtím stihla sloučit poslední změny.
    func restart(flushed: Bool = true) {
        if flushed { sync.merge() }
        sync.stop()
        (profiles, folders, passwords, keys, sync) = Self.stores(directory, keychain, defaults, clock, skew, interval)
        watch()
        sync.start()
    }

    func save(_ profile: ConnectionProfile) throws {
        try profiles.save(profile)
        try touch(profile.id, "Profiles")
    }

    func save(_ folder: ConnectionFolder) throws {
        try folders.save(folder)
        try touch(folder.id, "Folders")
    }

    /// Soubory mají čas podle skutečných hodin, test používá svoje.
    private func touch(_ id: UUID, _ kind: String) throws {
        try FileManager.default.setAttributes([.modificationDate: clock.now + skew], ofItemAtPath: directory.appending(path: "\(kind)/\(id.uuidString).json").path)
    }

    func save(_ password: String, for profile: ConnectionProfile, server: String? = nil) throws {
        try passwords.save(credentials(password, server: server ?? profile.server(for: .ssh)!), for: profile.id, kind: .ssh)
    }

    func password(_ profile: ConnectionProfile) throws -> String? { try passwords.credentials(for: profile.id, kind: .ssh)?.password }

    var shared: [InMemoryKeychain.Key: InMemoryKeychain.Entry] {
        get { keychain.entries.withLock { $0.filter(\.key.isShared) } }
        set { keychain.entries.withLock { $0 = $0.filter { !$0.key.isShared }.merging(newValue) { $1 } } }
    }

    func fail(device: OSStatus = errSecSuccess, shared: OSStatus = errSecSuccess) { keychain.failures.withLock { $0 = (device, shared) } }

    func cloudRecord<Item>(_ key: String, _: Item.Type) throws -> SyncRecord<Item>? {
        try keychain.shared[key].map { try JSONDecoder().decode(SyncRecord<Item>.self, from: $0.data) }
    }
}

/// Klíčenka na iCloudu si vymění položky a u každé vyhraje ta později zapsaná. Potom všechna zařízení slučují.
@MainActor
private func exchange(_ devices: TestDevice..., rounds: Int = 2) {
    for _ in 0..<rounds {
        for device in devices {
            device.clock.pass(1)
            device.sync.merge()
        }
        let all = devices.map(\.shared).reduce(into: [:]) { $0.merge($1) { $0.modified < $1.modified ? $1 : $0 } }
        for device in devices { device.shared = all }
    }
    for device in devices { device.sync.merge() }
}

/// Druhé zařízení dostane všechno, co má na iCloudu první.
@MainActor
private func hand(_ source: TestDevice, _ target: TestDevice) {
    source.sync.merge()
    target.shared = source.shared
    target.sync.merge()
}

@MainActor
struct SyncModelTests {
    private let clock = TestClock()
    private let pi = ConnectionProfile(kind: .ssh, name: "Pi", host: "a", username: "jana")

    private func pair() -> (TestDevice, TestDevice) {
        let devices = (TestDevice(clock), TestDevice(clock))
        devices.0.sync.setEnabled(true)
        devices.1.sync.setEnabled(true)
        return devices
    }

    /// Dvě zařízení, která už mají stejné připojení, heslo i klíč.
    private func pairWithSecrets() throws -> (TestDevice, TestDevice, ImportedSSHKey) {
        let (ipad, mac) = pair(), key = importedKey("Klíč", 1)
        try ipad.save(pi)
        try ipad.save("staré", for: pi)
        try ipad.keys.add(key)
        exchange(ipad, mac)
        #expect(try mac.password(pi) == "staré" && mac.keys.keys() == [key.info])
        clock.pass(100)
        return (ipad, mac, key)
    }

    // MARK: Základ

    @Test func isOffUntilTheUserTurnsItOn() throws {
        let device = TestDevice()
        device.sync.start()
        device.sync.setActive(true)
        try device.save(pi)
        try device.save("x", for: pi)
        try device.passwords.deleteAll(for: pi.id)
        #expect(!device.sync.isEnabled && device.sync.state == .off && !device.keychain.askedICloud)
        #expect(!FileManager.default.fileExists(atPath: device.directory.appending(path: "sync.json").path))
    }

    @Test func everythingTravels() throws {
        let (ipad, mac) = pair()
        let folder = ConnectionFolder(name: "Doma", icon: .home, color: .green), key = importedKey("Klíč", 1)
        var profile = pi
        profile.folder = folder.id
        profile.sshLoginMethod = .importedKey(key.info.id)
        try ipad.save(folder)
        try ipad.save(profile)
        try ipad.save("x", for: pi)
        try ipad.keys.add(key)
        exchange(ipad, mac)
        #expect(mac.profiles.profiles == [profile] && mac.folders.folders == [folder])
        #expect(try mac.password(pi) == "x" && mac.keys.keys() == [key.info])
        #expect(try mac.keys.key(key.info.id)?.file == key.file && mac.keys.key(key.info.id)?.passphrase == key.passphrase)
        #expect(mac.changes == [.init(changedProfiles: [profile.id], secrets: true)] && ipad.changes.isEmpty)
        #expect(Set(ipad.keychain.shared.keys) == [
            "profile.\(profile.id.uuidString)", "folder.\(folder.id.uuidString)", "secret.ssh.\(profile.id.uuidString)", "sshkey.\(key.info.id.uuidString)",
        ])

        clock.pass(10)
        profile.name = "Malina"
        try mac.save(profile)
        try mac.save("y", for: pi)
        exchange(ipad, mac)
        #expect(try ipad.profiles.profiles == [profile] && ipad.password(pi) == "y")

        clock.pass(10)
        try mac.passwords.deleteAll(for: pi.id)
        try mac.profiles.delete(profile.id)
        try mac.keys.delete(key.info.id)
        exchange(ipad, mac)
        #expect(try ipad.profiles.profiles.isEmpty && ipad.password(pi) == nil && ipad.keys.keys().isEmpty && ipad.folders.folders == [folder])
        #expect(ipad.changes.last?.deletedProfiles == [profile.id])
        #expect(ProfileStore(directory: ipad.directory.appending(path: "Profiles")).profiles.isEmpty)
        // Náhrobky nenesou nic tajného.
        for entry in ipad.keychain.shared.values { #expect(!String(decoding: entry.data, as: UTF8.self).contains("password")) }
    }

    @Test func localChangesAreSentOnTheirOwn() async throws {
        let device = TestDevice()
        device.sync.setEnabled(true)
        try device.save(pi)
        try device.save(ConnectionProfile(host: "b"))
        try device.save("x", for: pi)
        try device.keys.add(importedKey("Klíč", 1))
        for _ in 0..<200 where device.keychain.shared.count < 4 { try await Task.sleep(for: .milliseconds(5)) }
        #expect(device.keychain.shared.count == 4)
    }

    /// Klíčenka změny neohlašuje, takže je v popředí hledá synchronizace sama. V pozadí ne.
    @Test func changesArePolledOnlyInTheForeground() async throws {
        let ipad = TestDevice(clock), mac = TestDevice(clock, interval: .milliseconds(20))
        for device in [ipad, mac] { device.sync.setEnabled(true) }
        mac.sync.setActive(true)
        try ipad.save(pi)
        ipad.sync.merge()
        mac.shared = ipad.shared
        for _ in 0..<400 where mac.profiles.profiles.isEmpty { try await Task.sleep(for: .milliseconds(5)) }
        #expect(mac.profiles.profiles == [pi])

        mac.sync.setActive(false)
        try await Task.sleep(for: .milliseconds(60))
        mac.keychain.queries.withLock { $0 = [] }
        try await Task.sleep(for: .milliseconds(100))
        #expect(mac.keychain.queries.withLock { $0.isEmpty })
        mac.sync.setEnabled(false)
        mac.sync.setActive(true)
        try await Task.sleep(for: .milliseconds(60))
        #expect(!mac.keychain.askedICloud)
    }

    /// V klidu se nečte žádné heslo ze zařízení a nic se nezapisuje.
    @Test func anIdleMergeDoesNotTouchSecrets() throws {
        let (ipad, mac, _) = try pairWithSecrets()
        for device in [ipad, mac] {
            device.sync.merge()
            let before = device.keychain.entries.withLock { $0 }
            device.keychain.queries.withLock { $0 = [] }
            clock.pass(100)
            device.sync.merge()
            #expect(device.keychain.entries.withLock { $0 } == before && device.sync.state == .on)
            let reads = device.keychain.queries.withLock { $0.filter { $0.contains(kSecReturnData as String) } }
            #expect(reads.count == 1 && reads.allSatisfy { $0.contains(kSecAttrSynchronizable as String) })
        }
    }

    @Test func theMemoryFileHoldsNoSecrets() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        for device in [ipad, mac] {
            let text = try String(contentsOf: device.directory.appending(path: "sync.json"), encoding: .utf8)
            #expect(text.contains(pi.id.uuidString) && text.contains(key.info.id.uuidString))
            for secret in ["staré", key.passphrase!, String(decoding: key.file, as: UTF8.self), key.file.base64EncodedString(), "password", "passphrase"] {
                #expect(!text.contains(secret))
            }
        }
    }

    /// Smazání se nesmí ztratit, ani když aplikace skončí dřív, než ho stihne sloučit.
    @Test func aDeletionSurvivesARestart() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        try mac.passwords.deleteAll(for: pi.id)
        try mac.profiles.delete(pi.id)
        try mac.keys.delete(key.info.id)
        mac.restart(flushed: false)
        exchange(mac, ipad)
        #expect(try ipad.profiles.profiles.isEmpty && ipad.password(pi) == nil && ipad.keys.keys().isEmpty)
    }

    // MARK: Hesla a klíče

    /// Hesla z verze bez synchronizace. Do zapnutí se nepřepisují a platí to později uložené, ne to z později zapnutého zařízení.
    @Test(arguments: [true, false]) func thePasswordSavedLaterWinsTheFirstMerge(phoneFirst: Bool) throws {
        let phone = TestDevice(clock), pad = TestDevice(clock), key = importedKey("Klíč", 1)
        for device in [phone, pad] { try device.save(pi) }
        try phone.keychain.addOld(credentials("leden"), for: pi.id, kind: .ssh)
        try phone.keychain.addOld(key)
        clock.pass(86400 * 150)
        try pad.keychain.addOld(credentials("červen"), for: pi.id, kind: .ssh)
        let before = [phone, pad].map(\.keychain.device)
        clock.pass(86400)
        for device in [phone, pad] {
            device.sync.start()
            #expect(try device.password(pi) != nil)
        }
        #expect([phone, pad].map(\.keychain.device) == before)
        for device in phoneFirst ? [phone, pad] : [pad, phone] {
            clock.pass(60)
            device.sync.setEnabled(true)
            exchange(phone, pad)
        }
        #expect(try phone.password(pi) == "červen" && pad.password(pi) == "červen" && pad.keys.keys() == [key.info])
        pad.sync.setEnabled(false)
        #expect(try pad.password(pi) == "červen")
    }

    /// Vypnutí a zapnutí staré položky neomladí: heslo změněné a klíč smazaný jinde nepřebijí.
    @Test func turningOffAndOnDoesNotReviveOldSecrets() throws {
        let (ipad, mac, _) = try pairWithSecrets()
        let key = try #require(try mac.keys.keys().first)
        try mac.save("nové", for: pi)
        try mac.keys.delete(key.id)
        // Změna z Macu ještě nedorazila.
        clock.pass(100)
        ipad.sync.setEnabled(false)
        clock.pass(100)
        exchange(mac, ipad)
        #expect(try ipad.password(pi) == "staré" && ipad.keys.keys().count == 1)
        clock.pass(100)
        ipad.sync.setEnabled(true)
        exchange(mac, ipad)
        for device in [ipad, mac] { #expect(try device.password(pi) == "nové" && device.keys.keys().isEmpty) }
    }

    @Test func turningOnMergesAndTurningOffDeletesNothing() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        let shared = mac.shared
        mac.sync.setEnabled(false)
        #expect(try mac.sync.state == .off && mac.shared == shared && mac.profiles.profiles == [pi] && mac.password(pi) == "staré" && mac.keys.keys() == [key.info])
        #expect(mac.sync.deletionReach(profile: pi.id) == .untilTurnedOn && mac.sync.deletionReach(passwordsOf: pi.id) == .untilTurnedOn && mac.sync.deletionReach(key: key.info.id) == .untilTurnedOn)
        // Co se smaže s vypnutou synchronizací, to se po zapnutí vrátí. Co se uloží, to se nahraje.
        let alone = ConnectionProfile(name: "Sám", host: "b")
        #expect(mac.sync.deletionReach(profile: alone.id) == .thisDevice)
        try mac.passwords.deleteAll(for: pi.id)
        try mac.profiles.delete(pi.id)
        try mac.keys.delete(key.info.id)
        try mac.save(alone)
        #expect(mac.shared == shared)
        mac.sync.setEnabled(true)
        exchange(mac, ipad)
        for device in [mac, ipad] {
            #expect(try device.profiles.profiles == [pi, alone] && device.password(pi) == "staré" && device.keys.keys() == [key.info])
        }
        #expect(mac.sync.deletionReach(profile: pi.id) == .everywhere && mac.sync.deletionReach(passwordsOf: pi.id) == .everywhere)
    }

    /// Klíč smazaný s vypnutou synchronizací se po zapnutí vrátí, takže se připojení nesmí přepnout na heslo, natož všude.
    @Test func aKeyThatWillReturnStaysInItsConnections() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        var profile = pi
        profile.sshLoginMethod = .importedKey(key.info.id)
        try ipad.save(profile)
        exchange(ipad, mac)
        func delete(_ device: TestDevice) throws {
            clock.pass(10)
            let switched = device.sync.profilesLosingKey(key.info.id)
            try device.keys.delete(key.info.id)
            for profile in switched { try device.save(profile) }
        }
        ipad.sync.setEnabled(false)
        try delete(ipad)
        #expect(try ipad.keys.keys().isEmpty && ipad.profiles.profiles == [profile])
        ipad.sync.setEnabled(true)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.keys.keys() == [key.info] && device.profiles.profiles == [profile]) }
        // Se zapnutou synchronizací zmizí klíč všude a připojení přejde na heslo.
        try delete(ipad)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.keys.keys().isEmpty && device.profiles.profiles.map(\.sshLoginMethod) == [.password]) }
    }

    /// Z náhrobku na iCloudu se nic nevrátí, takže to otázka před smazáním nesmí slibovat.
    @Test func aTombstoneDoesNotPromiseAReturn() throws {
        let (ipad, _, key) = try pairWithSecrets()
        try ipad.passwords.deleteAll(for: pi.id)
        try ipad.keys.delete(key.info.id)
        ipad.sync.merge()
        ipad.sync.setEnabled(false)
        #expect(ipad.sync.deletionReach(passwordsOf: pi.id) == .thisDevice && ipad.sync.deletionReach(key: key.info.id) == .thisDevice)
        #expect(ipad.sync.deletionReach(profile: pi.id) == .untilTurnedOn)
        // Totéž platí pro heslo uložené až po vypnutí.
        try ipad.save("nové", for: pi)
        #expect(ipad.sync.deletionReach(passwordsOf: pi.id) == .thisDevice)
        try ipad.passwords.deleteAll(for: pi.id)
        ipad.sync.setEnabled(true)
        #expect(try ipad.password(pi) == nil)
    }

    /// Obě zařízení přešla na nový server a jen Mac k němu uložil heslo, které na iPad ještě nedorazilo.
    @Test func movingToANewServerKeepsAPasswordNotYetSeen() throws {
        let (ipad, mac, _) = try pairWithSecrets()
        var moved = pi
        moved.host = "nový"
        try mac.profiles.save(moved, discardingFrom: mac.passwords)
        try mac.save("k novému", for: moved)
        mac.sync.merge()
        clock.pass(60)
        try ipad.profiles.save(moved, discardingFrom: ipad.passwords)
        #expect(try ipad.password(pi) == nil)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.passwords.credentials(for: moved, kind: .ssh)?.password == "k novému") }
    }

    /// Úpravu se nepodařilo uložit, takže připojení i heslo zůstanou, tady i jinde.
    @Test func aFailedEditKeepsThePassword() throws {
        let (ipad, mac, _) = try pairWithSecrets()
        let directory = ipad.directory.appending(path: "Profiles").path
        try FileManager.default.setAttributes([.posixPermissions: 0o500], ofItemAtPath: directory)
        var moved = pi
        moved.host = "nový"
        #expect(throws: (any Error).self) { try ipad.profiles.save(moved, discardingFrom: ipad.passwords) }
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.profiles.profiles == [pi] && device.password(pi) == "staré") }
    }

    /// Totéž heslo a klíč uložené po smazání, o kterém tu ještě nevědí.
    @Test func theSameSecretSavedAfterAnUnseenDeletionStays() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        mac.sync.setEnabled(false)
        try mac.keys.delete(key.info.id)
        try ipad.passwords.deleteAll(for: pi.id)
        try ipad.keys.delete(key.info.id)
        ipad.sync.merge()
        clock.pass(60)
        try mac.save("staré", for: pi)
        try mac.keys.add(key)
        mac.sync.setEnabled(true)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == "staré" && device.keys.keys() == [key.info]) }
    }

    /// Aplikace skončila hned po smazání. Náhrobek musí být zapsaný dřív, než položka zmizí.
    @Test func aDeletionIsRecordedBeforeItHappens() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        let memory = ipad.directory.appending(path: "sync.json"), file = ipad.directory.appending(path: "Profiles/\(pi.id.uuidString).json")
        // Smazat se nepodaří, zapsané je to ale už teď.
        let before = try Data(contentsOf: memory)
        ipad.fail(device: errSecInteractionNotAllowed)
        #expect(throws: KeychainError.self) { try ipad.keys.delete(key.info.id) }
        #expect(throws: KeychainError.self) { try ipad.passwords.delete(for: pi.id, kind: .ssh) }
        let recorded = try Data(contentsOf: memory)
        #expect(recorded != before)
        ipad.fail()
        // Nepovedené smazání neplatí a nic nerozešle.
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == "staré" && device.keys.keys() == [key.info]) }
        // Pád hned po smazání: položky jsou pryč a v paměti je jen to, co se zapsalo předem.
        ipad.sync.stop()
        try recorded.write(to: memory)
        ipad.keychain.entries.withLock { $0 = $0.filter { $0.key.isShared } }
        ipad.restart(flushed: false)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == nil && device.keys.keys().isEmpty) }

        // U připojení totéž: soubor ještě existuje, když se náhrobek zapisuje.
        var wasThere = false
        ipad.profiles.onEvent = { if case .deleting = $0 { wasThere = FileManager.default.fileExists(atPath: file.path) } }
        try ipad.profiles.delete(pi.id)
        #expect(wasThere)
    }

    /// Heslo uložené až po smazání je nové, i když ho uložilo zařízení s vypnutou synchronizací a hodinami o den pozadu.
    @Test func aPasswordSavedAfterADeletionWins() throws {
        let ipad = TestDevice(clock, skew: -86400), mac = TestDevice(clock), key = importedKey("Klíč", 1)
        for device in [ipad, mac] { device.sync.setEnabled(true) }
        try mac.save(pi)
        try mac.save("staré", for: pi)
        try mac.keys.add(key)
        hand(mac, ipad)
        try mac.passwords.delete(for: pi.id, kind: .ssh)
        try mac.keys.delete(key.info.id)
        hand(mac, ipad)
        #expect(try ipad.password(pi) == nil && ipad.keys.keys().isEmpty)
        ipad.sync.setEnabled(false)
        try ipad.save("nové", for: pi)
        // Import ze souboru vrátí klíč pod stejným číslem.
        try ipad.keys.add(key)
        ipad.sync.setEnabled(true)
        hand(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == "nové" && device.keys.keys() == [key.info]) }
    }

    /// Dvě zařízení si importovala stejný klíč. Připojení odkazují na oba, takže musí jít najít oba.
    @Test func theSameKeyFromTwoDevicesWorks() throws {
        let (ipad, mac) = pair(), first = importedKey("Pi z iPadu", 1), second = importedKey("Pi z Macu", 1)
        try ipad.keys.add(first)
        try mac.keys.add(second)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.keys.keys().map(\.id) == [first.info.id, second.info.id]) }
    }

    /// Heslo ke smazanému připojení nezůstane viset v Klíčence, ani když na mazajícím zařízení nebylo.
    @Test func passwordsOfDeletedConnectionsGoToo() throws {
        let (ipad, mac) = pair()
        try ipad.save(pi)
        exchange(ipad, mac)
        mac.sync.setEnabled(false)
        try mac.save("x", for: pi)
        clock.pass(10)
        try ipad.profiles.delete(pi.id)
        clock.pass(10)
        mac.sync.setEnabled(true)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.profiles.profiles.isEmpty && device.password(pi) == nil) }
        #expect(try ipad.cloudRecord("secret.ssh.\(pi.id.uuidString)", SyncedPassword.self)?.item == nil)
    }

    /// Heslo novější než smazání svého připojení. Připojení mohl někdo další mezitím upravit, takže se na něj den čeká.
    @Test(arguments: [true, false]) func aPasswordNewerThanTheDeletionWaitsForItsConnection(returns: Bool) throws {
        let (ipad, mac, _) = try pairWithSecrets(), phone = TestDevice(clock)
        phone.sync.setEnabled(true)
        exchange(ipad, mac, phone)
        try ipad.passwords.deleteAll(for: pi.id)
        try ipad.profiles.delete(pi.id)
        ipad.sync.merge()
        clock.pass(60)
        try mac.save("novější", for: pi)
        clock.pass(60)
        var renamed = pi
        renamed.name = "Pi v kuchyni"
        if returns { try phone.save(renamed) }
        // Na Mac dorazí nejdřív smazání, a to se zamčenou Klíčenkou zařízení. Pak se aplikace ukončí.
        mac.shared = ipad.shared
        mac.fail(device: errSecInteractionNotAllowed)
        mac.sync.merge()
        #expect(mac.profiles.profiles.isEmpty)
        mac.fail()
        mac.restart()
        #expect(try mac.password(pi) == "novější")
        if returns {
            exchange(phone, mac, ipad)
            clock.pass(2 * 86400)
            exchange(phone, mac, ipad)
            for device in [ipad, mac, phone] { #expect(try device.profiles.profiles == [renamed] && device.password(pi) == "novější") }
        } else {
            exchange(mac, ipad)
            clock.pass(86400)
            exchange(mac, ipad)
            for device in [ipad, mac] { #expect(try device.profiles.profiles.isEmpty && device.password(pi) == nil) }
            #expect(try ipad.cloudRecord("secret.ssh.\(pi.id.uuidString)", SyncedPassword.self)?.item == nil)
        }
    }

    // MARK: Import ze souboru

    private func file(_ profile: ConnectionProfile, _ passwords: [Credentials] = [], folder: ConnectionFolder? = nil) async throws -> ConnectionImport {
        func json(_ value: some Encodable) throws -> Any { try JSONSerialization.jsonObject(with: JSONEncoder().encode(value)) }
        return try await ConnectionImport(content: JSONSerialization.data(withJSONObject: [
            "schema": 1, "folders": try folder.map { [try json($0)] } ?? [], "profiles": [try json(profile)], "keys": [],
            "credentials": passwords.map { ["profile": profile.id.uuidString, "kind": "ssh", "username": $0.username, "password": $0.password, "server": $0.server!] },
        ] as [String: Any]))
    }

    private func apply(_ file: ConnectionImport, overwriting: Bool = false, to device: TestDevice) {
        let target = ImportTarget(profiles: device.profiles, folders: device.folders, secrets: device.passwords, keys: device.keys)
        #expect(file.apply(overwriting: overwriting, into: target).failures.isEmpty)
    }

    /// Na iPad už dorazilo heslo k nové adrese, připojení s ní ještě ne. Import ho nesmí smazat.
    @Test func overwritingByAFileKeepsThePasswordForTheNewServer() async throws {
        let (ipad, mac, _) = try pairWithSecrets()
        var moved = pi
        moved.host = "nový"
        try mac.save(moved)
        try mac.save("k novému", for: moved, server: "nový:22")
        mac.sync.merge()
        ipad.shared = mac.shared.filter { !$0.key.account.hasPrefix("profile.") }.merging(ipad.shared.filter { $0.key.account.hasPrefix("profile.") }) { $1 }
        ipad.sync.merge()
        #expect(try ipad.profiles.profiles == [pi] && ipad.password(pi) == "k novému")
        apply(try await file(moved), overwriting: true, to: ipad)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == "k novému") }
        // Heslo k adrese, kterou soubor nahradil, naopak zmizí.
        clock.pass(10)
        moved.host = "další"
        apply(try await file(moved), overwriting: true, to: ipad)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.profiles.profiles == [moved] && device.password(pi) == nil) }
    }

    /// Starší export na novém zařízení. Připojení, složka ani heslo ze souboru nepřebijí to, co na iCloudu už je.
    @Test(arguments: [true, false]) func anOldExportDoesNotReplaceNewerData(syncsFirst: Bool) async throws {
        let (ipad, mac, _) = try pairWithSecrets(), phone = TestDevice(clock)
        var folder = ConnectionFolder(name: "Doma"), moved = pi
        moved.folder = folder.id
        try ipad.save(folder)
        let old = try await file(moved, [credentials("ze souboru")], folder: folder)
        moved.host = "nový"
        folder.name = "Byt"
        try ipad.save(folder)
        try ipad.save(moved)
        try ipad.save("k novému", for: moved)
        exchange(ipad, mac)
        clock.pass(30 * 86400)
        if syncsFirst { phone.sync.setEnabled(true) }
        apply(old, to: phone)
        #expect(try phone.profiles.profiles.first?.host == "a" && phone.password(pi) == "ze souboru")
        #expect(phone.profiles.files.modified(pi.id) == .imported && phone.folders.files.modified(folder.id) == .imported)
        // První přenos ještě nedorazil.
        phone.sync.merge()
        phone.sync.setEnabled(true)
        exchange(phone, ipad, mac, rounds: 4)
        for device in [ipad, mac, phone] {
            #expect(try device.profiles.profiles == [moved] && device.folders.folders == [folder] && device.password(pi) == "k novému")
        }
    }

    /// Smazané připojení import vrátí, i s heslem, a na všechna zařízení.
    @Test(arguments: [true, false]) func anImportBringsADeletedConnectionBack(onTheSameDevice: Bool) async throws {
        let (ipad, mac, _) = try pairWithSecrets(), phone = TestDevice(clock)
        let old = try await file(pi, [credentials("staré")])
        try ipad.passwords.deleteAll(for: pi.id)
        try ipad.profiles.delete(pi.id)
        exchange(ipad, mac)
        clock.pass(60)
        let target = onTheSameDevice ? ipad : phone
        apply(old, to: target)
        // Nové zařízení už obsah iCloudu má.
        phone.shared = ipad.shared
        phone.sync.setEnabled(true)
        exchange(ipad, mac, phone)
        for device in [ipad, mac, phone] { #expect(try device.profiles.profiles == [pi] && device.password(pi) == "staré") }
    }

    @Test func aChangedAccountPausesUntilConfirmed() throws {
        let (ipad, _, key) = try pairWithSecrets()
        ipad.shared = [:]
        let other = ConnectionProfile(name: "Další", host: "b")
        try ipad.save(other)
        try ipad.save("změněné", for: pi)
        ipad.sync.merge()
        ipad.restart()
        ipad.sync.setActive(true)
        #expect(ipad.sync.state == .accountChanged && ipad.shared.isEmpty && ipad.sync.deletionReach(profile: pi.id) == .afterConfirmation)
        #expect(try ipad.profiles.profiles.count == 2 && ipad.password(pi) == "změněné" && ipad.keys.keys() == [key.info])
        ipad.sync.confirmAccount()
        #expect(ipad.sync.state == .on && ipad.shared.count == 4)
        ipad.restart()
        #expect(ipad.sync.state == .on)
    }

    /// Odhlášení a návrat ke stejnému účtu: synchronizace se obnoví sama a starý obsah odtud nepřebije, co se mezitím změnilo.
    @Test func theReturningAccountResumesOnItsOwn() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        ipad.shared = [:]
        ipad.restart()
        #expect(ipad.sync.state == .accountChanged)
        clock.pass(1000)
        try mac.save("nové", for: pi)
        try mac.keys.delete(key.info.id)
        mac.sync.merge()
        // Položky se vracejí postupně.
        ipad.shared = mac.shared.filter { $0.key.account.hasPrefix("profile.") }
        ipad.sync.merge()
        #expect(ipad.sync.state == .on)
        exchange(mac, ipad)
        for device in [ipad, mac] { #expect(try device.password(pi) == "nové" && device.keys.keys().isEmpty) }
    }

    @Test func turningOffInsteadOfConfirmingKeepsEverything() throws {
        let (ipad, _, key) = try pairWithSecrets()
        let shared = ipad.shared
        ipad.shared = [:]
        ipad.restart()
        #expect(ipad.sync.state == .accountChanged)
        ipad.shared = shared
        ipad.sync.setEnabled(false)
        #expect(try !ipad.sync.isEnabled && ipad.profiles.profiles == [pi] && ipad.password(pi) == "staré" && ipad.keys.keys() == [key.info] && ipad.shared == shared)
    }

    /// Obsah cizího účtu se do zařízení nedostane, dokud uživatel nesouhlasí, takže ho pak ani neodnese do svého.
    @Test func aForeignAccountStaysOut() throws {
        let (ipad, _, key) = try pairWithSecrets(), stranger = TestDevice(clock)
        let foreign = ConnectionProfile(kind: .ssh, name: "Cizí", host: "x", username: "cizi")
        try stranger.save(foreign)
        try stranger.save("cizí", for: foreign)
        try stranger.keys.add(importedKey("Cizí klíč", 7))
        stranger.sync.setEnabled(true)
        let own = ipad.shared
        ipad.shared = stranger.shared
        ipad.restart()
        #expect(ipad.sync.state == .accountChanged && ipad.shared == stranger.shared)
        #expect(try ipad.keys.keys() == [key.info] && ipad.profiles.profiles == [pi] && ipad.password(foreign) == nil)
        ipad.sync.setEnabled(false)
        ipad.shared = own
        ipad.sync.setEnabled(true)
        #expect(Set(ipad.shared.keys) == Set(own.keys))
        #expect(try ipad.keys.keys() == [key.info])
    }

    /// Co uživatel smaže, než odpoví na změnu účtu, to po potvrzení i po samovolném návratu zmizí všude.
    @Test(arguments: [true, false]) func deletionsDuringThePauseAreSent(confirms: Bool) throws {
        let (ipad, mac, key) = try pairWithSecrets()
        let shared = ipad.shared
        ipad.shared = [:]
        ipad.sync.merge()
        #expect(ipad.sync.state == .accountChanged)
        try ipad.passwords.deleteAll(for: pi.id)
        try ipad.profiles.delete(pi.id)
        try ipad.keys.delete(key.info.id)
        ipad.restart()
        #expect(ipad.sync.state == .accountChanged)
        if confirms { ipad.sync.confirmAccount() }
        ipad.shared = shared
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.profiles.profiles.isEmpty && device.password(pi) == nil && device.keys.keys().isEmpty) }
        #expect(try ipad.cloudRecord("secret.ssh.\(pi.id.uuidString)", SyncedPassword.self)?.item == nil)
    }

    /// Aplikace skončila dřív, než stihla nahrát, že uživatel jediné připojení vyměnil za jiné. Účet se tím nezměnil.
    @Test func replacingTheOnlyConnectionIsNotAnAccountChange() throws {
        let device = TestDevice(clock)
        try device.save(pi)
        device.sync.setEnabled(true)
        clock.pass(100)
        try device.profiles.delete(pi.id)
        try device.save(ConnectionProfile(host: "nový"))
        device.restart(flushed: false)
        #expect(device.sync.state == .on && device.profiles.profiles.map(\.host) == ["nový"])
        #expect(try device.cloudRecord("profile.\(pi.id.uuidString)", ConnectionProfile.self)?.item == nil && device.shared.count == 2)
    }

    /// Hodiny o rok napřed nesmí náhrobek odklidit dřív, než ho uvidí ostatní.
    @Test func aFarClockDoesNotUndoDeletions() throws {
        let far = TestDevice(clock, skew: 400 * 86400), ipad = TestDevice(clock), mac = TestDevice(clock)
        for device in [far, ipad, mac] { device.sync.setEnabled(true) }
        try ipad.save(pi)
        try ipad.save("x", for: pi)
        exchange(ipad, mac, far)
        clock.pass(10)
        try ipad.passwords.deleteAll(for: pi.id)
        try ipad.profiles.delete(pi.id)
        ipad.sync.merge()
        for _ in 0..<3 {
            hand(ipad, far)
            hand(far, mac)
            hand(mac, ipad)
        }
        let shared = ipad.shared
        exchange(far, mac, ipad)
        #expect(ipad.shared == shared)
        for device in [far, ipad, mac] { #expect(try device.sync.state == .on && device.profiles.profiles.isEmpty && device.password(pi) == nil) }
    }

    // MARK: Chyby

    /// Zamčená Klíčenka nevypadá jako prázdná, ani ta na iCloudu, ani ta v zařízení.
    @Test func aLockedKeychainChangesNothing() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        try mac.save("nové", for: pi)
        exchange(mac, mac)
        ipad.shared = mac.shared
        for (device, shared) in [(errSecSuccess, errSecInteractionNotAllowed), (errSecInteractionNotAllowed, errSecSuccess), (errSecInteractionNotAllowed, errSecInteractionNotAllowed)] {
            ipad.fail(device: device, shared: shared)
            let before = ipad.keychain.entries.withLock { $0 }
            ipad.restart()
            #expect(ipad.sync.state == .failed("Klíčenka je zamčená."))
            #expect(ipad.keychain.entries.withLock { $0 } == before && ipad.profiles.profiles == [pi])
        }
        ipad.fail()
        ipad.sync.merge()
        #expect(try ipad.sync.state == .on && ipad.password(pi) == "nové" && ipad.keys.keys() == [key.info])
    }

    /// Hesla v zařízení nejde přečíst, ale zapsat ano. Kdyby to vypadalo, že tam žádná nejsou, přepsalo by je to z iCloudu.
    @Test func anUnreadableDeviceKeychainIsNotEmpty() throws {
        let (ipad, mac, _) = try pairWithSecrets()
        try ipad.save("zatím jen tady", for: pi)
        ipad.keychain.readFailure.withLock { $0 = errSecInteractionNotAllowed }
        let before = ipad.keychain.entries.withLock { $0 }
        ipad.sync.merge()
        #expect(ipad.sync.state == .failed("Klíčenka je zamčená.") && ipad.keychain.entries.withLock { $0 } == before)
        ipad.keychain.readFailure.withLock { $0 = errSecSuccess }
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == "zatím jen tady") }
    }

    /// Heslo uložené po náhrobku přežije, i když se mezitím Klíčenka na iCloudu nedala přečíst.
    @Test func aPasswordSavedWhileTheCloudIsLockedSurvives() throws {
        let (ipad, mac, _) = try pairWithSecrets()
        try ipad.passwords.delete(for: pi.id, kind: .ssh)
        exchange(ipad, mac)
        ipad.fail(shared: errSecInteractionNotAllowed)
        clock.pass(5)
        try ipad.save("nové", for: pi)
        ipad.sync.merge()
        ipad.restart()
        ipad.fail()
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == "nové") }
    }

    /// Smazání se odešle, i když se Klíčenka na iCloudu zrovna nedala zapsat.
    @Test func aDeletionWaitsForTheCloud() throws {
        let (ipad, mac, key) = try pairWithSecrets()
        ipad.fail(shared: errSecInteractionNotAllowed)
        try ipad.keys.delete(key.info.id)
        ipad.restart()
        ipad.fail()
        exchange(ipad, mac)
        #expect(try mac.keys.keys().isEmpty)
    }

    @Test func withoutTheEntitlementItDoesNotTurnOn() throws {
        let device = TestDevice(clock)
        try device.save(pi)
        try device.save("x", for: pi)
        device.fail(shared: errSecMissingEntitlement)
        device.sync.setEnabled(true)
        #expect(try device.sync.state == .unavailable && !device.sync.isEnabled && device.password(pi) == "x")
        device.fail()
        device.sync.setEnabled(true)
        #expect(device.sync.state == .on && device.sync.isEnabled && device.shared.count == 2)
        // Sestavení bez oprávnění nesmí zapnutou synchronizaci zahodit.
        device.fail(shared: errSecMissingEntitlement)
        device.sync.merge()
        #expect(device.sync.state == .unavailable && device.sync.isEnabled && device.profiles.profiles == [pi])
        device.fail()
        device.sync.merge()
        #expect(device.sync.state == .on)
    }

    @Test func newerAndDamagedDataStayUntouched() throws {
        let device = TestDevice(clock)
        let id = UUID(), locked = UUID(), damaged = UUID()
        let directory = device.directory.appending(path: "Profiles")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let newer = Data(#"{"schema": 99}"#.utf8)
        try newer.write(to: directory.appending(path: "\(locked.uuidString).json"))
        device.profiles.reload()
        // Poškozené heslo v zařízení a novější záznam k němu.
        try KeychainItems(service: "cz.elvisek.remoteapps.ssh", backend: device.keychain).add(.init(account: damaged.uuidString, data: newer))
        try device.save("x", for: pi)
        device.sync.setEnabled(true)
        let other = SyncRecord(modified: 5, device: "B", item: ConnectionProfile(id: id, host: "x"))
        let password = SyncRecord(modified: 9, device: "B", item: SyncedPassword(id: damaged, username: "u", password: "p", server: "s"))
        let entries = [
            "profile.\(UUID().uuidString)": newer, "profile.\(UUID().uuidString)": Data(), "neznámé": Data([1]), "budoucí.\(id.uuidString)": Data([1]),
            // Obsah patří jinému připojení, než říká klíč.
            "profile.\(UUID().uuidString)": try JSONEncoder().encode(other),
            "profile.\(locked.uuidString)": try JSONEncoder().encode(SyncRecord(modified: 5, device: "B", item: ConnectionProfile(id: locked, host: "x"))),
            "profile.\(id.uuidString.lowercased())": try JSONEncoder().encode(other),
            "secret.ssh.\(damaged.uuidString)": try JSONEncoder().encode(password), "secret.ssh.\(UUID().uuidString)": try JSONEncoder().encode(password),
            "secret.budoucí.\(damaged.uuidString)": try JSONEncoder().encode(password), "secret.ssh.\(pi.id.uuidString)": newer, "sshkey.\(id.uuidString)": newer,
        ]
        for (key, data) in entries { try CloudStore(keychain: device.keychain).set(data, for: key) }
        let before = device.keychain.device
        clock.pass(5)
        device.sync.merge()
        #expect(try CloudStore(keychain: device.keychain).entries() == entries)
        #expect(device.keychain.device == before && device.profiles.profiles.isEmpty)
        #expect(device.sync.state == .on)
        #expect(try Data(contentsOf: directory.appending(path: "\(locked.uuidString).json")) == newer)
        #expect(throws: ProfileStoreError.newerSchema(99)) { try device.save(ConnectionProfile(id: locked, host: "x")) }
        // Ani smazání nečitelný záznam nepřepíše.
        try device.passwords.deleteAll(for: pi.id)
        device.sync.merge()
        #expect(try CloudStore(keychain: device.keychain).entries() == entries)
    }

    /// Co se nepodařilo uložit, nesmí příště vypadat jako nová místní úprava a přepsat iCloud.
    @Test func aFailedWriteIsRetried() throws {
        let (ipad, mac) = pair()
        var profile = ConnectionProfile(name: "A", host: "a")
        try ipad.save(profile)
        exchange(ipad, mac)
        let directory = mac.directory.appending(path: "Profiles").path
        try FileManager.default.setAttributes([.posixPermissions: 0o500], ofItemAtPath: directory)
        defer { try? FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory) }
        clock.pass(5)
        profile.name = "B"
        try ipad.save(profile)
        exchange(ipad, mac)
        guard case .failed = mac.sync.state else { Issue.record("\(mac.sync.state)"); return }
        #expect(mac.profiles.profiles.first?.name == "A" && mac.shared == ipad.shared)
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory)
        mac.sync.merge()
        #expect(mac.sync.state == .on && mac.profiles.profiles == [profile] && mac.shared == ipad.shared)
    }

    // MARK: Přihlášení

    /// Jiné zařízení změnilo server. Heslo k tomu původnímu zůstane uložené, ale nikam se nepošle.
    @Test func aServerChangedByAnotherDeviceDoesNotGetTheOldPassword() async throws {
        let (ipad, mac) = pair()
        var profile = ConnectionProfile(host: "mac.local", username: "demo", tunnel: .init(host: "brana", username: "tunel"))
        try mac.save(profile)
        exchange(ipad, mac)
        let desktop = Credentials(username: "demo", password: "demo", server: "mac.local:5900")
        let tunnel = Credentials(username: "tunel", password: "t", server: "brana:22")
        try ipad.passwords.save(desktop, for: profile.id, kind: .screenSharing)
        try ipad.passwords.save(tunnel, for: profile.id, kind: .ssh)
        #expect(ipad.profiles.profiles[0].accepts(desktop, kind: .screenSharing) && ipad.profiles.profiles[0].accepts(tunnel, kind: .ssh))

        clock.pass(5)
        profile.tunnel?.host = "cizi"
        try mac.save(profile)
        exchange(ipad, mac)
        #expect(!ipad.profiles.profiles[0].accepts(tunnel, kind: .ssh) && ipad.profiles.profiles[0].accepts(desktop, kind: .screenSharing))

        clock.pass(5)
        profile.host = "cizi.example"
        profile.tunnel = nil
        try mac.save(profile)
        exchange(ipad, mac)
        #expect(try ipad.passwords.credentials(for: profile.id, kind: .screenSharing) == desktop)
        let session = SessionModel(profile: ipad.profiles.profiles[0], services: SessionServices(secrets: ipad.passwords, hostKeys: InMemoryHostKeyStore(), makeBackend: { _ in TestBackend() }))
        session.connect()
        for _ in 0..<1000 where session.pendingPrompt == nil && session.phase != .connected { try await Task.sleep(for: .milliseconds(5)) }
        #expect(session.pendingPrompt != nil && session.phase != .connected)
        await session.close()
    }

    /// Uživatel na dotaz zadá heslo a server ho přijme.
    private func logIn(_ device: TestDevice, _ profile: ConnectionProfile, remember: Bool, meanwhile: () throws -> Void = {}) async throws {
        let broker = LoginBroker(profile: profile, secrets: device.passwords), handler = broker.handler(automatic: false) { true }
        var request = CredentialRequest(context: .sshTunnel(host: profile.host), kind: .usernameAndPassword)
        if case .credentials = try await firstAnswer(handler, request, broker) { request.attempt = 2 }
        let asking = request
        let task = Task { await handler.resolve(.credentials(asking)) }
        while broker.pending == nil { try await Task.sleep(for: .milliseconds(1)) }
        try meanwhile()
        clock.pass(5)
        broker.answer(.credentials(username: "jana", password: "zadané"), remember: remember)
        _ = await task.value
        #expect(broker.commit() == nil)
    }

    /// Uložené heslo se pošle bez ptaní. Nil znamená, že žádné vhodné není.
    private func firstAnswer(_ handler: any PromptHandler, _ request: CredentialRequest, _ broker: LoginBroker) async throws -> PromptResponse? {
        let task = Task { await handler.resolve(.credentials(request)) }
        for _ in 0..<50 where broker.pending == nil { try await Task.sleep(for: .milliseconds(1)) }
        if broker.pending != nil { broker.answer(.cancel) }
        let answer = await task.value
        return answer == .cancel ? nil : answer
    }

    /// Mac změnil adresu a uložil k ní heslo, na iPad zatím dorazilo jen heslo. Přihlášení na původní server ho nesmí smazat.
    @Test func aLoginToTheOldServerKeepsThePasswordForTheNewOne() async throws {
        let (ipad, mac, _) = try pairWithSecrets()
        var moved = pi
        moved.host = "nový"
        try mac.save(moved)
        try mac.save("k novému", for: moved)
        mac.sync.merge()
        ipad.shared = mac.shared.filter { !$0.key.account.hasPrefix("profile.") }.merging(ipad.shared.filter { $0.key.account.hasPrefix("profile.") }) { $1 }
        ipad.sync.merge()
        #expect(try ipad.password(pi) == "k novému" && ipad.passwords.credentials(for: pi, kind: .ssh) == nil)
        try await logIn(ipad, pi, remember: false)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.passwords.credentials(for: moved, kind: .ssh)?.password == "k novému") }
    }

    /// Heslo na serveru se změnilo a Mac už uložil nové, na iPad ještě nedorazilo. Odmítnuté staré ho nesmí vzít s sebou.
    @Test func aRejectedOldPasswordDoesNotDeleteTheNewOne() async throws {
        let (ipad, mac, _) = try pairWithSecrets()
        try mac.save("nové", for: pi)
        mac.sync.merge()
        clock.pass(60)
        try await logIn(ipad, pi, remember: false)
        #expect(try ipad.password(pi) == nil)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == "nové") }
    }

    /// Bez uložení zmizí jen heslo, které se opravdu zkusilo a neprošlo.
    @Test func onlyATriedPasswordIsForgotten() async throws {
        let (ipad, mac, _) = try pairWithSecrets()
        try await logIn(ipad, pi, remember: false) { try ipad.save("právě dorazilo", for: pi) }
        #expect(try ipad.password(pi) == "právě dorazilo")
        try await logIn(ipad, pi, remember: true)
        #expect(try ipad.password(pi) == "zadané")
        try await logIn(ipad, pi, remember: false)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.password(pi) == nil) }
    }
}

// MARK: - Náhodné střídání

/// Skutečná zařízení se soubory a Klíčenkou, kterým iCloud doručuje opožděně a po částech.
@MainActor
struct SyncModelConvergenceTests {
    private typealias Key = InMemoryKeychain.Key
    private typealias Entry = InMemoryKeychain.Entry

    @Test(arguments: 0..<120) func devicesAgreeAndLoseNothing(_ seed: Int) throws {
        var random = SeededRandom(state: UInt64(seed) &* 7919)
        let clock = TestClock(), day = 86400.0
        let devices = (0..<Int.random(in: 2...4, using: &random)).map { _ in TestDevice(clock, skew: Double.random(in: -2 * day...2 * day, using: &random)) }
        defer { for device in devices { try? FileManager.default.removeItem(at: device.directory) } }
        let profiles = (0..<3).map { ConnectionProfile(kind: .ssh, name: "P\($0)", host: "a", username: "jana") }
        let keys = (0..<3).map { importedKey("K\($0)", UInt8($0 + 1)) }, folder = ConnectionFolder(name: "Složka")
        /// Co server Klíčenky naposledy přijal, a co z toho už které zařízení poslalo.
        var server: [Key: Entry] = [:]
        var sent = devices.map { _ in [Key: Entry]() }
        /// Co někdo kdy smazal, to na konci být nemusí. Všechno ostatní ano.
        var deleted: Set<UUID> = []
        var created: Set<UUID> = []

        /// Zařízení odešle, co změnilo, a stáhne část toho, co na serveru přibylo. Když stejnou položku mezitím změnil někdo
        /// jiný, server někdy vezme tuhle změnu a někdy ji zahodí. - Parameter share: Pravděpodobnost doručení.
        func deliver(_ index: Int, _ share: Double) {
            var view = devices[index].shared
            for key in Set(view.keys).union(sent[index].keys) where view[key] != sent[index][key] {
                if server[key] == sent[index][key] || Bool.random(using: &random) { server[key] = view[key] } else { view[key] = server[key] }
            }
            for key in Set(server.keys).union(view.keys) where Double.random(in: 0..<1, using: &random) < share { view[key] = server[key] }
            devices[index].shared = view
            sent[index] = view
        }

        for step in 0..<Int.random(in: 20...80, using: &random) {
            clock.pass(Double.random(in: 1...day / 2, using: &random))
            let index = Int.random(in: devices.indices, using: &random), device = devices[index]
            var profile = profiles.randomElement(using: &random)!
            let key = keys.randomElement(using: &random)!
            switch Int.random(in: 0..<18, using: &random) {
            case 0..<3:
                profile.name = "\(step)"
                try device.save(profile)
                created.insert(profile.id)
            case 3..<6:
                guard device.profiles[profile.id] != nil else { continue }
                try device.save("heslo \(step)", for: profile)
            case 6:
                try device.passwords.deleteAll(for: profile.id)
            case 7:
                guard device.profiles[profile.id] != nil else { continue }
                try device.passwords.deleteAll(for: profile.id)
                try device.profiles.delete(profile.id)
                deleted.insert(profile.id)
            case 8:
                guard try device.keys.key(key.info.id) == nil else { continue }
                try device.keys.add(key)
                created.insert(key.info.id)
            case 9:
                try device.keys.delete(key.info.id)
                deleted.insert(key.info.id)
            case 10: try device.save(folder)
            case 11, 12: device.sync.setEnabled(!device.sync.isEnabled)
            case 13:
                // Odhlášení nebo jiný účet. V zařízení nesmí nic zmizet a na iCloud se nesmí nic zapsat.
                device.sync.merge()
                let hadAny = device.sync.isEnabled && device.sync.state == .on && !device.shared.isEmpty
                let before = device.keychain.device
                device.shared = [:]
                sent[index] = [:]
                device.sync.merge()
                if hadAny, !device.shared.isEmpty { Issue.record("nahrálo se do prázdného účtu, \(device.sync.state)") }
                #expect(device.keychain.device == before)
                if Bool.random(using: &random) { device.sync.confirmAccount() }
            case 14: device.restart(flushed: Bool.random(using: &random))
            default:
                deliver(index, Double.random(in: 0...1, using: &random))
                device.sync.merge()
            }
        }

        // Uživatel přestal upravovat a všude synchronizaci zapnul. Zařízení se musí shodnout a přestat zapisovat.
        for device in devices { device.sync.setEnabled(true) }
        for round in 0..<14 {
            // Hesla novější než smazání svého připojení na něj den čekají.
            if round == 7 { clock.pass(day) }
            for index in devices.indices {
                clock.pass(1)
                deliver(index, 1)
                devices[index].sync.merge()
                // Co zařízení zapsalo těsně před odhlášením, na serveru být nemusí, takže nemá podle čeho poznat svůj účet.
                devices[index].sync.confirmAccount()
                deliver(index, 1)
            }
        }
        func contents(_ device: TestDevice) throws -> [String: String] {
            var all = Dictionary(uniqueKeysWithValues: device.profiles.profiles.map { ("profil \($0.id)", $0.name) } + device.folders.folders.map { ("složka \($0.id)", $0.name) })
            for profile in profiles { all["heslo \(profile.id)"] = try device.password(profile) }
            for info in try device.keys.keys() { all["klíč \(info.id)"] = try device.keys.key(info.id)?.file.base64EncodedString() }
            return all
        }
        let expected = try contents(devices[0])
        for device in devices {
            let before = device.keychain.entries.withLock { $0 }
            device.sync.merge()
            #expect(device.sync.state == .on && device.keychain.entries.withLock { $0 } == before)
            #expect(try contents(device) == expected)
            for profile in profiles where device.profiles[profile.id] == nil { #expect(try device.password(profile) == nil) }
        }
        for id in created.subtracting(deleted) { #expect(expected.keys.contains { $0.hasSuffix(id.description) }) }
        // Na iCloudu je totéž co v zařízeních.
        let live = try CloudStore(keychain: devices[0].keychain).entries().values.count { !String(decoding: $0, as: UTF8.self).contains(#""deleted":true"#) }
        #expect(live == expected.count)
    }

    /// Hodiny jdou všude stejně, takže se dá předem říct, které heslo má na konci platit.
    @Test(arguments: 0..<150) func theLastSavedPasswordWins(_ seed: Int) throws {
        var random = SeededRandom(state: UInt64(seed) &* 104_729)
        let clock = TestClock(), devices = (0..<3).map { _ in TestDevice(clock) }
        defer { for device in devices { try? FileManager.default.removeItem(at: device.directory) } }
        let profile = ConnectionProfile(kind: .ssh, host: "a", username: "jana")
        for device in devices { try device.save(profile) }
        /// Poslední slovo zapnutých zařízení a co má každé vypnuté uloženo samo.
        var truth: (password: String?, time: Int) = (nil, 0)
        var alone: [(password: String?, time: Int)] = devices.map { _ in (nil, 0) }
        func turnOn(_ index: Int) {
            devices[index].sync.setEnabled(true)
            if alone[index].password != nil, alone[index].time > truth.time { truth = alone[index] }
        }
        func settle() { exchange(devices[0], devices[1], devices[2]) }
        for step in 1...20 {
            clock.pass(10)
            let index = Int.random(in: 0..<3, using: &random), device = devices[index]
            switch Int.random(in: 0..<5, using: &random) {
            case 0, 1:
                try device.save("\(step)", for: profile)
                if device.sync.isEnabled { truth = ("\(step)", step) } else { alone[index] = ("\(step)", step) }
            case 2:
                try device.passwords.delete(for: profile.id, kind: .ssh)
                if device.sync.isEnabled { truth = (nil, step) } else { alone[index] = (nil, 0) }
            case 3 where device.sync.isEnabled:
                device.sync.setEnabled(false)
                alone[index] = truth
            case 3, 4: if !device.sync.isEnabled { turnOn(index) }
            default: break
            }
            settle()
        }
        for index in 0..<3 where !devices[index].sync.isEnabled { turnOn(index) }
        settle()
        for device in devices { #expect(try device.password(profile) == truth.password) }
    }
}
