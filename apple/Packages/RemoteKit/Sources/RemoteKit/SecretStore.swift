import Foundation
import Security
import Synchronization

/// Ke které službě profilu heslo patří.
public enum SecretKind: String, Sendable, CaseIterable {
    case screenSharing
    case ssh
}

public struct Credentials: Codable, Sendable, Equatable {
    public var username: String
    public var password: String
    /// Server, který heslo přijal. Jinému se nikdy samo nepošle, ani když se profil mezitím změnil.
    public var server: String?

    public init(username: String, password: String, server: String? = nil) {
        self.username = username
        self.password = password
        self.server = server
    }
}

public protocol SecretStore: Sendable {
    func credentials(for profile: UUID, kind: SecretKind) throws -> Credentials?
    func save(_ credentials: Credentials, for profile: UUID, kind: SecretKind) throws
    func delete(for profile: UUID, kind: SecretKind) throws
}

extension SecretStore {
    public func deleteAll(for profile: UUID) throws {
        for kind in SecretKind.allCases { try delete(for: profile, kind: kind) }
    }
}

public struct KeychainError: Error, LocalizedError {
    public var status: OSStatus
    public var errorDescription: String? {
        let reason = SecCopyErrorMessageString(status, nil) as String? ?? "kód \(status)"
        return "Klíčenka vrátila chybu: \(reason)"
    }
}

/// Klíčenka zařízení. Položky se nesynchronizují a na iOS jsou dostupné jen na odemčeném zařízení.
public struct KeychainSecretStore: SecretStore {
    private let service: String

    public init(service: String = "cz.elvisek.remoteapps") {
        self.service = service
    }

    private func query(_ profile: UUID, _ kind: SecretKind) -> [CFString: Any] {
        [
            kSecClass: kSecClassGenericPassword,
            kSecAttrService: "\(service).\(kind.rawValue)",
            kSecAttrAccount: profile.uuidString,
        ]
    }

    public func credentials(for profile: UUID, kind: SecretKind) throws -> Credentials? {
        var query = query(profile, kind)
        query[kSecReturnData] = true
        query[kSecMatchLimit] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else { throw KeychainError(status: status) }
        return try JSONDecoder().decode(Credentials.self, from: data)
    }

    public func save(_ credentials: Credentials, for profile: UUID, kind: SecretKind) throws {
        let data = try JSONEncoder().encode(credentials)
        let query = query(profile, kind)
        let update = SecItemUpdate(query as CFDictionary, [kSecValueData: data] as CFDictionary)
        if update == errSecSuccess { return }
        guard update == errSecItemNotFound else { throw KeychainError(status: update) }
        var item = query
        item[kSecValueData] = data
        item[kSecAttrLabel] = "RemoteApps"
        #if !os(macOS)
        item[kSecAttrAccessible] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        #endif
        let status = SecItemAdd(item as CFDictionary, nil)
        guard status == errSecSuccess else { throw KeychainError(status: status) }
    }

    public func delete(for profile: UUID, kind: SecretKind) throws {
        let status = SecItemDelete(query(profile, kind) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw KeychainError(status: status) }
    }
}

/// Jen v paměti; pro testy a ukázku.
public final class InMemorySecretStore: SecretStore {
    private let items = Mutex<[String: Credentials]>([:])

    public init() {}

    private func key(_ profile: UUID, _ kind: SecretKind) -> String { "\(profile)/\(kind.rawValue)" }

    public func credentials(for profile: UUID, kind: SecretKind) -> Credentials? {
        items.withLock { $0[key(profile, kind)] }
    }

    public func save(_ credentials: Credentials, for profile: UUID, kind: SecretKind) {
        items.withLock { $0[key(profile, kind)] = credentials }
    }

    public func delete(for profile: UUID, kind: SecretKind) {
        items.withLock { $0[key(profile, kind)] = nil }
    }
}
