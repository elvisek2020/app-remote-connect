import Foundation
import RemoteDesktopCore

/// Kudy se připojení připojuje a čím se přihlašuje, složené z něj, z přístupových údajů a z tunelu. Skládá se znovu před každým
/// pokusem, takže platí, co je zrovna uložené.
public struct ConnectionAccess: Sendable, Hashable {
    /// Kde je uložené heslo a čemu patří.
    struct SecretPlace: Sendable, Hashable {
        var owner: UUID
        var kind: SecretKind
        var server: String
    }

    public struct Account: Sendable, Hashable {
        /// Prázdný znamená, že se na něj zeptá až přihlášení.
        public var username: String
        /// Platí jen pro SSH.
        public var method: SSHLoginMethod
        /// Přístupové údaje, ze kterých účet je. Nil jsou vlastní údaje připojení nebo tunelu.
        public var login: UUID?
        var secret: SecretPlace
        /// Kde heslo tunelu nechala starší verze, dokud se nepřesune.
        var older: SecretPlace?

        func accepts(_ credentials: Credentials) -> Bool {
            credentials.server == secret.server && (username.isEmpty || username == credentials.username)
        }
    }

    public struct Tunnel: Sendable, Hashable {
        public var id: UUID
        public var server: Endpoint
        /// Cíl, jak ho vidí SSH server.
        public var hostFromServer: String
        public var account: Account
    }

    /// Proč se připojit nejde. Obejít tunel, který si uživatel zvolil, aplikace nesmí.
    public enum Obstacle: Sendable, Hashable {
        /// Vybraný tunel tu není.
        case missingTunnel
        /// Tunel nemá účet: přístupové údaje, které používal, tu nejsou.
        case tunnelWithoutAccount
        /// Tunel umí jen připojení k Macu.
        case unsupportedTunnel
        /// Odkaz otevírá prohlížeč, relaci nemá.
        case webLink
    }

    public enum Route: Sendable, Hashable {
        case direct
        case tunnel(Tunnel)
        case blocked(Obstacle)
    }

    /// Účet na cílovém počítači nebo serveru.
    public var account: Account
    public var route: Route
    private let endpoint: Endpoint
    private let kind: ConnectionProfile.Kind

    /// - Parameters: Přístupové údaje a tunely, které v zařízení jsou.
    public init(_ profile: ConnectionProfile, logins: (UUID) -> AccessLogin? = { _ in nil }, tunnels: (UUID) -> SavedTunnel? = { _ in nil }) {
        /// Existující přístupové údaje platí celé. Vlastní heslo se místo nich nezkouší.
        func account(_ login: UUID?, _ username: String, _ method: SSHLoginMethod, _ secret: SecretPlace) -> Account {
            guard let login = login.flatMap(logins) else { return Account(username: username, method: method, secret: secret) }
            return Account(username: login.username, method: login.sshLoginMethod, login: login.id, secret: SecretPlace(owner: login.id, kind: .login, server: ""))
        }
        (endpoint, kind) = (profile.endpoint, profile.kind)
        let isSSH = profile.kind == .ssh
        self.account = account(
            profile.login, profile.username, profile.sshLoginMethod,
            SecretPlace(owner: profile.id, kind: isSSH ? .ssh : .screenSharing, server: profile.endpoint.description.lowercased())
        )
        if !isSSH { self.account.method = .password }

        guard profile.kind != .web else {
            route = .blocked(.webLink)
            return
        }
        guard let id = profile.sshTunnel else {
            route = .direct
            return
        }
        guard profile.kind == .macScreenSharing else {
            route = .blocked(.unsupportedTunnel)
            return
        }
        guard let tunnel = tunnels(id) else {
            route = .blocked(.missingTunnel)
            return
        }
        var user = account(tunnel.login, tunnel.username, tunnel.sshLoginMethod, SecretPlace(owner: id, kind: .ssh, server: tunnel.server))
        guard !user.username.isEmpty else {
            route = .blocked(.tunnelWithoutAccount)
            return
        }
        if user.login == nil { user.older = SecretPlace(owner: profile.id, kind: .ssh, server: tunnel.server) }
        // Tunel vede na počítač, na kterém sám běží.
        let isSame = tunnel.host.lowercased() == profile.host.lowercased()
        route = .tunnel(Tunnel(id: id, server: tunnel.endpoint, hostFromServer: isSame ? "127.0.0.1" : profile.host, account: user))
    }

    public var tunnel: Tunnel? { if case .tunnel(let tunnel) = route { tunnel } else { nil } }

    /// SSH server, jehož klíč si aplikace pro tohle připojení pamatuje, nebo počítač s certifikátem RDP.
    public var identityServer: Endpoint? {
        switch kind {
        case .macScreenSharing: tunnel?.server
        case .windows, .ssh: endpoint
        case .web: nil
        }
    }

    /// Účet, na jehož heslo se přihlášení ptá.
    public func account(for context: PromptContext) -> Account { context.isSSH && kind != .ssh ? tunnel?.account ?? account : account }
}

extension ConnectionAccess.Obstacle {
    var failure: ConnectionFailure { .tunnelFailed(detail: text) }

    /// Co s tím má uživatel udělat.
    var text: String {
        switch self {
        case .missingTunnel: "Tunel, který připojení používá, v tomhle zařízení není. V úpravě připojení vyber jiný. Bez tunelu se aplikace sama nepřipojí."
        case .tunnelWithoutAccount: "Tunel nemá uživatele, protože jeho přístupové údaje v tomhle zařízení nejsou. Doplň ho ve správě SSH tunelů."
        case .unsupportedTunnel: "Přes SSH tunel se jde připojit jen k Macu."
        case .webLink: "Webový odkaz se otevírá v prohlížeči."
        }
    }

    /// Tunel, který chybí, se opakováním neobjeví.
    static func isBehind(_ failure: ConnectionFailure) -> Bool { [missingTunnel, tunnelWithoutAccount, unsupportedTunnel, webLink].contains { $0.failure == failure } }
}
