import Foundation
import RemoteDesktopCore

/// Uložené připojení. Neobsahuje žádné tajemství: hesla jsou v `SecretStore` pod `id` profilu.
public struct ConnectionProfile: Sendable, Hashable, SSHKeyOwner {
    /// Nejnovější verze souboru, kterou aplikace čte. Novější neotevře ani nepřepíše.
    public static let currentSchema = 2
    /// Největší číslo v `order`; větší by aplikace pro Windows nemusela zapsat přesně.
    static let largestOrder = (1 << 53) - 1

    public enum Kind: String, Codable, Sendable {
        /// Sdílení obrazovky macOS, přihlášení účtem Macu.
        case macScreenSharing
        /// Vzdálená plocha Windows (RDP) s přihlášením NLA.
        case windows
        /// Terminál přes SSH.
        case ssh
    }

    public enum PictureMode: String, Codable, Sendable, CaseIterable {
        /// Skutečné displeje Macu.
        case standard
        /// Video s vysokou snímkovou frekvencí; Mac po dobu relace používá virtuální displej.
        case highPerformance
    }

    /// Starší aplikace odkazům nerozumí a připojila by se bez tunelu, takže takové připojení nesmí otevřít.
    public var schema: Int { login != nil || sshTunnel != nil ? 2 : 1 }
    public var id: UUID
    public var kind: Kind
    public var name: String
    public var host: String
    public var port: UInt16
    public var username: String
    public var pictureMode: PictureMode
    /// Přístupové údaje. Když existují, platí místo účtu, klíče a hesel připojení; jinak se použije vlastní účet a údaj zůstane.
    public var login: UUID?
    /// Tunel, přes který se jde k Macu. Když neexistuje, připojit se nejde.
    public var sshTunnel: UUID?
    public var sharesClipboard: Bool
    /// Plocha Windows v plném rozlišení displeje Retina. Ostřejší, ale přenáší čtyřikrát víc bodů.
    /// Starší soubory tuto volbu nemají.
    public var usesFullResolution: Bool?
    public var usesDeviceKey: Bool?
    public var importedKey: UUID?
    /// Složka v seznamu. Když neexistuje, je připojení bez složky, ale údaj zůstane.
    public var folder: UUID?
    /// Ruční pořadí mezi připojeními ve stejné složce; počítá ho `ConnectionTree`.
    public var order: Int?
    public var isFavorite = false
    /// Volba klávesnice, kterou zná jen aplikace pro Windows; tady se jen zachovává.
    public private(set) var windowsKeyboard: String?

    public init(
        id: UUID = UUID(),
        kind: Kind = .macScreenSharing,
        name: String = "",
        host: String = "",
        port: UInt16? = nil,
        username: String = "",
        pictureMode: PictureMode = .standard,
        login: UUID? = nil,
        sshTunnel: UUID? = nil,
        sharesClipboard: Bool = true,
        folder: UUID? = nil
    ) {
        self.id = id
        self.kind = kind
        self.name = name
        self.host = host
        self.port = port ?? kind.defaultPort
        self.username = username
        self.pictureMode = pictureMode
        self.login = login
        self.sshTunnel = sshTunnel
        self.sharesClipboard = sharesClipboard
        self.folder = folder
    }

    public var displayName: String { name.isEmpty ? host : name }

    public var endpoint: Endpoint { Endpoint(host: host, port: port) }

    public var isComplete: Bool { !host.isEmpty && port != 0 && (kind != .ssh || !username.isEmpty || login != nil) }

    /// Odstraní mezery, které se do polí dostanou při kopírování.
    public func trimmed() -> ConnectionProfile {
        var copy = self
        (copy.name, copy.host, copy.username) = (name.trimmed, host.trimmed, username.trimmed)
        return copy
    }

    /// Server, kterému patří vlastní heslo daného druhu. Stejně ho zapisuje aplikace pro Windows, včetně závorek kolem IPv6.
    public func server(for secret: SecretKind) -> String? {
        switch secret {
        case .screenSharing: endpoint.description.lowercased()
        case .ssh: kind == .ssh ? endpoint.description.lowercased() : nil
        case .login: nil
        }
    }

