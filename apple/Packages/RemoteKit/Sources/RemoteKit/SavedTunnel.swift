import CryptoKit
import Foundation
import Observation
import RemoteDesktopCore

/// SSH server, přes který se jde k Macu. Popis formátu je v docs/FORMAT.md. Heslo je v `SecretStore` pod druhem `ssh`.
public struct SavedTunnel: StoredItem, SSHKeyOwner {
    public static let currentSchema = 1

    public var schema = Self.currentSchema
    public var id: UUID
    public var name: String
    public var host: String
    public var port: UInt16
    /// Prázdný může být jen s `login`.
    public var username: String
    /// Přístupové údaje. Když neexistují, platí vlastní účet a údaj zůstane.
    public var login: UUID?
    public var usesDeviceKey: Bool?
    public var importedKey: UUID?
    var unknownFields = UnknownFields()

    public init(
        id: UUID = UUID(), name: String = "", host: String = "", port: UInt16 = 22, username: String = "", login: UUID? = nil,
        method: SSHLoginMethod = .password
    ) {
        self.id = id
        self.name = name
        self.host = host
        self.port = port
        self.username = username
        self.login = login
        sshLoginMethod = method
    }

    public var displayName: String { name }
    public var endpoint: Endpoint { Endpoint(host: host, port: port) }
    /// Server, kterému patří heslo.
    var server: String { endpoint.description.lowercased() }

    /// Číslo, pod kterým se uloží tunel ze souboru, když svoje mít nesmí. Ze stejného tunelu vyjde vždycky stejné.
    var copyID: UUID { .derived(from: "remoteapps-tunnel-copy/1\n\(id.uuidString)", host: host, port: port, username: username) }

    /// Jde uložit.
    public var isComplete: Bool {
        let copy = trimmed()
        return ConnectionFolder.validName(name) != nil && copy.hasServer && copy.isPlain
    }

    public var isWellFormed: Bool {
        ConnectionFolder.validName(name) == name && hasServer && isPlain && (importedKey == nil || usesDeviceKey != true)
    }

    private var hasServer: Bool { !host.isEmpty && port != 0 && (!username.isEmpty || login != nil) }

    private var isPlain: Bool {
        host.isHost && username.isPlain(upTo: 256)
    }

    func trimmed() -> SavedTunnel {
        var copy = self
        (copy.name, copy.host, copy.username) = (name.trimmed, host.trimmed, username.trimmed)
        return copy
    }

    /// Úpravy z editoru, přenesené na verzi, kterou mezitím uložilo jiné zařízení. Adresa s portem a účet s údaji patří k sobě.
    func rebased(from original: SavedTunnel, onto current: SavedTunnel) -> SavedTunnel {
        var result = current
        if name != original.name { result.name = name }
        if (host, port) != (original.host, original.port) { (result.host, result.port) = (host, port) }
        if (login, username) != (original.login, original.username) { (result.login, result.username) = (login, username) }
        if login != original.login || sshLoginMethod != original.sshLoginMethod { result.sshLoginMethod = sshLoginMethod }
        // Ze stejného důvodu jako u připojení.
        if result.login != nil, !result.sharesLogin(with: self), !result.sharesLogin(with: current) { result.login = nil }
        return result
    }

    /// Posílá stejné přístupové údaje stejnému serveru.
    func sharesLogin(with other: SavedTunnel) -> Bool { login == other.login && server == other.server }
}

extension SavedTunnel {
    private enum CodingKeys: CodingKey, CaseIterable { case schema, id, name, host, port, username, login, usesDeviceKey, importedKey }

    public init(from decoder: any Decoder) throws {
        let fields = try decoder.container(keyedBy: CodingKeys.self)
        schema = try fields.decode(Int.self, forKey: .schema)
        id = try fields.decode(UUID.self, forKey: .id)
        name = try fields.decode(String.self, forKey: .name)
        host = try fields.decode(String.self, forKey: .host)
        port = try fields.decode(UInt16.self, forKey: .port)
        username = try fields.decode(String.self, forKey: .username)
        login = try fields.decodeIfPresent(UUID.self, forKey: .login)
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
        try fields.encode(host, forKey: .host)
        try fields.encode(port, forKey: .port)
        try fields.encode(username, forKey: .username)
        try fields.encodeIfPresent(login, forKey: .login)
        try fields.encodeIfPresent(usesDeviceKey, forKey: .usesDeviceKey)
        try fields.encodeIfPresent(importedKey, forKey: .importedKey)
    }
}

/// Tunely na disku.
@Observable
public final class TunnelStore: ItemStore<SavedTunnel> {
    public var tunnels: [SavedTunnel] { items }

    public static func defaultDirectory() -> URL { .remoteApps("Tunnels") }

    override func checked(_ item: SavedTunnel) throws -> SavedTunnel {
        let tunnel = item.trimmed()
        guard ConnectionFolder.validName(tunnel.name) != nil else { throw ProfileStoreError.name }
        guard tunnel.isWellFormed else { throw ProfileStoreError.tunnel }
        return tunnel
    }
}

/// Tunel, jak ho mělo připojení ve starší verzi přímo v sobě. Převod je popsaný v docs/FORMAT.md.
struct OldTunnel: Decodable {
    /// Prázdný znamená adresu připojení.
    var host: String
    var port: UInt16
    var username: String

    /// Uložený tunel, který ho nahradí. Ze stejného tunelu vyjde na všech zařízeních stejný.
    func saved(for profileHost: String) -> SavedTunnel {
        let host = host.trimmed.isEmpty ? profileHost.trimmed : host.trimmed, username = username.trimmed
        let id = UUID.derived(from: "remoteapps-tunnel/1", host: host, port: port, username: username)
        return SavedTunnel(id: id, name: String(host.prefix(ConnectionFolder.longestName)), host: host, port: port, username: username)
    }

    private struct Holder: Decodable {
        var kind: String
        var host: String
        var tunnel: OldTunnel?
        var sshTunnel: UUID?
    }

    private struct Record: Decodable { var item: Holder? }

    /// Tunel ze souboru s připojením, nebo ze záznamu na iCloudu.
    static func find(in data: Data, isRecord: Bool = false) -> SavedTunnel? {
        let decoder = JSONDecoder()
        let holder = isRecord ? (try? decoder.decode(Record.self, from: data))?.item : try? decoder.decode(Holder.self, from: data)
        guard let holder, holder.kind == ConnectionProfile.Kind.macScreenSharing.rawValue, holder.sshTunnel == nil else { return nil }
        return holder.tunnel?.saved(for: holder.host)
    }
}

extension UUID {
    /// Číslo spočítané z toho, kam tunel vede, podle docs/FORMAT.md.
    fileprivate static func derived(from prefix: String, host: String, port: UInt16, username: String) -> UUID {
        let text = "\(prefix)\n\(host.lowercased())\n\(port)\n\(username.precomposedStringWithCanonicalMapping)"
        var bytes = Array(SHA256.hash(data: Data(text.utf8)).prefix(16))
        bytes[6] = bytes[6] & 0x0F | 0x80
        bytes[8] = bytes[8] & 0x3F | 0x80
        return bytes.withUnsafeBytes { UUID(uuid: $0.loadUnaligned(as: uuid_t.self)) }
    }
}
