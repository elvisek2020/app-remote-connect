import Foundation
import Security
import Synchronization
import Testing
@testable import RemoteKit

extension InMemoryKeychain {
    var shared: [String: Entry] { entries.withLock { Dictionary($0.filter(\.key.isShared).map { ($0.key.account, $0.value) }) { $1 } } }
    var device: [String: Entry] { entries.withLock { Dictionary($0.filter { !$0.key.isShared }.map { ("\($0.key.service)/\($0.key.account)", $0.value) }) { $1 } } }
    /// Jestli některý dotaz sahal na iCloud.
    var askedICloud: Bool { queries.withLock { $0.contains { $0.contains(kSecAttrSynchronizable as String) } } }

    /// Položka tak, jak ji zapsala verze bez synchronizace.
    func addOld(_ credentials: Credentials, for id: UUID, kind: SecretKind) throws {
        #expect(add([
            kSecClass: kSecClassGenericPassword, kSecAttrService: "cz.elvisek.remoteapps.\(kind.rawValue)", kSecAttrAccount: id.uuidString,
            kSecValueData: try JSONEncoder().encode(credentials), kSecAttrLabel: "RemoteApps",
        ]) == errSecSuccess)
    }

    func addOld(_ key: ImportedSSHKey) throws {
        var secret = ["file": key.file.base64EncodedString()]
        secret["passphrase"] = key.passphrase
        #expect(add([
            kSecClass: kSecClassGenericPassword, kSecAttrService: "cz.elvisek.remoteapps.sshkey", kSecAttrAccount: key.info.id.uuidString,
            kSecValueData: try JSONEncoder().encode(secret), kSecAttrGeneric: try JSONEncoder().encode(key.info), kSecAttrLabel: "RemoteApps SSH: \(key.info.name)",
        ]) == errSecSuccess)
    }
}

func credentials(_ password: String, server: String = "a:22", username: String = "jana") -> Credentials {
    Credentials(username: username, password: password, server: server)
}

func importedKey(_ name: String, _ publicKey: UInt8) -> ImportedSSHKey {
    ImportedSSHKey(
        info: SSHKeyInfo(id: UUID(), name: name, algorithm: "ssh-ed25519", publicKey: Data([publicKey]), asksForPassphrase: false),
        file: Data("soubor \(name)".utf8), passphrase: "heslo ke klíči"
    )
}

struct KeychainQueryTests {
    private let item = KeychainItems.Item(account: "ucet", data: Data([1]))

    /// Beze změny proti verzi, která synchronizaci neměla: jinak by aplikace svá uložená hesla nenašla.
    @Test func deviceItemsNeverLeaveTheDevice() {
        let items = KeychainItems(service: "s", backend: InMemoryKeychain())
        #expect(Set(items.query("ucet").keys) == [kSecClass, kSecAttrService, kSecAttrAccount])
        let addition = items.addition(item)
        #if os(macOS)
        #expect(Set(addition.keys) == [kSecClass, kSecAttrService, kSecAttrAccount, kSecValueData, kSecAttrLabel])
        #else
        #expect(Set(addition.keys) == [kSecClass, kSecAttrService, kSecAttrAccount, kSecValueData, kSecAttrLabel, kSecAttrAccessible])
        #expect(addition[kSecAttrAccessible] as! CFString == kSecAttrAccessibleWhenUnlockedThisDeviceOnly)
        #endif
    }

    @Test func cloudItemsAreSynchronizable() {
        let items = CloudStore(keychain: InMemoryKeychain()).items
        #expect(items.service == "cz.elvisek.remoteapps.sync")
        for query in [items.query("ucet"), items.query(nil), items.addition(item)] {
            #expect(query[kSecAttrSynchronizable] as? Bool == true)
            #if os(macOS)
            #expect(query[kSecUseDataProtectionKeychain] as? Bool == true)
            #endif
        }
        #expect(items.addition(item)[kSecAttrAccessible] as! CFString == kSecAttrAccessibleWhenUnlocked)
    }

    /// Položku přinesla Klíčenka na iCloudu mezi hledáním a přidáním.
    @Test func aWriteConflictOverwrites() throws {
        final class Racing: KeychainBackend {
            let keychain = InMemoryKeychain()
            let isFirst = Mutex(true)
            func copy(_ query: [CFString: Any], _ result: inout Any?) -> OSStatus { keychain.copy(query, &result) }
            func add(_ item: [CFString: Any]) -> OSStatus { keychain.add(item) }
            func delete(_ query: [CFString: Any]) -> OSStatus { keychain.delete(query) }
            func update(_ query: [CFString: Any], _ changes: [CFString: Any]) -> OSStatus {
                if isFirst.withLock({ defer { $0 = false }; return $0 }) {
                    var item = query
                    item[kSecValueData] = Data("cizí".utf8)
                    _ = keychain.add(item)
                    return errSecItemNotFound
                }
                return keychain.update(query, changes)
            }
        }
        let cloud = CloudStore(keychain: Racing())
        try cloud.set(Data("moje".utf8), for: "a")
        #expect(try cloud.entries() == ["a": Data("moje".utf8)])
    }