    /// Připojuje se stejně, liší se nanejvýš název a zařazení v seznamu. Jestli se nezměnily i přístupové údaje a tunel,
    /// řekne `ConnectionAccess`.
    public func connects(like other: ConnectionProfile) -> Bool {
        var copy = self
        (copy.name, copy.folder, copy.order, copy.isFavorite) = (other.name, other.folder, other.order, other.isFavorite)
        return copy == other
    }

    /// Úpravy z editoru, přenesené na verzi, kterou mezitím uložilo jiné zařízení. Co uživatel nezměnil, to se nevrací.
    ///
    /// - Parameter original: Podoba, ze které editor vyšel.
    public func rebased(from original: ConnectionProfile, onto current: ConnectionProfile) -> ConnectionProfile {
        let original = original.trimmed()
        var result = current
        func take<Value: Equatable>(_ field: WritableKeyPath<ConnectionProfile, Value>) {
            if self[keyPath: field] != original[keyPath: field] { result[keyPath: field] = self[keyPath: field] }
        }
        take(\.name)
        take(\.pictureMode)
        take(\.sshTunnel)
        take(\.sharesClipboard)
        take(\.usesFullResolution)
        take(\.sshLoginMethod)
        take(\.order)
        take(\.folder)
        take(\.isFavorite)
        // Účet a údaje patří k sobě: vlastní účet z jednoho zařízení s údaji z druhého by se přihlásil jako někdo jiný.
        if login != original.login || username != original.username { (result.login, result.username) = (login, username) }
        if login != original.login { result.sshLoginMethod = sshLoginMethod }
        // Adresa z jednoho zařízení a port z druhého by dohromady mířily jinam, než kdokoli chtěl.
        if host != original.host || port != original.port { (result.host, result.port) = (host, port) }
        // Společné heslo nepatří jednomu serveru. Adresa z jednoho zařízení a údaje z druhého by ho poslaly tam, kam ho nikdo
        // nepřiřadil, takže zůstane jen jméno a na heslo se aplikace zeptá.
        if result.login != nil, !result.sharesLogin(with: self), !result.sharesLogin(with: current) { result.login = nil }
        if result.sshTunnel != nil { result.pictureMode = .standard }
        return result
    }

    /// Vede na stejný server stejnou cestou.
    func leads(like other: ConnectionProfile) -> Bool {
        kind == other.kind && endpoint.description.lowercased() == other.endpoint.description.lowercased() && sshTunnel == other.sshTunnel
    }

    /// Posílá stejné přístupové údaje stejnému serveru a stejnou cestou.
    func sharesLogin(with other: ConnectionProfile) -> Bool { login == other.login && leads(like: other) }

    /// Volby relace. K Macu se připojujeme výhradně přihlášením, při kterém se Mac prokáže (SRP,
    /// typ 36), a jen šifrovaně. Knihovna má obojí ve výchozím stavu vypnuté, proto to nastavuje
    /// jediné místo a hlídá ho test.
    ///
    /// - Parameter display: Plocha, jakou mají vytvořit Windows. Mac ukazuje své displeje.
    public func sessionOptions(display: VirtualDisplayRequest? = nil) -> SessionOptions {
        SessionOptions(
            mode: .require(kind == .macScreenSharing && pictureMode == .highPerformance && sshTunnel == nil ? .highPerformance : .standard),
            displays: kind == .windows ? display.map { .virtual([$0]) } ?? .physical(.all) : .physical(.all),
            quality: .adaptive,
            controlMode: .control,
            wantsAudio: false,
            wantsClipboard: sharesClipboard,
            clientName: "RemoteApps",
            requiresServerAuthentication: true,
            requiresEncryption: true
        )
    }
}

extension ConnectionProfile: StoredItem {
    public var isWellFormed: Bool {
        name.isPlain(upTo: 500) && (windowsKeyboard ?? "").isPlain(upTo: 64) && host.isPlain(upTo: 255) && username.isPlain(upTo: 256)
            && Self.isOrder(order)
    }

    static func isOrder(_ order: Int?) -> Bool { order.map { (0...largestOrder).contains($0) } ?? true }

