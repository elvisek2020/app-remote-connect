import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport

/// Přijaté klíče SSH serverů, obdoba `known_hosts`. Klíče nejsou tajné, ale nesmí se tiše změnit:
/// když soubor existuje a nejde přečíst, chová se úložiště, jako by server znalo pod jiným klíčem.
public actor HostKeyFileStore: HostKeyStore {
    private let file: URL
    private var keys: [String: KnownHostKey]
    private var isDamaged: Bool

    public init(file: URL) {
        self.file = file
        if let data = try? Data(contentsOf: file) {
            let decoded = try? JSONDecoder().decode([String: KnownHostKey].self, from: data)
            keys = decoded ?? [:]
            isDamaged = decoded == nil
        } else {
            keys = [:]
            isDamaged = FileManager.default.fileExists(atPath: file.path)
        }
    }

    public static func defaultFile() -> URL {
        URL.applicationSupportDirectory.appending(path: "RemoteApps/known-hosts.json")
    }

    private static func name(_ server: Endpoint) -> String {
        Endpoint(host: server.host.lowercased(), port: server.port).description
    }

    public func knownKey(for server: Endpoint) -> KnownHostKey? {
        if isDamaged {
            return KnownHostKey(algorithm: "?", keyData: Data(), fingerprint: "soubor se známými klíči je poškozený")
        }
        return keys[Self.name(server)]
    }

    public func remember(_ key: KnownHostKey, for server: Endpoint) {
        guard !isDamaged else { return }
        keys[Self.name(server)] = key
        write()
    }

    /// Zapomene klíč serveru. Poškozený soubor odloží stranou a začne s prázdným.
    public func forget(_ server: Endpoint) throws {
        if isDamaged {
            let aside = file.deletingPathExtension().appendingPathExtension("damaged-\(UUID().uuidString).json")
            try FileManager.default.moveItem(at: file, to: aside)
            isDamaged = false
        }
        keys[Self.name(server)] = nil
        write()
    }

    private func write() {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? encoder.encode(keys).write(to: file, options: .atomic)
    }
}
