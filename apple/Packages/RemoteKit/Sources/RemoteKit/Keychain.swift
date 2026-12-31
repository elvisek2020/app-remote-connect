import Foundation
import Security
import Synchronization

public struct KeychainError: Error, LocalizedError {
    public var status: OSStatus
    public var errorDescription: String? {
        if status == errSecInteractionNotAllowed { return "Klíčenka je zamčená." }
        let reason = SecCopyErrorMessageString(status, nil) as String? ?? "kód \(status)"
        return "Klíčenka vrátila chybu: \(reason)"
    }
}

/// Volání systému. Klíčenku na iCloudu smí používat jen podepsaná aplikace, testy si dosadí `InMemoryKeychain`.
public protocol KeychainBackend: Sendable {
    func copy(_ query: [CFString: Any], _ result: inout Any?) -> OSStatus
    func add(_ item: [CFString: Any]) -> OSStatus
    func update(_ query: [CFString: Any], _ changes: [CFString: Any]) -> OSStatus
    func delete(_ query: [CFString: Any]) -> OSStatus
}

public struct SystemKeychain: KeychainBackend {
    public init() {}

    public func copy(_ query: [CFString: Any], _ result: inout Any?) -> OSStatus {
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        result = item
        return status
    }

    public func add(_ item: [CFString: Any]) -> OSStatus { SecItemAdd(item as CFDictionary, nil) }
    public func update(_ query: [CFString: Any], _ changes: [CFString: Any]) -> OSStatus { SecItemUpdate(query as CFDictionary, changes as CFDictionary) }
    public func delete(_ query: [CFString: Any]) -> OSStatus { SecItemDelete(query as CFDictionary) }
}

/// Položky jedné služby v Klíčence: buď jen v tomto zařízení, nebo v Klíčence na iCloudu.
struct KeychainItems: Sendable {
    struct Item {
        var account: String
        var data = Data()
        /// Veřejné údaje, které jdou přečíst bez tajného obsahu.
        var generic: Data?
        var label = "RemoteApps"
        /// Verze, na které se zařízení shodla. Nil má položka, kterou uživatel uložil od posledního sloučení nebo ještě před
        /// zavedením synchronizace; dobu uložení pak říká `modified`.
        var stamp: SyncStamp?
        /// Kdy se položka v Klíčence změnila. Nastavit ho nejde.
        var modified = Date.distantPast
    }

    let service: String
    let backend: any KeychainBackend
    var isShared = false

    func query(_ account: String?) -> [CFString: Any] {
        var query: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: service]
        if let account { query[kSecAttrAccount] = account }
        if isShared {
            query[kSecAttrSynchronizable] = true
            #if os(macOS)
            query[kSecUseDataProtectionKeychain] = true
            #endif
        }
        return query
    }

    func addition(_ item: Item) -> [CFString: Any] {
        var query = query(item.account)
        query[kSecValueData] = item.data
        query[kSecAttrGeneric] = item.generic
        query[kSecAttrLabel] = item.label
        query[kSecAttrComment] = item.stamp?.text
        if isShared {
            query[kSecAttrAccessible] = kSecAttrAccessibleWhenUnlocked
        } else {
            #if !os(macOS)
            query[kSecAttrAccessible] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
            #endif
        }
        return query
    }

    /// - Parameter withData: I s tajným obsahem. Umí to jen Klíčenka na iCloudu, ta v zařízení Macu ho vydává po jednom.
    func list(withData: Bool = false) throws -> [Item] {
        var query = query(nil)
        query[kSecMatchLimit] = kSecMatchLimitAll
        query[kSecReturnAttributes] = true
        if withData { query[kSecReturnData] = true }
        var result: Any?
        let status = backend.copy(query, &result)
        if status == errSecItemNotFound { return [] }
        guard status == errSecSuccess, let items = result as? [[CFString: Any]] else { throw KeychainError(status: status == errSecSuccess ? errSecDecode : status) }
        return items.compactMap(Self.item)
    }

    func item(_ account: String) throws -> Item? {
        var query = query(account)
        query[kSecMatchLimit] = kSecMatchLimitOne
        query[kSecReturnAttributes] = true
        query[kSecReturnData] = true
        var result: Any?
        let status = backend.copy(query, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let found = result as? [CFString: Any], found[kSecValueData] is Data, let item = Self.item(found) else {
            throw KeychainError(status: status == errSecSuccess ? errSecDecode : status)
        }
        return item
    }

    func add(_ item: Item) throws { try check(backend.add(addition(item))) }

    /// Přidá položku, nebo přepíše tu, která tam je.
    func write(_ item: Item) throws {
        var status = update(item)
        if status == errSecItemNotFound {
            status = backend.add(addition(item))
            // Mezitím ji sem přenesla Klíčenka na iCloudu.
            if status == errSecDuplicateItem { status = update(item) }
        }
        try check(status)
    }

    private func update(_ item: Item) -> OSStatus {
        var changes: [CFString: Any] = [kSecValueData: item.data]
        changes[kSecAttrGeneric] = item.generic
        // Prázdný text zruší značku předchozí verze.
        if !isShared { changes[kSecAttrComment] = item.stamp?.text ?? "" }
        return backend.update(query(item.account), changes)
    }

    func delete(_ account: String) throws {
        let status = backend.delete(query(account))
        if status != errSecItemNotFound { try check(status) }
    }

    private func check(_ status: OSStatus) throws {
        guard status == errSecSuccess else { throw KeychainError(status: status) }
    }

    private static func item(_ attributes: [CFString: Any]) -> Item? {
        guard let account = attributes[kSecAttrAccount] as? String else { return nil }
        return Item(
            account: account, data: attributes[kSecValueData] as? Data ?? Data(), generic: attributes[kSecAttrGeneric] as? Data,
            label: attributes[kSecAttrLabel] as? String ?? "RemoteApps", stamp: (attributes[kSecAttrComment] as? String).flatMap(SyncStamp.init),
            modified: attributes[kSecAttrModificationDate] as? Date ?? .distantPast
        )
    }
}

