import AppleScreenSharing
import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import RdpBackend

/// Co relace potřebuje zvenčí. Testy si dosadí vlastní.
public struct SessionServices: Sendable {
    public var secrets: any SecretStore
    public var hostKeys: any HostKeyStore
    public var deviceKeys: any DeviceKeyStore
    public var importedKeys: any SSHKeyStore
    /// Účty a tunel připojení, jak jsou uložené právě teď.
    public var access: @MainActor @Sendable (ConnectionProfile) -> ConnectionAccess
    /// Jestli má uložené připojení volbu Neověřovat server zapnutou právě teď.
    private let skipsServerCheck: @MainActor @Sendable (ConnectionProfile) -> Bool
    public var makeBackend: @Sendable (ConnectionProfile) -> any RemoteDesktopBackend
    /// Prodlevy mezi pokusy o obnovení spojení; jejich počet je počet pokusů.
    public var reconnectDelays: [Duration]
    private(set) var wantsSmallerPicture: @MainActor @Sendable (UUID) -> Bool = { _ in false }
    private(set) var keepSmallerPicture: @MainActor @Sendable (UUID, Bool) -> Void = { _, _ in }
    private(set) var windowsPicture: @MainActor @Sendable () -> WindowsPicture = { .classic }
    private(set) var sharedFolder: @MainActor @Sendable (ConnectionProfile) -> SharedFolder? = { _ in nil }
    private(set) var renewSharedFolder: @MainActor @Sendable (ConnectionProfile, SharedFolder) -> Void = { _, _ in }
    /// Služby rychlého připojení, viz `temporary()`.
    public private(set) var isTemporary = false

    public init(
        secrets: any SecretStore,
        hostKeys: any HostKeyStore,
        deviceKeys: any DeviceKeyStore = InMemoryDeviceKeyStore(),
        importedKeys: any SSHKeyStore = InMemorySSHKeyStore(),
        access: @escaping @MainActor @Sendable (ConnectionProfile) -> ConnectionAccess = { ConnectionAccess($0) },
        skipsServerCheck: @escaping @MainActor @Sendable (ConnectionProfile) -> Bool = { $0.skipsServerCheck },
        makeBackend: (@Sendable (ConnectionProfile) -> any RemoteDesktopBackend)? = nil,
        reconnectDelays: [Duration] = [.seconds(1), .seconds(2), .seconds(4), .seconds(8), .seconds(15), .seconds(15)]
    ) {
        self.secrets = secrets
        self.hostKeys = hostKeys
        self.deviceKeys = deviceKeys
        self.importedKeys = importedKeys
        self.access = access
        self.skipsServerCheck = skipsServerCheck
        self.makeBackend = makeBackend ?? { Self.standardBackend(for: $0, hostKeys: Self.hostKeys(hostKeys, for: $0)) }
        self.reconnectDelays = reconnectDelays
    }

    /// Kde se pamatuje, u kterých připojení má Mac posílat menší obraz. Volba platí jen v zařízení, v připojení není.
    public func choosingPicture(wantsSmaller: @escaping @MainActor @Sendable (UUID) -> Bool, keep: @escaping @MainActor @Sendable (UUID, Bool) -> Void) -> SessionServices {
        var services = self
        (services.wantsSmallerPicture, services.keepSmallerPicture) = (wantsSmaller, keep)
        return services
    }

    /// Jak mají Windows posílat obraz a kterou složku jim připojení ukáže. Obojí platí jen v zařízení a čte se při každém
    /// připojení znovu.
    public func choosingWindows(
        picture: @escaping @MainActor @Sendable () -> WindowsPicture, folder: @escaping @MainActor @Sendable (ConnectionProfile) -> SharedFolder?,
        renew: @escaping @MainActor @Sendable (ConnectionProfile, SharedFolder) -> Void
    ) -> SessionServices {
        var services = self
        (services.windowsPicture, services.sharedFolder, services.renewSharedFolder) = (picture, folder, renew)
        return services
    }

    /// Totéž pro rychlé připojení, které nikde uložené není. Hesla se nečtou ani neukládají a po konci relace nezůstanou ani
    /// v paměti. Server a certifikát se ověřují a pamatují jako jinde.
    public func temporary() -> SessionServices {
        var services = self
        services.secrets = ForgetfulSecretStore()
        services.access = { ConnectionAccess($0) }
        services.wantsSmallerPicture = { _ in false }
        services.keepSmallerPicture = { _, _ in }
        services.sharedFolder = { _ in nil }
        services.isTemporary = true
        return services
    }

    /// Připojení pro nový pokus. Vypnutí volby Neověřovat server platí i pro obnovení relace, která začala s ní. Zapnout ji relaci,
    /// která server ověřovala, nejde.
    @MainActor
    func checked(_ profile: ConnectionProfile) -> ConnectionProfile {
        var profile = profile
        if profile.skipsServerCheck { profile.skipsServerCheck = skipsServerCheck(profile) }
        return profile
    }