    /// Ruční pořadí ze souboru. Nesmyslná hodnota znamená, že položka žádné nemá; kvůli ní nemá cenu nic odmítat.
    static func order<Key>(_ fields: KeyedDecodingContainer<Key>, _ key: Key) -> Int? {
        (try? fields.decode(Int.self, forKey: key)).flatMap { isOrder($0) ? $0 : nil }
    }
}

extension ConnectionProfile: Codable {
    private enum Key: String, CodingKey {
        case schema, id, kind, name, host, port, username, pictureMode, login, sshTunnel, sharesClipboard, usesFullResolution, usesDeviceKey,
             importedKey, folder, order, favorite, windowsKeyboard
        /// Tunel ve starších souborech, viz `OldTunnel`.
        case tunnel
    }

    public init(from decoder: any Decoder) throws {
        let fields = try decoder.container(keyedBy: Key.self)
        id = try fields.decode(UUID.self, forKey: .id)
        kind = try fields.decode(Kind.self, forKey: .kind)
        name = try fields.decode(String.self, forKey: .name)
        host = try fields.decode(String.self, forKey: .host)
        port = try fields.decode(UInt16.self, forKey: .port)
        username = try fields.decode(String.self, forKey: .username)
        pictureMode = try fields.decode(PictureMode.self, forKey: .pictureMode)
        login = try fields.decodeIfPresent(UUID.self, forKey: .login)
        sshTunnel = try fields.decodeIfPresent(UUID.self, forKey: .sshTunnel)
        sharesClipboard = try fields.decode(Bool.self, forKey: .sharesClipboard)
        usesFullResolution = try fields.decodeIfPresent(Bool.self, forKey: .usesFullResolution)
        usesDeviceKey = try fields.decodeIfPresent(Bool.self, forKey: .usesDeviceKey)
        importedKey = try fields.decodeIfPresent(UUID.self, forKey: .importedKey)
        folder = try fields.decodeIfPresent(UUID.self, forKey: .folder)
        order = Self.order(fields, .order)
        isFavorite = (try? fields.decodeIfPresent(Bool.self, forKey: .favorite)) == true
        windowsKeyboard = try fields.decodeIfPresent(String.self, forKey: .windowsKeyboard)
        // Odkaz musí být vidět hned, i když tunel zatím nikdo nezaložil. Bez něj by se připojení tvářilo jako přímé.
        if let old = try fields.decodeIfPresent(OldTunnel.self, forKey: .tunnel), kind == .macScreenSharing, sshTunnel == nil {
            sshTunnel = old.saved(for: host).id
        }
    }

    public func encode(to encoder: any Encoder) throws {
        var fields = encoder.container(keyedBy: Key.self)
        try fields.encode(schema, forKey: .schema)
        try fields.encode(id, forKey: .id)
        try fields.encode(kind, forKey: .kind)
        try fields.encode(name, forKey: .name)
        try fields.encode(host, forKey: .host)
        try fields.encode(port, forKey: .port)
        try fields.encode(username, forKey: .username)
        try fields.encode(pictureMode, forKey: .pictureMode)
        try fields.encodeIfPresent(login, forKey: .login)
        try fields.encodeIfPresent(sshTunnel, forKey: .sshTunnel)
        try fields.encode(sharesClipboard, forKey: .sharesClipboard)
        try fields.encodeIfPresent(usesFullResolution, forKey: .usesFullResolution)
        try fields.encodeIfPresent(usesDeviceKey, forKey: .usesDeviceKey)
        try fields.encodeIfPresent(importedKey, forKey: .importedKey)
        try fields.encodeIfPresent(folder, forKey: .folder)
        try fields.encodeIfPresent(order, forKey: .order)
        if isFavorite { try fields.encode(true, forKey: .favorite) }
        try fields.encodeIfPresent(windowsKeyboard, forKey: .windowsKeyboard)
    }
}

extension ConnectionProfile.Kind {
    public var defaultPort: UInt16 {
        switch self {
        case .macScreenSharing: 5900
        case .windows: 3389
        case .ssh: 22
        }
    }
}
