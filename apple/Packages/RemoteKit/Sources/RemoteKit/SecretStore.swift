import Foundation
import Synchronization

/// Ke komu a k čemu heslo patří.
public enum SecretKind: String, Sendable, CaseIterable {
    /// Vlastní heslo připojení k Macu nebo k Windows.
    case screenSharing
    /// Vlastní heslo připojení k SSH, nebo heslo tunelu.
    case ssh
    /// Heslo přístupových údajů. Jediné, které nepatří jednomu serveru, protože ho uživatel připojením přiřadil sám.
    case login
}

/// Kdo má v `SecretStore` pod svým `id` heslo.
protocol SecretOwner: Identifiable where ID == UUID {
    static var secretKinds: [SecretKind] { get }
    /// Jestli uložené heslo patří serveru a účtu, které má položka teď. Jinému se nesmí poslat.
    func accepts(_ credentials: Credentials, kind: SecretKind) -> Bool
}

extension ConnectionProfile: SecretOwner {
    static let secretKinds: [SecretKind] = [.screenSharing, .ssh]

    func accepts(_ credentials: Credentials, kind: SecretKind) -> Bool {
        // Terminál žádné heslo k ploše nemá, plocha žádné k SSH a odkaz žádné vůbec.
        guard kind == (self.kind == .ssh ? .ssh : .screenSharing), let server = server(for: kind) else { return false }
        return credentials.server == server && (username.isEmpty || username == credentials.username)
    }
}

extension SavedTunnel: SecretOwner {
    static let secretKinds: [SecretKind] = [.ssh]

    func accepts(_ credentials: Credentials, kind: SecretKind) -> Bool {
        kind == .ssh && credentials.server == server && !username.isEmpty && username == credentials.username
    }
}

extension AccessLogin: SecretOwner {
    static let secretKinds: [SecretKind] = [.login]

    /// Heslo patří účtu: když ho mezitím změnilo jiné zařízení, přestává platit.
    func accepts(_ credentials: Credentials, kind: SecretKind) -> Bool {
        kind == .login && credentials.server == "" && !username.isEmpty && username == credentials.username
    }
}

public struct Credentials: Codable, Sendable, Equatable {
    public var username: String
    public var password: String
    /// Server, který heslo přijal. Jinému se nikdy samo nepošle, ani když se profil mezitím změnil. U přístupových údajů je
    /// prázdný.
    public var server: String?

    public init(username: String, password: String, server: String? = nil) {
        self.username = username
        self.password = password
        self.server = server
    }
}

public protocol SecretStore: Sendable {
    func credentials(for id: UUID, kind: SecretKind) throws -> Credentials?
    func save(_ credentials: Credentials, for id: UUID, kind: SecretKind) throws
    /// Se zapnutou synchronizací smaže heslo na všech zařízeních, která ji mají zapnutou.
    func delete(for id: UUID, kind: SecretKind) throws
    /// Uklidí heslo, které přestalo platit. Na rozdíl od `delete` zmizí na ostatních zařízeních jen tohle: novější, o kterém
    /// se tu ještě neví, zůstane.
    func discard(for id: UUID, kind: SecretKind) throws
    /// Smaže heslo jen v tomhle zařízení. Když je i na iCloudu, další sloučení ho vrátí.
    func deleteHere(for id: UUID, kind: SecretKind) throws
    /// Uloží heslo nové položky ze souboru. Při synchronizaci prohraje s tím, které už na iCloudu je.
    func restore(_ credentials: Credentials, for id: UUID, kind: SecretKind) throws
}

extension SecretStore {
    public func discard(for id: UUID, kind: SecretKind) throws { try delete(for: id, kind: kind) }
    public func deleteHere(for id: UUID, kind: SecretKind) throws { try delete(for: id, kind: kind) }
    public func restore(_ credentials: Credentials, for id: UUID, kind: SecretKind) throws { try save(credentials, for: id, kind: kind) }

    /// Jen heslo, které patří serveru a účtu položky. Mohlo ho uložit i jiné zařízení k adrese, která sem ještě nedorazila.
    func credentials(for owner: some SecretOwner, kind: SecretKind) throws -> Credentials? {
        try credentials(for: owner.id, kind: kind).flatMap { owner.accepts($0, kind: kind) ? $0 : nil }
    }

    /// - Parameter id: Připojení, tunel nebo přístupové údaje.
    public func deleteAll(for id: UUID) throws {
        for kind in SecretKind.allCases { try delete(for: id, kind: kind) }
    }

    /// Uklidí hesla, která po úpravě přestala platit. Heslo, které nepatřilo ani k původní podobě, uložilo jiné zařízení a
    /// nechá se být.
    func discardInvalidated<Owner: SecretOwner>(from old: Owner, to new: Owner) throws {
        for kind in Owner.secretKinds {
            guard let saved = try credentials(for: old, kind: kind), !new.accepts(saved, kind: kind) else { continue }
            try discard(for: new.id, kind: kind)
        }
    }
}

extension Credentials: Redacted {}

/// Hesla v Klíčence tohoto zařízení, na iOS dostupná jen na odemčeném. Mezi zařízeními je přenáší `SyncModel`.
public struct KeychainSecretStore: SecretStore {
    private let service: String
    private let keychain: any KeychainBackend
    let changes = SecretChanges()

    public init(service: String = "cz.elvisek.remoteapps", keychain: any KeychainBackend = SystemKeychain()) {
        self.service = service
        self.keychain = keychain
    }

