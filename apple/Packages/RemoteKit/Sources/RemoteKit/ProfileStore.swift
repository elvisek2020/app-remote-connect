import Foundation
import Observation

public enum ProfileStoreError: Error, Equatable {
    /// Soubor zapsala novější verze aplikace.
    case newerSchema(Int)
}

/// Profily na disku, jeden soubor JSON na profil. Poškozený nebo novější soubor zůstane beze změny
/// a ostatní se načtou.
@MainActor
@Observable
public final class ProfileStore {
    public private(set) var profiles: [ConnectionProfile] = []
    /// Názvy souborů, které se nepodařilo přečíst.
    public private(set) var unreadableFiles: [String] = []

    private let directory: URL

    public init(directory: URL) {
        self.directory = directory
        reload()
    }

    public static func defaultDirectory() -> URL {
        URL.applicationSupportDirectory.appending(path: "RemoteApps/Profiles", directoryHint: .isDirectory)
    }

    public subscript(id: UUID) -> ConnectionProfile? { profiles.first { $0.id == id } }

    public func reload() {
        var loaded: [ConnectionProfile] = []
        var unreadable: [String] = []
        let files = (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? []
        for file in files where file.pathExtension == "json" {
            do {
                let profile = try Self.decode(Data(contentsOf: file))
                // Jméno souboru je klíč: kopie pod jiným jménem by přepisovala originál.
                guard file.deletingPathExtension().lastPathComponent == profile.id.uuidString else {
                    unreadable.append(file.lastPathComponent)
                    continue
                }
                loaded.append(profile)
            } catch {
                unreadable.append(file.lastPathComponent)
            }
        }
        profiles = Self.sorted(loaded)
        unreadableFiles = unreadable.sorted()
    }

    public func save(_ profile: ConnectionProfile) throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try encoder.encode(profile).write(to: url(for: profile.id), options: .atomic)
        profiles = Self.sorted(profiles.filter { $0.id != profile.id } + [profile])
    }

    public func delete(_ id: UUID) throws {
        try FileManager.default.removeItem(at: url(for: id))
        profiles.removeAll { $0.id == id }
    }

    static func decode(_ data: Data) throws -> ConnectionProfile {
        struct Header: Decodable { var schema: Int }
        let schema = try JSONDecoder().decode(Header.self, from: data).schema
        guard schema <= ConnectionProfile.currentSchema else { throw ProfileStoreError.newerSchema(schema) }
        return try JSONDecoder().decode(ConnectionProfile.self, from: data)
    }

    private static func sorted(_ profiles: [ConnectionProfile]) -> [ConnectionProfile] {
        profiles.sorted {
            let order = $0.displayName.localizedStandardCompare($1.displayName)
            return order == .orderedSame ? $0.id.uuidString < $1.id.uuidString : order == .orderedAscending
        }
    }

    private func url(for id: UUID) -> URL { directory.appending(path: "\(id.uuidString).json") }
}
