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
    public var makeBackend: @Sendable (ConnectionProfile) -> any RemoteDesktopBackend
    /// Prodlevy mezi pokusy o obnovení spojení; jejich počet je počet pokusů.
    public var reconnectDelays: [Duration]

    public init(
        secrets: any SecretStore,
        hostKeys: any HostKeyStore,
        deviceKeys: any DeviceKeyStore = InMemoryDeviceKeyStore(),
        importedKeys: any SSHKeyStore = InMemorySSHKeyStore(),
        access: @escaping @MainActor @Sendable (ConnectionProfile) -> ConnectionAccess = { ConnectionAccess($0) },
        makeBackend: (@Sendable (ConnectionProfile) -> any RemoteDesktopBackend)? = nil,
        reconnectDelays: [Duration] = [.seconds(1), .seconds(2), .seconds(4), .seconds(8), .seconds(15), .seconds(15)]
    ) {
        self.secrets = secrets
        self.hostKeys = hostKeys
        self.deviceKeys = deviceKeys
        self.importedKeys = importedKeys
        self.access = access
        self.makeBackend = makeBackend ?? { Self.standardBackend(for: $0, hostKeys: hostKeys) }
        self.reconnectDelays = reconnectDelays
    }

    static func standardBackend(for profile: ConnectionProfile, hostKeys: any HostKeyStore) -> any RemoteDesktopBackend {
        switch profile.kind {
        case .macScreenSharing: return AppleScreenSharingBackend()
        case .windows: return RdpBackend(certificates: hostKeys)
        case .ssh: preconditionFailure("terminál nemá plochu, patří mu TerminalModel")
        }
    }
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