    @Test func aFailureIsNotAnEmptyCloud() throws {
        let keychain = InMemoryKeychain(), cloud = CloudStore(keychain: keychain)
        #expect(try cloud.entries().isEmpty)
        for status in [errSecInteractionNotAllowed, errSecMissingEntitlement, errSecNotAvailable] {
            keychain.failures.withLock { $0.shared = status }
            #expect { try cloud.entries() } throws: { ($0 as? KeychainError)?.status == status }
            #expect(throws: KeychainError.self) { try cloud.set(Data(), for: "a") }
        }
    }
}

struct KeychainSecretTests {
    let keychain = InMemoryKeychain()
    let id = UUID()
    var store: KeychainSecretStore { KeychainSecretStore(keychain: keychain) }

    @Test func savesAndDeletes() throws {
        try store.save(credentials("a"), for: id, kind: .ssh)
        try store.save(credentials("b"), for: id, kind: .ssh)
        #expect(try store.credentials(for: id, kind: .ssh) == credentials("b"))
        #expect(try store.credentials(for: id, kind: .screenSharing) == nil)
        try store.delete(for: id, kind: .ssh)
        try store.delete(for: id, kind: .ssh)
        #expect(try store.credentials(for: id, kind: .ssh) == nil && !keychain.askedICloud)
    }

    @Test func itemsFromTheVersionWithoutSyncLoad() throws {
        let key = importedKey("Pi", 1), keys = KeychainSSHKeyStore(keychain: keychain)
        try keychain.addOld(credentials("z minula"), for: id, kind: .ssh)
        try keychain.addOld(key)
        let before = keychain.device
        #expect(try store.credentials(for: id, kind: .ssh) == credentials("z minula"))
        #expect(try keys.keys() == [key.info] && keys.key(key.info.id)?.file == key.file && keys.key(key.info.id)?.passphrase == key.passphrase)
        #expect(keychain.device == before)
    }

    @Test func otherErrorsAreNotAMissingPassword() throws {
        keychain.failures.withLock { $0.device = errSecInteractionNotAllowed }
        #expect(throws: KeychainError.self) { try store.credentials(for: id, kind: .ssh) }
    }

    /// Po úpravě připojení zmizí jen heslo, které k němu opravdu přestalo patřit.
    @Test func editingForgetsOnlyWhatStoppedBelonging() throws {
        let old = ConnectionProfile(id: id, kind: .ssh, host: "a", username: "jana")
        var new = old
        new.host = "b"
        try store.save(credentials("staré"), for: id, kind: .ssh)
        try store.discardInvalidated(from: old, to: new)
        #expect(try store.credentials(for: id, kind: .ssh) == nil)
        // Tohle už k nové adrese uložilo jiné zařízení, dřív než sem dorazila.
        for server in ["b:22", "c:22"] {
            try store.save(credentials("nové", server: server), for: id, kind: .ssh)
            try store.discardInvalidated(from: old, to: new)
            #expect(try store.credentials(for: id, kind: .ssh)?.password == "nové")
        }
    }

    @Test func secretsAreNotPrinted() {
        let password = SyncedPassword(id: id, username: "jana", password: "tajné", server: "a:22"), key = SyncedKey(importedKey("tajné", 1))
        let values: [Any] = [
            credentials("tajné"), [credentials("tajné")], password, key, SyncRecord(modified: 1, device: "A", item: password), SyncRecord(modified: 1, device: "A", item: key),
        ]
        for value in values {
            var dumped = ""
            dump(value, to: &dumped)
            #expect(!"\(value)".contains("tajné") && !String(reflecting: value).contains("tajné") && !dumped.contains("tajné"))
        }
    }
}

struct KeychainKeyTests {
    let keychain = InMemoryKeychain()
    var store: KeychainSSHKeyStore { KeychainSSHKeyStore(keychain: keychain) }

    @Test func savesAndDeletes() throws {
        let key = importedKey("Pi", 1)
        try store.add(key)
        #expect(try store.keys() == [key.info] && store.key(key.info.id)?.passphrase == key.passphrase)
        #expect(throws: SSHKeyImportError.duplicate(name: "Pi")) { try store.add(importedKey("Podruhé", 1)) }
        try store.delete(key.info.id)
        #expect(try store.keys().isEmpty && store.key(key.info.id) == nil && !keychain.askedICloud)
    }

    @Test func aDamagedItemDoesNotHideTheOthers() throws {
        try store.add(importedKey("Dobrý", 1))
        try KeychainItems(service: "cz.elvisek.remoteapps.sshkey", backend: keychain).add(.init(account: "nesmysl", generic: Data([1])))
        #expect(try store.keys().map(\.name) == ["Dobrý"])
    }
}