    /// Schválené klíče serverů tak, jak je smí vidět tohle připojení. Platí pro každé spojení, které samo otevírá, ne pro tunel.
    func hostKeys(for profile: ConnectionProfile) -> any HostKeyStore { Self.hostKeys(hostKeys, for: profile) }

    /// Přihlásí se k serveru připojení SSH. Terminál i soubory jdou stejnou cestou.
    ///
    /// - Parameter noteKeyFailure: Dostane, proč se klíč nedá použít, ještě než se aplikace zeptá na heslo.
    @MainActor
    func openSSH(
        _ profile: ConnectionProfile, access: ConnectionAccess, key: SessionKey, login: LoginBroker, automatic: Bool,
        noteKeyFailure: (String?) -> Void, isCurrent: @escaping @MainActor @Sendable () -> Bool
    ) async throws(ConnectionFailure) -> SSHConnection {
        if case .blocked(let obstacle) = access.route { throw obstacle.failure }
        let profile = checked(profile)
        let prompts = login.handler(automatic: automatic, profile: profile, access: access, isCurrent: isCurrent)
        var request = SSHLogin(server: profile.endpoint, username: access.account.username)
        let keyFailure = key.add(access.account.method, to: &request, services: self, login: login)
        noteKeyFailure(keyFailure)
        do {
            return try await SSHConnection.establish(request, prompts: prompts, hostKeys: hostKeys(for: profile))
        } catch {
            if login.isCancelled { throw .cancelled }
            let failure = TerminalModel.failure(error, host: profile.host)
            if case .authenticationFailed = failure { throw .authenticationFailed(detail: keyFailure) }
            throw failure
        }
    }

    private static func hostKeys(_ hostKeys: any HostKeyStore, for profile: ConnectionProfile) -> any HostKeyStore {
        profile.skipsServerCheck ? UncheckedHostKeys() : hostKeys
    }

    static func standardBackend(for profile: ConnectionProfile, hostKeys: any HostKeyStore) -> any RemoteDesktopBackend {
        switch profile.kind {
        case .macScreenSharing: return AppleScreenSharingBackend()
        case .windows: return RdpBackend(certificates: hostKeys)
        case .ssh: preconditionFailure("terminál nemá plochu, patří mu TerminalModel")
        case .web: preconditionFailure("odkaz nemá relaci, otevírá ho prohlížeč")
        }
    }
}

/// Připojení, které server neověřuje: o schválených klíčích neví a žádný nepřidá. Ty uložené tak zůstanou, jak byly, a po
/// vypnutí volby platí dál. Na klíč odpoví `LoginBroker`.
private struct UncheckedHostKeys: HostKeyStore {
    func knownKey(for server: Endpoint) -> KnownHostKey? { nil }
    func remember(_ key: KnownHostKey, for server: Endpoint) {}
}

/// Úložiště rychlého připojení: nic si nepamatuje.
private struct ForgetfulSecretStore: SecretStore {
    func credentials(for id: UUID, kind: SecretKind) -> Credentials? { nil }
    func save(_ credentials: Credentials, for id: UUID, kind: SecretKind) {}
    func delete(for id: UUID, kind: SecretKind) {}
}

/// SSH klíč, kterým se relace přihlašuje. Po prvním načtení zůstává v paměti, aby obnovení spojení nezáviselo na Klíčence.
@MainActor
final class SessionKey {
    private var signer: SSHKeySigner?
    private var imported: ImportedSSHKey?

    /// Doplní klíč do přihlášení. Když ho nejde načíst, zbývá heslo.
    /// - Returns: Proč se klíč nedá použít.
    func add(_ method: SSHLoginMethod, to request: inout SSHLogin, services: SessionServices, login: LoginBroker) -> String? {
        switch method {
        case .password: return nil
        case .deviceKey:
            do {
                if signer == nil { signer = try services.deviceKeys.key().signer }
            } catch {
                return "Klíč tohoto zařízení nejde načíst. \(error.localizedDescription)"
            }
            request.signer = signer
        case .importedKey(let id):
            if imported?.info.id != id {
                if imported != nil { login.forgetPassphrase() }
                imported = nil
                do { imported = try services.importedKeys.key(id) } catch { return "Importovaný klíč nejde načíst. \(error.localizedDescription)" }
            }
            guard let imported else { return "Importovaný klíč už v aplikaci není. Jiný vybereš v úpravě připojení." }
            request.privateKey = imported.file
            request.keyName = imported.info.name
            login.savedPassphrase = imported.passphrase
        }
        return nil
    }

    /// Klíč byl smazaný: běžící relace pokračuje, ale znovu se jím nepřihlásí.
    func forgetImported() { imported = nil }

    func reset() { (signer, imported) = (nil, nil) }
}
