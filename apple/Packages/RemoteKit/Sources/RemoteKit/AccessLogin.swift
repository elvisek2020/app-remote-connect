import Foundation
import Observation

/// Čím se k SSH serveru přihlašovat jako první. Heslo zůstává jako záloha.
public enum SSHLoginMethod: Hashable, Sendable {
    case password
    /// Klíč tohoto zařízení, na každém je jiný.
    case deviceKey
    case importedKey(UUID)
}

/// Co má svůj účet a k němu může mít SSH klíč: připojení, přístupové údaje a tunel.
public protocol SSHKeyOwner: Identifiable, Sendable {
    /// Přihlašovat se klíčem tohoto zařízení.
    var usesDeviceKey: Bool? { get set }
    /// Importovaný klíč, kterým se přihlašovat.
    var importedKey: UUID? { get set }
}

extension SSHKeyOwner {
    public var sshLoginMethod: SSHLoginMethod {
        get { importedKey.map { .importedKey($0) } ?? (usesDeviceKey == true ? .deviceKey : .password) }
        set {
            usesDeviceKey = newValue == .deviceKey ? true : nil
            importedKey = if case .importedKey(let id) = newValue { id } else { nil }
        }
    }
}

/// Přístupové údaje: účet, který může používat víc připojení a tunelů. Popis formátu je v docs/FORMAT.md. Heslo tu není, je
/// v `SecretStore` pod druhem `login`.
public struct AccessLogin: StoredItem, SSHKeyOwner {
    public static let currentSchema = 1

    public var schema = Self.currentSchema
    public var id: UUID
    public var name: String
    public var username: String
    public var usesDeviceKey: Bool?
    /// Použije ho jen SSH.
    public var importedKey: UUID?
    var unknownFields = UnknownFields()

    public init(id: UUID = UUID(), name: String = "", username: String = "", method: SSHLoginMethod = .password) {
        self.id = id
        self.name = name
        self.username = username
        sshLoginMethod = method
    }

    public var displayName: String { name }

    /// Jde uložit.
    public var isComplete: Bool { ConnectionFolder.validName(name) != nil && Self.isUsername(username.trimmed) }

    public var isWellFormed: Bool {
        ConnectionFolder.validName(name) == name && Self.isUsername(username) && (importedKey == nil || usesDeviceKey != true)
    }

    private static func isUsername(_ name: String) -> Bool { !name.isEmpty && name.isPlain(upTo: 256) }

    func trimmed() -> AccessLogin {
        var copy = self
        (copy.name, copy.username) = (name.trimmed, username.trimmed)
        return copy
    }

    /// Úpravy z editoru, přenesené na verzi, kterou mezitím uložilo jiné zařízení.
    func rebased(from original: AccessLogin, onto current: AccessLogin) -> AccessLogin {
        var result = current
        if name != original.name { result.name = name }
        if username != original.username { result.username = username }
        if sshLoginMethod != original.sshLoginMethod { result.sshLoginMethod = sshLoginMethod }
        return result
    }
}

extension AccessLogin {
    private enum CodingKeys: CodingKey, CaseIterable { case schema, id, name, username, usesDeviceKey, importedKey }

    public init(from decoder: any Decoder) throws {
        let fields = try decoder.container(keyedBy: CodingKeys.self)
        schema = try fields.decode(Int.self, forKey: .schema)
        id = try fields.decode(UUID.self, forKey: .id)
        name = try fields.decode(String.self, forKey: .name)
        username = try fields.decode(String.self, forKey: .username)
        usesDeviceKey = try fields.decodeIfPresent(Bool.self, forKey: .usesDeviceKey)
        importedKey = try fields.decodeIfPresent(UUID.self, forKey: .importedKey)
        unknownFields = try UnknownFields(from: decoder, known: CodingKeys.names)
    }

    public func encode(to encoder: any Encoder) throws {
        try unknownFields.encode(to: encoder, known: CodingKeys.names)
        var fields = encoder.container(keyedBy: CodingKeys.self)
        try fields.encode(schema, forKey: .schema)
        try fields.encode(id, forKey: .id)
        try fields.encode(name, forKey: .name)
        try fields.encode(username, forKey: .username)
        try fields.encodeIfPresent(usesDeviceKey, forKey: .usesDeviceKey)
        try fields.encodeIfPresent(importedKey, forKey: .importedKey)
    }
}

/// Přístupové údaje na disku.
@Observable
public final class LoginStore: ItemStore<AccessLogin> {
    public var logins: [AccessLogin] { items }

    public static func defaultDirectory() -> URL { .remoteApps("Logins") }

    override func checked(_ item: AccessLogin) throws -> AccessLogin {
        let login = item.trimmed()
        guard ConnectionFolder.validName(login.name) != nil else { throw ProfileStoreError.name }
        guard login.isWellFormed else { throw ProfileStoreError.username }
        return login
    }
}
