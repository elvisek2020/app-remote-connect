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
    private(set) var logins: LoginStore
    private(set) var tunnels: TunnelStore
    private(set) var passwords: KeychainSecretStore
    private(set) var keys: KeychainSSHKeyStore
    private(set) var sync: SyncModel
    var changes: [SyncModel.Changes] = []

    init(_ clock: TestClock = TestClock(), skew: Double = 0, interval: Duration = .seconds(3600)) {
        self.clock = clock
        self.skew = skew
        self.interval = interval
        keychain.clock.withLock { $0 = { clock.now + skew } }
        (profiles, folders, logins, tunnels, passwords, keys, sync) = Self.stores(directory, keychain, defaults, clock, skew, interval)
        watch()
    }

    private static func stores(
        _ directory: URL, _ keychain: InMemoryKeychain, _ defaults: UserDefaults, _ clock: TestClock, _ skew: Double, _ interval: Duration
    ) -> (ProfileStore, FolderStore, LoginStore, TunnelStore, KeychainSecretStore, KeychainSSHKeyStore, SyncModel) {
        let profiles = ProfileStore(directory: directory.appending(path: "Profiles")), folders = FolderStore(directory: directory.appending(path: "Folders"))
        let logins = LoginStore(directory: directory.appending(path: "Logins")), tunnels = TunnelStore(directory: directory.appending(path: "Tunnels"))
        let passwords = KeychainSecretStore(keychain: keychain), keys = KeychainSSHKeyStore(keychain: keychain)
        let sync = SyncModel(
            profiles: profiles, folders: folders, logins: logins, tunnels: tunnels, passwords: passwords, keys: keys, cloud: CloudStore(keychain: keychain), defaults: defaults,
            file: directory.appending(path: "sync.json"), interval: interval, now: { clock.now + skew }
        )
        return (profiles, folders, logins, tunnels, passwords, keys, sync)
    }

    var library: ConnectionLibrary {
        ConnectionLibrary(profiles: profiles, folders: folders, logins: logins, tunnels: tunnels, secrets: passwords, keys: keys)
    }

    private func watch() { sync.onRemoteChange = { [weak self] in self?.changes.append($0) } }

    /// Aplikace skončila a spustila se znovu. - Parameter flushed: Jestli předtím stihla sloučit poslední změny.
    func restart(flushed: Bool = true) {
        if flushed { sync.merge() }
        sync.stop()
        (profiles, folders, logins, tunnels, passwords, keys, sync) = Self.stores(directory, keychain, defaults, clock, skew, interval)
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

    func save(_ login: AccessLogin) throws {
        try logins.save(login)
        try touch(login.id, "Logins")
    }

    func save(_ tunnel: SavedTunnel) throws {
        try tunnels.save(tunnel)
        try touch(tunnel.id, "Tunnels")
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
func exchange(_ devices: TestDevice..., rounds: Int = 2) {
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
            let switched = device.sync.losingKey(key.info.id).profiles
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

    // MARK: Přístupové údaje a tunely

    /// Obě zařízení mají údaje s heslem, tunel s vlastním heslem a připojení, které používá obojí.
    private func pairWithLogin() throws -> (TestDevice, TestDevice, AccessLogin, SavedTunnel, ConnectionProfile) {
        let (ipad, mac) = pair()
        let login = AccessLogin(name: "Eva", username: "eva"), tunnel = SavedTunnel(name: "Brána", host: "brana", username: "tunel")
        let profile = ConnectionProfile(host: "mac", username: "eva", login: login.id, sshTunnel: tunnel.id)
        try ipad.library.save(login, password: .set("společné"))
        try ipad.library.save(tunnel)
        try ipad.library.save(profile)
        try ipad.passwords.save(credentials("k tunelu", server: "brana:22", username: "tunel"), for: tunnel.id, kind: .ssh)
        exchange(ipad, mac)
        clock.pass(100)
        return (ipad, mac, login, tunnel, profile)
    }

    private func password(_ id: UUID, _ kind: SecretKind, _ device: TestDevice) throws -> String? { try device.passwords.credentials(for: id, kind: kind)?.password }

    @Test func loginsAndTunnelsTravel() throws {
        var (ipad, mac, login, tunnel, profile) = try pairWithLogin()
        #expect(mac.logins.logins == [login] && mac.tunnels.tunnels == [tunnel] && mac.profiles.profiles == [profile])
        #expect(try password(login.id, .login, mac) == "společné" && password(tunnel.id, .ssh, mac) == "k tunelu")
        #expect(mac.changes == [.init(changedProfiles: [profile.id], access: true, secrets: true)])
        #expect(Set(ipad.keychain.shared.keys) == [
            "profile.\(profile.id.uuidString)", "login.\(login.id.uuidString)", "tunnel.\(tunnel.id.uuidString)", "secret.login.\(login.id.uuidString)", "secret.ssh.\(tunnel.id.uuidString)",
        ])
        let memory = try String(contentsOf: mac.directory.appending(path: "sync.json"), encoding: .utf8)
        #expect(memory.contains(login.id.uuidString) && !memory.contains("společné") && !memory.contains("k tunelu"))

        login.name = "Eva Nová"
        try mac.save(login)
        tunnel.port = 2222
        try mac.library.save(tunnel)
        exchange(ipad, mac)
        #expect(try ipad.logins.logins == [login] && ipad.tunnels.tunnels == [tunnel] && password(tunnel.id, .ssh, ipad) == nil)
        #expect(ipad.changes.last == .init(access: true, secrets: true))

        // Smazání údajů: připojení dostane jméno a heslo zmizí všude.
        clock.pass(100)
        try ipad.library.delete(login: login.id, returns: ipad.sync.deletionReach(login: login.id) == .untilTurnedOn)
        try ipad.library.delete(tunnel: tunnel.id)
        exchange(ipad, mac)
        (profile.login, profile.username) = (nil, "eva")
        for device in [ipad, mac] {
            #expect(device.logins.logins.isEmpty && device.tunnels.tunnels.isEmpty && device.profiles.profiles == [profile])
            #expect(try password(login.id, .login, device) == nil && password(tunnel.id, .ssh, device) == nil)
            #expect(device.library.access(for: profile).route == .blocked(.missingTunnel))
        }
        for entry in ipad.keychain.shared.values { #expect(!String(decoding: entry.data, as: UTF8.self).contains("password")) }
    }

    /// Smazané s vypnutou synchronizací se vrátí, i s odkazy na ostatních zařízeních.
    @Test func aLoginThatWillReturnStaysInItsConnections() throws {
        let (ipad, mac, login, tunnel, profile) = try pairWithLogin()
        ipad.sync.setEnabled(false)
        #expect(ipad.sync.deletionReach(login: login.id) == .untilTurnedOn && ipad.sync.deletionReach(tunnel: tunnel.id) == .untilTurnedOn)
        #expect(ipad.sync.deletionReach(passwordsOf: login.id) == .untilTurnedOn && ipad.sync.deletionReach(login: UUID()) == .thisDevice)
        try ipad.library.delete(login: login.id, returns: true)
        try ipad.library.delete(tunnel: tunnel.id)
        #expect(ipad.library.access(for: ipad.profiles.profiles[0]).route == .blocked(.missingTunnel) && ipad.logins.logins.isEmpty)
        clock.pass(100)
        ipad.sync.setEnabled(true)
        #expect(ipad.sync.deletionReach(login: login.id) == .everywhere)
        exchange(ipad, mac)
        for device in [ipad, mac] {
            #expect(device.logins.logins == [login] && device.tunnels.tunnels == [tunnel] && device.profiles.profiles == [profile])
            #expect(try password(login.id, .login, device) == "společné" && password(tunnel.id, .ssh, device) == "k tunelu")
        }
    }

    /// Jméno změnilo jiné zařízení a heslo k němu ještě nedorazilo. To staré se k novému účtu nepoužije.
    @Test func aRenamedAccountDoesNotUseTheOldPassword() throws {
        var (ipad, mac, login, _, profile) = try pairWithLogin()
        login.username = "root"
        try mac.library.save(login, password: .set("root heslo"))
        mac.sync.merge()
        ipad.shared = mac.shared.filter { !$0.key.account.hasPrefix("secret.") }.merging(ipad.shared.filter { $0.key.account.hasPrefix("secret.") }) { $1 }
        ipad.sync.merge()
        #expect(ipad.library.access(for: profile).account.username == "root")
        #expect(try password(login.id, .login, ipad) == "společné" && !ipad.library.hasPassword(login))
        exchange(ipad, mac)
        #expect(try ipad.library.hasPassword(login) && password(login.id, .login, ipad) == "root heslo")
    }

    /// Heslo ke smazaným údajům a tunelu nezůstane viset, ani když ho mazající zařízení nemělo.
    @Test func passwordsOfDeletedLoginsAndTunnelsGoToo() throws {
        let (ipad, mac) = pair(), login = AccessLogin(name: "Eva", username: "eva"), tunnel = SavedTunnel(name: "Brána", host: "brana", username: "tunel")
        try ipad.save(login)
        try ipad.save(tunnel)
        exchange(ipad, mac)
        mac.sync.setEnabled(false)
        try mac.library.save(login, password: .set("x"))
        try mac.passwords.save(credentials("y", server: "brana:22", username: "tunel"), for: tunnel.id, kind: .ssh)
        clock.pass(10)
        try ipad.logins.delete(login.id)
        try ipad.tunnels.delete(tunnel.id)
        clock.pass(10)
        mac.sync.setEnabled(true)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.logins.logins.isEmpty && password(login.id, .login, device) == nil && password(tunnel.id, .ssh, device) == nil) }
    }

    /// Klíč smazaný na jednom zařízení přepne na heslo i údaje a tunely.
    @Test func aDeletedKeyLeavesLoginsAndTunnels() throws {
        let (ipad, mac) = pair(), key = importedKey("Klíč", 1)
        let login = AccessLogin(name: "Eva", username: "eva", method: .importedKey(key.info.id))
        let tunnel = SavedTunnel(name: "Brána", host: "brana", username: "tunel", method: .importedKey(key.info.id))
        try ipad.keys.add(key)
        try ipad.save(login)
        try ipad.save(tunnel)
        exchange(ipad, mac)
        #expect(mac.library.users(ofKey: key.info.id).names == ["údaje Eva", "tunel Brána"])
        clock.pass(10)
        mac.sync.setEnabled(false)
        #expect(mac.sync.losingKey(key.info.id).isEmpty)
        mac.sync.setEnabled(true)
        let switched = mac.sync.losingKey(key.info.id)
        try mac.keys.delete(key.info.id)
        try mac.library.store(switched)
        exchange(ipad, mac)
        for device in [ipad, mac] { #expect(try device.library.users(ofKey: key.info.id).isEmpty && device.keys.keys().isEmpty && device.logins.logins.count == 1) }
    }

    /// Zařízení se starší verzí nové druhy a připojení s odkazy nezná. Nechává je být a svoje posílá dál.
    @Test func newRecordsStayUnreadableForTheOldVersion() throws {
        let (ipad, _, login, tunnel, profile) = try pairWithLogin()
        for (key, entry) in ipad.keychain.shared where !key.hasPrefix("secret.") {
            let record = try JSONSerialization.jsonObject(with: entry.data) as! [String: Any], item = record["item"] as! [String: Any]
            #expect(item["schema"] as? Int == (key.hasPrefix("profile.") ? 2 : 1) && record["schema"] as? Int == 1)
        }
        #expect(!ipad.keychain.shared.keys.contains { $0.hasPrefix("folder.") || $0 == "secret.ssh.\(profile.id.uuidString)" })
        // Připojení bez odkazů zůstává ve verzi, kterou starší aplikace přečte, i s novými údaji.
        var plain = ConnectionProfile(host: "a")
        (plain.order, plain.isFavorite) = (5, true)
        try ipad.save(plain)
        ipad.sync.merge()
        let record = try JSONSerialization.jsonObject(with: ipad.keychain.shared["profile.\(plain.id.uuidString)"]!.data) as! [String: Any]
        #expect((record["item"] as! [String: Any])["schema"] as? Int == 1)
        #expect(ipad.logins[login.id] != nil && ipad.tunnels[tunnel.id] != nil)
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
        #expect(file.apply(overwriting: overwriting, into: device.library).failures.isEmpty)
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

    /// Obsah souboru s přístupovými údaji; heslo jen někdy.
    private func file(_ login: AccessLogin, password: String? = nil, _ profiles: [ConnectionProfile], _ tunnels: [SavedTunnel] = []) async throws -> ConnectionImport {
        func json(_ value: some Encodable) throws -> Any { try JSONSerialization.jsonObject(with: JSONEncoder().encode(value)) }
        return try await ConnectionImport(content: JSONSerialization.data(withJSONObject: [
            "schema": 1, "folders": [], "keys": [], "profiles": try profiles.map(json), "logins": [try json(login)], "tunnels": try tunnels.map(json),
            "credentials": password.map { [["profile": login.id.uuidString, "kind": "login", "username": login.username, "password": $0, "server": ""]] } ?? [],
        ] as [String: Any]))
    }

    /// Nové zařízení dostane cizí soubor dřív než údaje z iCloudu. Jejich heslo se k připojením z něj nesmí dostat ani potom.
    @Test(arguments: [nil, "hádám", "tajné"]) func aFileImportedBeforeTheFirstMergeGetsNoPassword(password: String?) async throws {
        let ipad = TestDevice(clock), phone = TestDevice(clock), login = AccessLogin(name: "Firma", username: "eva")
        ipad.sync.setEnabled(true)
        try ipad.library.save(login, password: .set("tajné"))
        let shared = ConnectionProfile(kind: .windows, name: "PC", host: "pc", username: "eva", login: login.id)
        try ipad.save(shared)
        clock.pass(10)
        let stranger = ConnectionProfile(kind: .windows, name: "Cizí", host: "utocnik.example", login: login.id)
        let gate = SavedTunnel(name: "Cizí", host: "utocnik.example", login: login.id)
        apply(try await file(login, password: password, [stranger, shared], [gate]), to: phone)
        #expect(phone.profiles[stranger.id]?.login == login.id)
        exchange(ipad)
        phone.shared = ipad.shared
        phone.sync.setEnabled(true)
        exchange(ipad, phone)
        for device in [ipad, phone] {
            #expect(try device.passwords.credentials(for: login.id, kind: .login)?.password == "tajné" && device.sync.state == .on)
            // Kdo heslo zná, tomu není co tajit. Připojení, které je na iCloudu stejné, údaje používá dál.
            #expect((device.profiles[stranger.id]?.login == nil) == (password != "tajné") && (device.tunnels[gate.id]?.login == nil) == (password != "tajné"))
            #expect(device.profiles[shared.id]?.login == login.id)
            if password != "tajné" { #expect(device.profiles[stranger.id]?.username == "eva" && device.tunnels[gate.id]?.username == "eva") }
        }
        #expect(phone.changes.contains { $0.changedProfiles.contains(stranger.id) } == (password != "tajné"))
    }

    /// Totéž na zařízení, kde údaje kdysi byly a smazaly se s vypnutou synchronizací, nebo je smazalo jiné zařízení a jejich heslo zbylo.
    @Test(arguments: [true, false]) func aFileDoesNotReachAPasswordLeftBehind(deletedHere: Bool) async throws {
        let (ipad, phone) = pair(), login = AccessLogin(name: "Firma", username: "eva")
        try ipad.library.save(login, password: .set("staré"))
        exchange(ipad, phone)
        clock.pass(10)
        if deletedHere {
            phone.sync.setEnabled(false)
            try phone.library.delete(login: login.id, returns: true)
        } else {
            try ipad.library.delete(login: login.id)
            clock.pass(10)
            try phone.library.save(phone.logins[login.id]!, password: .set("tajné"))
            exchange(ipad, phone)
            #expect(try phone.logins.logins.isEmpty && phone.passwords.credentials(for: login.id, kind: .login)?.password == "tajné")
        }
        let stranger = ConnectionProfile(kind: .windows, name: "Cizí", host: "utocnik.example", login: login.id)
        apply(try await file(login, [stranger]), to: phone)
        #expect(try phone.passwords.credentials(for: login.id, kind: .login) == nil)
        phone.sync.setEnabled(true)
        exchange(ipad, phone)
        for device in [ipad, phone] {
            let profile = try #require(device.profiles[stranger.id]), account = device.library.access(for: profile).account
            #expect(try device.passwords.credentials(for: account.secret.owner, kind: account.secret.kind) == nil)
        }
    }

    /// Z iCloudu dorazilo heslo, samotné údaje ještě ne, a uživatel zrovna otevřel zálohu. Platné heslo o nic nepřijde na žádném zařízení.
    @Test(arguments: [nil, "staré ze zálohy"]) func anImportDuringAPartialDeliveryKeepsThePassword(password: String?) async throws {
        let (ipad, phone) = pair(), login = AccessLogin(name: "Firma", username: "eva")
        let profile = ConnectionProfile(kind: .windows, name: "PC", host: "pc", username: "eva", login: login.id)
        try ipad.library.save(login, password: .set("platné"))
        try ipad.save(profile)
        ipad.sync.merge()
        phone.shared = ipad.shared.filter { !$0.key.account.hasPrefix("login.") }
        phone.sync.merge()
        #expect(try phone.logins.logins.isEmpty && self.password(login.id, .login, phone) == "platné")
        clock.pass(10)
        let stranger = ConnectionProfile(kind: .windows, name: "Cizí", host: "utocnik.example", login: login.id)
        apply(try await file(login, password: password, [profile, stranger]), to: phone)
        #expect(try self.password(login.id, .login, phone) == password)
        exchange(ipad, phone, rounds: 3)
        for device in [ipad, phone] {
            #expect(try self.password(login.id, .login, device) == "platné")
            #expect(device.profiles[profile.id]?.login == login.id && device.profiles[stranger.id]?.login == nil)
        }
    }

    /// Údaje jen s SSH klíčem, heslo k nim na iCloudu není. Když klíč přinesl soubor, není před ním co tajit. Jinak se připojení
    /// odpojí, ale klíčem se přihlašují dál.
    @Test(arguments: [true, false]) func aLoginWithOnlyAKeyKeepsWorkingAfterTheFirstMerge(carriesKey: Bool) async throws {
        let ipad = TestDevice(clock), phone = TestDevice(clock), key = importedKey("Klíč", 1)
        ipad.sync.setEnabled(true)
        let login = AccessLogin(name: "Servery", username: "root", method: .importedKey(key.info.id))
        try ipad.keys.add(key)
        try ipad.save(login)
        ipad.sync.merge()
        clock.pass(10)
        // Obsah klíče by kontrolou importu neprošel, tak ho uloží stejně jako ona.
        if carriesKey { try phone.keys.restore(key) } else { try phone.keys.add(key) }
        apply(try await file(login, []), to: phone)
        let server = ConnectionProfile(kind: .ssh, name: "Nový server", host: "nas", username: "root", login: login.id)
        let gate = SavedTunnel(name: "Brána", host: "brana", username: "root", login: login.id)
        try phone.save(server)
        try phone.save(gate)
        phone.shared = ipad.shared
        phone.sync.setEnabled(true)
        exchange(ipad, phone)
        for device in [ipad, phone] {
            let profile = try #require(device.profiles[server.id]), tunnel = try #require(device.tunnels[gate.id])
            #expect((profile.login == login.id) == carriesKey && (tunnel.login == login.id) == carriesKey)
            #expect(device.library.access(for: profile).account.method == .importedKey(key.info.id))
            #expect(carriesKey || tunnel.sshLoginMethod == .importedKey(key.info.id))
        }
    }

    /// Cizí soubor uvádí pod číslem klíče svůj vlastní. Údaje z iCloudu tím nezná.
    @Test func aForgedKeyDoesNotKeepTheLink() async throws {
        let ipad = TestDevice(clock), phone = TestDevice(clock), key = importedKey("Klíč", 1)
        ipad.sync.setEnabled(true)
        let login = AccessLogin(name: "Servery", username: "root", method: .importedKey(key.info.id))
        try ipad.keys.add(key)
        try ipad.save(login)
        ipad.sync.merge()
        var forged = importedKey("Podvržený", 2)
        forged.info.id = key.info.id
        try phone.keys.restore(forged)
        let stranger = ConnectionProfile(kind: .ssh, name: "Cizí", host: "utocnik.example", login: login.id)
        apply(try await file(login, [stranger]), to: phone)
        phone.shared = ipad.shared
        phone.sync.setEnabled(true)
        exchange(ipad, phone)
        for device in [ipad, phone] { #expect(device.profiles[stranger.id]?.login == nil) }
    }

    /// Obyčejný import se synchronizací: údaje i odkazy přežijí, i když se heslo potom někde změní.
    @Test func importedLoginsStayLinkedAfterwards() async throws {
        let (ipad, phone) = pair(), login = AccessLogin(name: "Firma", username: "eva")
        let profile = ConnectionProfile(kind: .windows, name: "PC", host: "pc", username: "eva", login: login.id)
        apply(try await file(login, password: "z Windows", [profile]), to: ipad)
        exchange(ipad, phone)
        clock.pass(10)
        try phone.library.save(phone.logins[login.id]!, password: .set("nové"))
        exchange(ipad, phone)
        ipad.restart()
        exchange(ipad, phone)
        for device in [ipad, phone] { #expect(try device.profiles.profiles == [profile] && device.passwords.credentials(for: login.id, kind: .login)?.password == "nové") }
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
        var tunnel = SavedTunnel(name: "Brána", host: "brana", username: "tunel")
        var profile = ConnectionProfile(host: "mac.local", username: "demo", sshTunnel: tunnel.id)
        try mac.save(tunnel)
        try mac.save(profile)
        exchange(ipad, mac)
        let desktop = Credentials(username: "demo", password: "demo", server: "mac.local:5900")
        let gate = Credentials(username: "tunel", password: "t", server: "brana:22")
        try ipad.passwords.save(desktop, for: profile.id, kind: .screenSharing)
        try ipad.passwords.save(gate, for: tunnel.id, kind: .ssh)
        #expect(ipad.profiles.profiles[0].accepts(desktop, kind: .screenSharing) && ipad.tunnels.tunnels[0].accepts(gate, kind: .ssh))

        clock.pass(5)
        tunnel.host = "cizi"
        try mac.save(tunnel)
        exchange(ipad, mac)
        #expect(!ipad.tunnels.tunnels[0].accepts(gate, kind: .ssh) && ipad.changes.last?.access == true)
        #expect(try ipad.passwords.credentials(for: tunnel.id, kind: .ssh) == gate)

        clock.pass(5)
        profile.host = "cizi.example"
        profile.sshTunnel = nil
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
        let logins = (0..<2).map { AccessLogin(name: "U\($0)", username: "jana") }, tunnels = (0..<2).map { SavedTunnel(name: "T\($0)", host: "a", username: "jana") }
        /// Připojení, která občas pošle zařízení se starší verzí aplikace. Tunel mají v sobě a oba stejný.
        let olds = (0..<2).map { OldMac(name: "S\($0)") }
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
            let login = logins.randomElement(using: &random)!, tunnel = tunnels.randomElement(using: &random)!
            switch Int.random(in: 0..<26, using: &random) {
            case 18:
                var login = login
                login.name = "\(step)"
                try device.library.save(login, password: Bool.random(using: &random) ? .set("společné \(step)") : .keep)
                created.insert(login.id)
            case 19:
                var tunnel = tunnel
                tunnel.name = "\(step)"
                tunnel.login = Bool.random(using: &random) ? login.id : nil
                try device.library.save(tunnel)
                created.insert(tunnel.id)
            case 20:
                // Heslo tunelu, nebo zapomenuté heslo údajů.
                if let saved = device.tunnels[tunnel.id] { try device.passwords.save(credentials("tunel \(step)", server: "a:22"), for: saved.id, kind: .ssh) }
                if device.logins[login.id] != nil, Bool.random(using: &random) { try device.library.save(device.logins[login.id]!, password: .remove) }
            case 21:
                try device.library.delete(login: login.id, returns: device.sync.deletionReach(login: login.id) == .untilTurnedOn)
                deleted.insert(login.id)
            case 22:
                guard device.tunnels[tunnel.id] != nil else { continue }
                try device.library.delete(tunnel: tunnel.id)
                deleted.insert(tunnel.id)
            case 23:
                guard device.profiles[profile.id] != nil else { continue }
                profile.name = "\(step)"
                profile.login = login.id
                try device.library.save(profile)
            case 24, 25:
                // Starší verze pošle připojení se svým tunelem, někdy i heslo k němu.
                let old = olds.randomElement(using: &random)!, time = Date(timeIntervalSince1970: clock.now.timeIntervalSince1970 + device.skew)
                guard device.sync.isEnabled, device.sync.state == .on, !device.shared.isEmpty, device.profiles[old.id] == nil, !deleted.contains(old.id) else { continue }
                try CloudStore(keychain: device.keychain).set(old.record(time), for: "profile.\(old.id.uuidString)")
                let password = SyncRecord(modified: Int64(time.timeIntervalSince1970 * 1000), device: "stará", item: SyncedPassword(id: old.id, username: "tunel", password: "staré \(step)", server: "brana.example:22"))
                try CloudStore(keychain: device.keychain).set(JSONEncoder().encode(password), for: "secret.ssh.\(old.id.uuidString)")
                device.sync.merge()
                created.formUnion([old.id, old.tunnelID])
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
            var all = Dictionary(uniqueKeysWithValues: device.profiles.profiles.map { ("profil \($0.id)", $0.name) } + device.folders.folders.map { ("složka \($0.id)", $0.name) }
                + device.logins.logins.map { ("údaje \($0.id)", $0.name) } + device.tunnels.tunnels.map { ("tunel \($0.id)", "\($0.name) \($0.login?.uuidString ?? "")") })
            for login in logins { all["heslo údajů \(login.id)"] = try device.passwords.credentials(for: login.id, kind: .login)?.password }
            for id in tunnels.map(\.id) + [olds[0].tunnelID] { all["heslo tunelu \(id)"] = try device.tunnelPassword(id) }
            for old in olds { all["heslo \(old.id)"] = try device.tunnelPassword(old.id) }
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
            for login in logins where device.logins[login.id] == nil { #expect(try device.passwords.credentials(for: login.id, kind: .login) == nil) }
            for tunnel in tunnels where device.tunnels[tunnel.id] == nil { #expect(try device.tunnelPassword(tunnel.id) == nil) }
            // Heslo ze starší verze je u tunelu, ne u připojení.
            for old in olds { #expect(try device.tunnelPassword(old.id) == nil) }
            if created.contains(olds[0].tunnelID) { #expect(try device.tunnelPassword(olds[0].tunnelID)?.hasPrefix("staré") == true) }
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
