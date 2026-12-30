import AppleScreenSharing
import Foundation
import RemoteDesktopCore
import RemoteDesktopSimulated
import RemoteDesktopTransport

/// Co relace potřebuje zvenčí. Testy si dosadí vlastní.
public struct SessionServices: Sendable {
    public var secrets: any SecretStore
    public var hostKeys: any HostKeyStore
    public var makeBackend: @Sendable (ConnectionProfile) -> any RemoteDesktopBackend
    /// Prodlevy mezi pokusy o obnovení spojení; jejich počet je počet pokusů.
    public var reconnectDelays: [Duration]

    public init(
        secrets: any SecretStore,
        hostKeys: any HostKeyStore,
        makeBackend: @escaping @Sendable (ConnectionProfile) -> any RemoteDesktopBackend = Self.standardBackend,
        reconnectDelays: [Duration] = [.seconds(1), .seconds(2), .seconds(4), .seconds(8), .seconds(15), .seconds(15)]
    ) {
        self.secrets = secrets
        self.hostKeys = hostKeys
        self.makeBackend = makeBackend
        self.reconnectDelays = reconnectDelays
    }

    @Sendable public static func standardBackend(for profile: ConnectionProfile) -> any RemoteDesktopBackend {
        switch profile.kind {
        case .macScreenSharing: return AppleScreenSharingBackend()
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
