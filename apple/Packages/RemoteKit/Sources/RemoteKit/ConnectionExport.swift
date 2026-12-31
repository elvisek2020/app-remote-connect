import Foundation

/// Hesla a klíče v podobě, v jaké jsou v exportu.
struct ArchivedCredentials: Codable, Redacted {
    var profile: UUID
    var kind: String
    var username: String
    var password: String
    var server: String
}

struct ArchivedKey: Codable, Redacted {
    var id: UUID
    var name: String
    var algorithm: String
    var publicKey: Data
    var asksForPassphrase: Bool
    var file: Data
    var passphrase: String?
}

/// Připravený obsah exportu: všechna připojení a složky a podle přání i hesla a importované SSH klíče. Klíč zařízení,
/// schválené klíče serverů a certifikáty v něm nejsou nikdy.
public struct ConnectionExport: Sendable, Redacted {
    private struct Content: Encodable {
        var schema = 1
        var folders: [ConnectionFolder]
        var profiles: [ConnectionProfile]
        var credentials: [ArchivedCredentials]
        var keys: [ArchivedKey]
    }

    private var content: Content
    /// Co se do exportu nedostalo a proč, pro uživatele.
    public private(set) var missing: [String]

    public var profileCount: Int { content.profiles.count }
    public var passwordCount: Int { content.credentials.count }
    public var keyCount: Int { content.keys.count }

    /// - Parameter includesSecrets: Bez nich v souboru nejsou hesla ani SSH klíče.
    /// - Throws: `ArchiveError.tooMany`, když je položek víc, než kolik jich import přijme. Takovou zálohu by nešlo obnovit.
    @MainActor
    public init(profiles: ProfileStore, folders: FolderStore, secrets: any SecretStore, keys: any SSHKeyStore, includesSecrets: Bool) throws(ArchiveError) {
        func check(_ count: Int, _ most: Int, _ what: String) throws(ArchiveError) {
            if count > most { throw .tooMany(what: what, most: most) }
        }
        try check(profiles.profiles.count, ConnectionImport.mostItems, "připojení")
        try check(folders.folders.count, ConnectionImport.mostItems, "složek")
        content = Content(folders: folders.folders, profiles: profiles.profiles, credentials: [], keys: [])
        missing = folders.unreadableFiles + profiles.unreadableFiles
        guard includesSecrets else { return }
        var infos: [SSHKeyInfo] = []
        do { infos = try keys.keys() } catch { missing.append("SSH klíče: \(Self.reason(error))") }
        try check(infos.count, ConnectionImport.mostKeys, "SSH klíčů")
        for profile in profiles.profiles {
            for kind in SecretKind.allCases {
                do {
                    // Heslo k jinému serveru nebo účtu by import stejně odmítl.
                    guard let saved = try secrets.credentials(for: profile, kind: kind), let server = saved.server else { continue }
                    content.credentials.append(.init(profile: profile.id, kind: kind.rawValue, username: saved.username, password: saved.password, server: server))
                } catch {
                    missing.append("Heslo k \(profile.displayName): \(Self.reason(error))")
                }
            }
        }
        for info in infos {
            do {
                guard let key = try keys.key(info.id) else { continue }
                content.keys.append(.init(
                    id: info.id, name: info.name, algorithm: info.algorithm, publicKey: info.publicKey,
                    asksForPassphrase: info.asksForPassphrase, file: key.file, passphrase: key.passphrase
                ))
            } catch {
                missing.append("Klíč \(info.name): \(Self.reason(error))")
            }
        }
    }

    /// Obsah souboru `.remoteapps`. Trvá znatelnou chvíli a běží mimo hlavní vlákno.
    @concurrent
    public func encrypted(password: String) async throws(ArchiveError) -> Data {
        guard var data = try? JSONEncoder().encode(content) else { throw .unreadable }
        defer { data.resetBytes(in: 0..<data.count) }
        return try await ArchiveFile.encrypt(data, password: password)
    }

    /// Chyba dekódování by mohla nést kus obsahu.
    static func reason(_ error: any Error) -> String { error is DecodingError ? "uložený údaj je poškozený" : error.localizedDescription }
}

extension ConnectionProfile {
    /// Jestli uložené heslo patří serveru a účtu tohoto připojení. Jinému se nesmí poslat.
    func accepts(_ credentials: Credentials, kind: SecretKind) -> Bool {
        // Terminál žádné heslo k ploše nemá.
        guard kind == .ssh || self.kind != .ssh, let server = server(for: kind), credentials.server == server else { return false }
        let expected = username(for: kind)
        return expected.isEmpty || expected == credentials.username
    }
}