/// Klíčenka jen v paměti; pro testy. Rozumí jen dotazům, jaké aplikace skládá.
public final class InMemoryKeychain: KeychainBackend {
    struct Key: Hashable { var service: String, account: String, isShared: Bool }
    struct Entry: Equatable { var data: Data, generic: Data?, label: String?, comment: String?, modified: Date }

    let entries = Mutex<[Key: Entry]>([:])
    /// Jména údajů v každém dotazu.
    let queries = Mutex<[Set<String>]>([])
    /// Chyby, které má Klíčenka vracet: v zařízení a na iCloudu.
    let failures = Mutex<(device: OSStatus, shared: OSStatus)>((errSecSuccess, errSecSuccess))
    /// Chyba jen při čtení ze zařízení; zápis projde.
    let readFailure = Mutex(errSecSuccess)
    let clock = Mutex<@Sendable () -> Date>({ .now })

    public init() {}

    private func isShared(_ query: [CFString: Any]) -> Bool { query[kSecAttrSynchronizable] as? Bool == true }

    private func matching(_ query: [CFString: Any]) -> [Key] {
        entries.withLock { entries in
            entries.keys.filter {
                $0.service == query[kSecAttrService] as? String && $0.isShared == isShared(query)
                    && (query[kSecAttrAccount] == nil || $0.account == query[kSecAttrAccount] as? String)
            }
        }
    }

    private func failure(_ query: [CFString: Any]) -> OSStatus? {
        queries.withLock { $0.append(Set(query.keys.map { $0 as String })) }
        let status = failures.withLock { isShared(query) ? $0.shared : $0.device }
        return status == errSecSuccess ? nil : status
    }

    private func now() -> Date { clock.withLock { $0 }() }

    public func copy(_ query: [CFString: Any], _ result: inout Any?) -> OSStatus {
        if let failure = failure(query) { return failure }
        let readFailure = readFailure.withLock { $0 }
        if readFailure != errSecSuccess, !isShared(query) { return readFailure }
        let found: [[CFString: Any]] = matching(query).compactMap { key in
            guard let entry = entries.withLock({ $0[key] }) else { return nil }
            var item: [CFString: Any] = [kSecAttrAccount: key.account, kSecAttrModificationDate: entry.modified]
            item[kSecAttrGeneric] = entry.generic
            item[kSecAttrLabel] = entry.label
            item[kSecAttrComment] = entry.comment
            if query[kSecReturnData] as? Bool == true { item[kSecValueData] = entry.data }
            return item
        }
        guard let first = found.first else { return errSecItemNotFound }
        result = query[kSecMatchLimit] as? String == kSecMatchLimitAll as String ? found : first
        return errSecSuccess
    }

    public func add(_ item: [CFString: Any]) -> OSStatus {
        if let failure = failure(item) { return failure }
        guard matching(item).isEmpty else { return errSecDuplicateItem }
        guard let service = item[kSecAttrService] as? String, let account = item[kSecAttrAccount] as? String, let data = item[kSecValueData] as? Data else { return errSecParam }
        let entry = Entry(data: data, generic: item[kSecAttrGeneric] as? Data, label: item[kSecAttrLabel] as? String, comment: item[kSecAttrComment] as? String, modified: now())
        entries.withLock { $0[Key(service: service, account: account, isShared: isShared(item))] = entry }
        return errSecSuccess
    }

    public func update(_ query: [CFString: Any], _ changes: [CFString: Any]) -> OSStatus {
        if let failure = failure(query) { return failure }
        guard let key = matching(query).first else { return errSecItemNotFound }
        let modified = now()
        entries.withLock {
            if let data = changes[kSecValueData] as? Data { $0[key]?.data = data }
            if let generic = changes[kSecAttrGeneric] as? Data { $0[key]?.generic = generic }
            if let comment = changes[kSecAttrComment] as? String { $0[key]?.comment = comment }
            $0[key]?.modified = modified
        }
        return errSecSuccess
    }

    public func delete(_ query: [CFString: Any]) -> OSStatus {
        if let failure = failure(query) { return failure }
        let keys = matching(query)
        entries.withLock { for key in keys { $0[key] = nil } }
        return keys.isEmpty ? errSecItemNotFound : errSecSuccess
    }
}

/// Typ s tajným obsahem: do logu, chybové hlášky ani výpisu testu se dostane jen jeho jméno.
protocol Redacted: CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {}

extension Redacted {
    public var description: String { "\(Self.self)(…)" }
    public var debugDescription: String { description }
    public var customMirror: Mirror { Mirror(self, children: []) }
}
