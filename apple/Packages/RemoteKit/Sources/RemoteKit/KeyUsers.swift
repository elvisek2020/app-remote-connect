import Foundation

/// Připojení, přístupové údaje a tunely, které používají jeden SSH klíč.
public struct KeyUsers: Sendable, Equatable {
    public var profiles: [ConnectionProfile] = []
    public var logins: [AccessLogin] = []
    public var tunnels: [SavedTunnel] = []

    public init() {}

    init(profiles: [ConnectionProfile], logins: [AccessLogin], tunnels: [SavedTunnel]) {
        (self.profiles, self.logins, self.tunnels) = (profiles, logins, tunnels)
    }

    init(of key: UUID, profiles: [ConnectionProfile], logins: [AccessLogin], tunnels: [SavedTunnel]) {
        self.init(
            profiles: profiles.filter { $0.importedKey == key }, logins: logins.filter { $0.importedKey == key },
            tunnels: tunnels.filter { $0.importedKey == key }
        )
    }

    public var isEmpty: Bool { profiles.isEmpty && logins.isEmpty && tunnels.isEmpty }
    /// U údajů a tunelů i to, co jsou zač: může za nimi být víc připojení.
    public var names: [String] { profiles.map(\.displayName) + logins.map { "údaje \($0.name)" } + tunnels.map { "tunel \($0.name)" } }
}
