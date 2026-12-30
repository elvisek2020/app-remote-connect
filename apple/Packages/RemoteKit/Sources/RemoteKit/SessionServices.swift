import AppleScreenSharing
import Foundation
import RemoteDesktopCore
import RemoteDesktopSimulated
import RemoteDesktopTransport
import RdpBackend

/// Co relace potřebuje zvenčí. Testy si dosadí vlastní.
public struct SessionServices: Sendable {
    public var secrets: any SecretStore
    public var hostKeys: any HostKeyStore
    public var deviceKeys: any DeviceKeyStore
    public var importedKeys: any SSHKeyStore
    public var makeBackend: @Sendable (ConnectionProfile) -> any RemoteDesktopBackend
    /// Prodlevy mezi pokusy o obnovení spojení; jejich počet je počet pokusů.
    public var reconnectDelays: [Duration]

    public init(
        secrets: any SecretStore,
        hostKeys: any HostKeyStore,
        deviceKeys: any DeviceKeyStore = InMemoryDeviceKeyStore(),
        importedKeys: any SSHKeyStore = InMemorySSHKeyStore(),
        makeBackend: (@Sendable (ConnectionProfile) -> any RemoteDesktopBackend)? = nil,
        reconnectDelays: [Duration] = [.seconds(1), .seconds(2), .seconds(4), .seconds(8), .seconds(15), .seconds(15)]
    ) {
        self.secrets = secrets
        self.hostKeys = hostKeys
        self.deviceKeys = deviceKeys
        self.importedKeys = importedKeys
        self.makeBackend = makeBackend ?? { Self.standardBackend(for: $0, hostKeys: hostKeys) }
        self.reconnectDelays = reconnectDelays
    }

    static func standardBackend(for profile: ConnectionProfile, hostKeys: any HostKeyStore) -> any RemoteDesktopBackend {
        switch profile.kind {
        case .macScreenSharing: return AppleScreenSharingBackend()
        case .windows: return RdpBackend(certificates: hostKeys)
        case .ssh: preconditionFailure("terminál nemá plochu, patří mu TerminalModel")
        case .demo:
            var scenario = SimulationScenario.twoDisplays
            scenario.remoteName = "Ukázkový Mac"
            scenario.account = nil
            scenario.playsTone = false
            scenario.provesServerIdentity = true
            return SimulatedBackend(scenario: scenario)
        }
    }
}
