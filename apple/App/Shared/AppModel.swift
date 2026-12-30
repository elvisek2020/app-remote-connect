import Foundation
import Observation
import RemoteKit
import SwiftUI

/// Profily, otevřené relace a úložiště společné pro celou aplikaci.
@Observable
final class AppModel {
    let profiles: ProfileStore
    private(set) var sessions: [UUID: any RemoteConnection] = [:]
    /// Relace přes celou obrazovku (iPhone a iPad).
    var presented: Presented?
    var errorMessage: String?
    /// Importované SSH klíče, bez tajných částí.
    private(set) var sshKeys: [SSHKeyInfo] = []

    struct Presented: Identifiable { let id: UUID }

    @ObservationIgnored let secrets: any SecretStore
    @ObservationIgnored private let hostKeys: HostKeyFileStore
    @ObservationIgnored private let deviceKeys = KeychainDeviceKeyStore()
    @ObservationIgnored private let importedKeys = KeychainSSHKeyStore()
    @ObservationIgnored let pasteboard = SystemPasteboard()

    static let demo = ConnectionProfile(
        id: UUID(uuidString: "00000000-0000-0000-0000-00000000DE00")!, kind: .demo, name: "Ukázkový Mac", host: "demo"
    )

    init() {
        profiles = ProfileStore(directory: ProfileStore.defaultDirectory())
        secrets = KeychainSecretStore()
        hostKeys = HostKeyFileStore(file: HostKeyFileStore.defaultFile())
        reloadKeys()
    }

    private func profile(_ id: UUID) -> ConnectionProfile? { id == Self.demo.id ? Self.demo : profiles[id] }

    /// Relace pro profil: běžící, nebo nová.
    func session(for id: UUID) -> (any RemoteConnection)? {
        if let session = sessions[id], session.isBusy || session.profile == profile(id) { return session }
        guard let profile = profile(id) else { return nil }
        if let old = sessions[id] { Task { await old.close() } }
        let services = SessionServices(secrets: secrets, hostKeys: hostKeys, deviceKeys: deviceKeys, importedKeys: importedKeys)
        let session: any RemoteConnection = profile.kind == .ssh
            ? TerminalModel(profile: profile, services: services)
            : SessionModel(profile: profile, services: services, pasteboard: pasteboard)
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
        // Okno s nepřipojenou relací hned přejde na nové údaje.
        if let session = sessions[profile.id], !session.isBusy { _ = self.session(for: profile.id) }
    }

    func delete(_ profile: ConnectionProfile) {
        closeSession(profile.id)
        attempt {
            try secrets.deleteAll(for: profile.id)
            try profiles.delete(profile.id)
        }
    }

    func forgetPasswords(_ profile: ConnectionProfile) {
        sessions[profile.id]?.forgetCredentials()
        attempt { try secrets.deleteAll(for: profile.id) }
    }

    /// Řádek s veřejným klíčem tohoto zařízení pro server.
    func publicKeyLine() -> String? {
        do {
            return try deviceKeys.key().authorizedKeysLine(comment: "RemoteApps-\(Self.deviceName)")
        } catch {
            errorMessage = error.localizedDescription
            return nil
        }
    }

    func importKey(_ key: ImportedSSHKey) throws {
        try importedKeys.add(key)
        reloadKeys()
    }

    /// Smaže klíč ze zařízení. Připojení, která ho používala, se vrátí k heslu.
    func deleteKey(_ key: SSHKeyInfo) throws {
        defer { reloadKeys() }
        try importedKeys.delete(key.id)
        // Otevřený terminál drží klíč v paměti pro obnovení spojení.
        for session in sessions.values where session.profile.importedKey == key.id { (session as? TerminalModel)?.forgetImportedKey() }
        for var profile in profiles(using: key) {
            profile.sshLoginMethod = .password
            try profiles.save(profile)
            if let session = sessions[profile.id], !session.isBusy { _ = self.session(for: profile.id) }
        }
    }

    func profiles(using key: SSHKeyInfo) -> [ConnectionProfile] { profiles.profiles.filter { $0.importedKey == key.id } }

    private func reloadKeys() { attempt { sshKeys = try importedKeys.keys() } }

    private static var deviceName: String {
        #if os(macOS)
        Host.current().localizedName ?? "Mac"
        #else
        UIDevice.current.name
        #endif
    }

    func forgetHostKey(_ profile: ConnectionProfile) {
        guard let server = profile.identityServer else { return }
        Task {
            do { try await hostKeys.forget(server) } catch { errorMessage = error.localizedDescription }
        }
    }

    private func attempt(_ work: () throws -> Void) {
        do { try work() } catch { errorMessage = error.localizedDescription }
    }
}
