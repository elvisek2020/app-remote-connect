import Foundation
import Observation
import RemoteKit

/// Profily, otevřené relace a úložiště společné pro celou aplikaci.
@Observable
final class AppModel {
    let profiles: ProfileStore
    private(set) var sessions: [UUID: SessionModel] = [:]
    /// Relace přes celou obrazovku (iPhone a iPad).
    var presented: SessionModel?
    var errorMessage: String?

    @ObservationIgnored let secrets: any SecretStore
    @ObservationIgnored private let hostKeys: HostKeyFileStore
    @ObservationIgnored private let pasteboard = SystemPasteboard()

    static let demo = ConnectionProfile(
        id: UUID(uuidString: "00000000-0000-0000-0000-00000000DE00")!, kind: .demo, name: "Ukázkový Mac", host: "demo"
    )

    init() {
        profiles = ProfileStore(directory: ProfileStore.defaultDirectory())
        secrets = KeychainSecretStore()
        hostKeys = HostKeyFileStore(file: HostKeyFileStore.defaultFile())
    }

    private func profile(_ id: UUID) -> ConnectionProfile? { id == Self.demo.id ? Self.demo : profiles[id] }

    /// Relace pro profil: běžící, nebo nová.
    func session(for id: UUID) -> SessionModel? {
        if let session = sessions[id], session.isBusy || session.profile == profile(id) { return session }
        guard let profile = profile(id) else { return nil }
        let session = SessionModel(
            profile: profile, services: SessionServices(secrets: secrets, hostKeys: hostKeys), pasteboard: pasteboard
        )
        sessions[id] = session
        return session
    }

    func closeSession(_ id: UUID) {
        guard let session = sessions.removeValue(forKey: id) else { return }
        if presented?.id == id { presented = nil }
        Task { await session.close() }
    }

    func isConnected(_ id: UUID) -> Bool { sessions[id]?.isBusy ?? false }

    func save(_ profile: ConnectionProfile) {
        attempt {
            if let old = profiles[profile.id] {
                for kind in profile.invalidatedSecrets(comparedTo: old) { try secrets.delete(for: profile.id, kind: kind) }
            }
            try profiles.save(profile)
        }
    }

    func delete(_ profile: ConnectionProfile) {
        closeSession(profile.id)
        attempt {
            try secrets.deleteAll(for: profile.id)
            try profiles.delete(profile.id)
        }
    }

    func forgetPasswords(_ profile: ConnectionProfile) {
        attempt { try secrets.deleteAll(for: profile.id) }
    }

    func forgetHostKey(_ profile: ConnectionProfile) {
        guard let server = profile.tunnelRoute?.server else { return }
        Task { await hostKeys.forget(server) }
    }

    private func attempt(_ work: () throws -> Void) {
        do { try work() } catch { errorMessage = error.localizedDescription }
    }
}
