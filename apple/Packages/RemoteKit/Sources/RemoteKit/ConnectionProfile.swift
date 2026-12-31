import Foundation
import RemoteDesktopCore

/// Uložené připojení. Neobsahuje žádné tajemství: hesla jsou v `SecretStore` pod `id` profilu.
public struct ConnectionProfile: Codable, Sendable, Hashable, Identifiable {
    /// Verze formátu souboru. Novější formát aplikace neotevře ani nepřepíše.
    public static let currentSchema = 1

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

    public struct Tunnel: Codable, Sendable, Hashable {
        /// Prázdné znamená, že SSH běží přímo na cílovém počítači.
        public var host: String
        public var port: UInt16
        public var username: String

        public init(host: String = "", port: UInt16 = 22, username: String = "") {
            self.host = host
            self.port = port
            self.username = username
        }
    }

    public var schema = Self.currentSchema
    public var id: UUID
    public var kind: Kind
    public var name: String
    public var host: String
    public var port: UInt16
    public var username: String
    public var pictureMode: PictureMode
    public var tunnel: Tunnel?
    public var sharesClipboard: Bool
    /// Plocha Windows v plném rozlišení displeje Retina. Ostřejší, ale přenáší čtyřikrát víc bodů.
    /// Starší soubory tuto volbu nemají.
    public var usesFullResolution: Bool?
    /// Přihlašovat se k SSH klíčem tohoto zařízení. Heslo zůstává jako záloha.
    public var usesDeviceKey: Bool?
    /// Importovaný klíč, kterým se k SSH přihlašovat. Heslo zůstává jako záloha.
    public var importedKey: UUID?
    /// Složka v seznamu. Když neexistuje, je připojení bez složky, ale údaj zůstane.
    public var folder: UUID?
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
        tunnel: Tunnel? = nil,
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
        self.tunnel = tunnel
        self.sharesClipboard = sharesClipboard
        self.folder = folder
    }

    public enum SSHLoginMethod: Hashable, Sendable {
        case password
        case deviceKey
        case importedKey(UUID)
    }

    /// Čím se k SSH serveru přihlašovat jako první.
    public var sshLoginMethod: SSHLoginMethod {
        get { importedKey.map { .importedKey($0) } ?? (usesDeviceKey == true ? .deviceKey : .password) }
        set {
            usesDeviceKey = newValue == .deviceKey ? true : nil
            importedKey = if case .importedKey(let id) = newValue { id } else { nil }
        }
    }

    public var displayName: String { name.isEmpty ? host : name }

    public var endpoint: Endpoint { Endpoint(host: host, port: port) }

    /// SSH server, přes který se jde na cíl, a jak cíl vidí ten server.
    public var tunnelRoute: (server: Endpoint, hostFromServer: String)? {
        guard let tunnel, kind == .macScreenSharing else { return nil }
        if tunnel.host.isEmpty || tunnel.host == host {
            return (Endpoint(host: host, port: tunnel.port), "127.0.0.1")
        }
        return (Endpoint(host: tunnel.host, port: tunnel.port), host)
    }

    public var isComplete: Bool {
        guard !host.isEmpty, port != 0 else { return false }
        if kind == .ssh { return !username.isEmpty }
        if kind == .macScreenSharing, let tunnel { return !tunnel.username.isEmpty && tunnel.port != 0 }
        return true
    }

    /// Odstraní mezery, které se do polí dostanou při kopírování.
    public func trimmed() -> ConnectionProfile {
        func clean(_ text: String) -> String { text.trimmingCharacters(in: .whitespacesAndNewlines) }
        var copy = self
        copy.name = clean(name)
        copy.host = clean(host)
        copy.username = clean(username)
        if let tunnel {
            copy.tunnel = Tunnel(host: clean(tunnel.host), port: tunnel.port, username: clean(tunnel.username))
        }
        return copy
    }

    /// Server, kterému patří heslo daného druhu. Stejně ho zapisuje aplikace pro Windows, včetně závorek kolem IPv6.
    public func server(for secret: SecretKind) -> String? {
        switch secret {
        case .screenSharing: endpoint.description.lowercased()
        case .ssh: (kind == .ssh ? endpoint : tunnelRoute?.server)?.description.lowercased()
        }
    }

    /// Účet, kterému patří heslo daného druhu. Prázdný znamená, že se na něj zeptá až přihlášení.
    func username(for kind: SecretKind) -> String {
        kind == .ssh && self.kind != .ssh ? tunnel?.username ?? "" : username
    }

    /// SSH server, jehož klíč si pro tento profil pamatujeme, nebo počítač s certifikátem RDP.
    public var identityServer: Endpoint? {
        switch kind {
        case .windows, .ssh: endpoint
        case .macScreenSharing: tunnelRoute?.server
        }
    }

    /// Která uložená hesla po úpravě profilu přestala platit. Heslo se nesmí samo poslat jinému
    /// počítači nebo účtu, než pro který ho uživatel zadal.
    public func invalidatedSecrets(comparedTo old: ConnectionProfile) -> [SecretKind] {
        SecretKind.allCases.filter { server(for: $0) != old.server(for: $0) || username(for: $0) != old.username(for: $0) }
    }

    /// Připojuje se stejně, liší se nanejvýš název a složka.
    public func connects(like other: ConnectionProfile) -> Bool {
        var copy = self
        copy.name = other.name
        copy.folder = other.folder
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
        take(\.username)
        take(\.pictureMode)
        take(\.tunnel)
        take(\.sharesClipboard)
        take(\.usesFullResolution)
        take(\.sshLoginMethod)
        take(\.folder)
        // Adresa z jednoho zařízení a port z druhého by dohromady mířily jinam, než kdokoli chtěl.
        if host != original.host || port != original.port { (result.host, result.port) = (host, port) }
        if result.tunnel != nil { result.pictureMode = .standard }
        return result
    }

    /// Volby relace. K Macu se připojujeme výhradně přihlášením, při kterém se Mac prokáže (SRP,
    /// typ 36), a jen šifrovaně. Knihovna má obojí ve výchozím stavu vypnuté, proto to nastavuje
    /// jediné místo a hlídá ho test.
    ///
    /// - Parameter display: Plocha, jakou mají vytvořit Windows. Mac ukazuje své displeje.
    public func sessionOptions(display: VirtualDisplayRequest? = nil) -> SessionOptions {
        SessionOptions(
            mode: .require(kind == .macScreenSharing && pictureMode == .highPerformance ? .highPerformance : .standard),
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
    var isWellFormed: Bool {
        name.isPlain(upTo: 500) && (windowsKeyboard ?? "").isPlain(upTo: 64)
            && [host, tunnel?.host ?? ""].allSatisfy { $0.isPlain(upTo: 255) }
            && [username, tunnel?.username ?? ""].allSatisfy { $0.isPlain(upTo: 256) }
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