    private func items(_ kind: SecretKind) -> KeychainItems { KeychainItems(service: "\(service).\(kind.rawValue)", backend: keychain) }

    public func credentials(for id: UUID, kind: SecretKind) throws -> Credentials? {
        try items(kind).item(id.uuidString).map { try JSONDecoder().decode(Credentials.self, from: $0.data) }
    }

    public func save(_ credentials: Credentials, for id: UUID, kind: SecretKind) throws {
        try write(credentials, for: id, kind: kind)
    }

    public func restore(_ credentials: Credentials, for id: UUID, kind: SecretKind) throws {
        try write(credentials, for: id, kind: kind, stamp: .imported)
    }

    private func write(_ credentials: Credentials, for id: UUID, kind: SecretKind, stamp: SyncStamp? = nil) throws {
        try items(kind).write(.init(account: id.uuidString, data: try JSONEncoder().encode(credentials), stamp: stamp))
        changes.report(.changed)
    }

    public func delete(for id: UUID, kind: SecretKind) throws {
        changes.report(.deleting(table(kind).key(id)))
        try items(kind).delete(id.uuidString)
    }

    public func discard(for id: UUID, kind: SecretKind) throws {
        changes.report(.discarding(table(kind).key(id)))
        try items(kind).delete(id.uuidString)
    }

    public func deleteHere(for id: UUID, kind: SecretKind) throws { try items(kind).delete(id.uuidString) }

    func table(_ kind: SecretKind) -> SecretTable<SyncedPassword> {
        SecretTable(prefix: "secret.\(kind.rawValue).", items: items(kind)) { password in
            .init(account: password.id.uuidString, data: try JSONEncoder().encode(Credentials(username: password.username, password: password.password, server: password.server)))
        } decode: { id, item in
            let saved = try JSONDecoder().decode(Credentials.self, from: item.data)
            return SyncedPassword(id: id, username: saved.username, password: saved.password, server: saved.server)
        }
    }
}

// MARK: - Synchronizace

/// Heslo tak, jak je v záznamu na iCloudu.
struct SyncedPassword: StoredItem, Redacted {
    static let currentSchema = 1
    var schema = Self.currentSchema
    /// Připojení, tunel nebo přístupové údaje, ke kterým patří.
    var id: UUID
    var username: String
    var password: String
    var server: String?

    var displayName: String { "" }
    var isWellFormed: Bool { username.isPlain(upTo: 1024) && (server ?? "").isPlain(upTo: 512) && password.utf8.count <= 64 * 1024 }
}

/// Jeden druh tajných položek, jak ho vidí synchronizace: s verzemi, ale bez hlášení změn.
struct SecretTable<Item: StoredItem>: Sendable {
    /// Začátek klíče na iCloudu, za ním je `id`.
    let prefix: String
    let items: KeychainItems
    let encode: @Sendable (Item) throws -> KeychainItems.Item
    let decode: @Sendable (UUID, KeychainItems.Item) throws -> Item

    func key(_ id: UUID) -> String { prefix + id.uuidString }

    /// Všechny položky bez tajného obsahu.
    func versions() throws -> [UUID: KeychainItems.Item] {
        Dictionary(try items.list().compactMap { item in UUID(uuidString: item.account).flatMap { $0.uuidString == item.account ? ($0, item) : nil } }) { $1 }
    }

    func load(_ id: UUID) throws -> Item? { try items.item(id.uuidString).map { try decode(id, $0) } }

    func write(_ item: Item, _ stamp: SyncStamp) throws {
        var item = try encode(item)
        item.stamp = stamp
        try items.write(item)
    }
}

enum SecretChange: Sendable {
    case changed
    /// Klíč položky na iCloudu, kterou uživatel právě maže. Hlásí se předem: kdyby aplikace skončila hned po smazání, vypadala
    /// by položka jako ztracená a z iCloudu by se vrátila. Když se smazat nepodaří, sloučení náhrobek zahodí.
    case deleting(String)
    /// Totéž pro heslo, které jen přestalo platit.
    case discarding(String)
}

/// Hlásí synchronizaci, co uživatel uložil nebo smazal. Společné pro všechny kopie úložiště.
final class SecretChanges: Sendable {
    private let handler = Mutex<(@MainActor @Sendable (SecretChange) -> Void)?>(nil)

    func observe(_ handler: (@MainActor @Sendable (SecretChange) -> Void)?) { self.handler.withLock { $0 = handler } }

    func report(_ change: SecretChange) {
        guard let handler = handler.withLock({ $0 }) else { return }
        // Hned, aby se o smazání vědělo i po pádu aplikace.
        if Thread.isMainThread { MainActor.assumeIsolated { handler(change) } } else { Task { @MainActor in handler(change) } }
    }
}

/// Jen v paměti; pro testy.
public final class InMemorySecretStore: SecretStore {
    private let items = Mutex<[String: Credentials]>([:])

    public init() {}

    private func key(_ id: UUID, _ kind: SecretKind) -> String { "\(id)/\(kind.rawValue)" }

    public func credentials(for id: UUID, kind: SecretKind) -> Credentials? {
        items.withLock { $0[key(id, kind)] }
    }

    public func save(_ credentials: Credentials, for id: UUID, kind: SecretKind) {
        items.withLock { $0[key(id, kind)] = credentials }
    }

    public func delete(for id: UUID, kind: SecretKind) {
        items.withLock { $0[key(id, kind)] = nil }
    }
}
