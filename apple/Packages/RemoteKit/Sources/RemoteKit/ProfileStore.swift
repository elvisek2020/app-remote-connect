import Foundation
import Observation

/// Profily na disku, jeden soubor JSON na profil. Poškozený nebo novější soubor zůstane beze změny
/// a ostatní se načtou.
@MainActor
@Observable
public final class ProfileStore {
    public private(set) var profiles: [ConnectionProfile] = []
    /// Názvy souborů, které se nepodařilo přečíst.
    public private(set) var unreadableFiles: [String] = []

    @ObservationIgnored let files: ItemFiles<ConnectionProfile>
    @ObservationIgnored var onEvent: ((StoreEvent) -> Void)?
    @ObservationIgnored private var isInBatch = false

    public init(directory: URL) {
        files = ItemFiles(directory: directory)
        reload()
    }

    public static func defaultDirectory() -> URL {
        URL.applicationSupportDirectory.appending(path: "RemoteApps/Profiles", directoryHint: .isDirectory)
    }

    public subscript(id: UUID) -> ConnectionProfile? { profiles.first { $0.id == id } }

    public func reload() {
        (profiles, unreadableFiles) = files.load()
        onEvent?(.changed)
    }

    /// Soubor, který tahle verze nedokáže přečíst, nepřepíše a vyhodí `ProfileStoreError`.
    public func save(_ profile: ConnectionProfile) throws { try write(profile, modified: nil) }

    /// Uloží úpravu a uklidí hesla, která k ní nepatří. V tomhle pořadí, protože nepovedené uložení nesmí o heslo připravit
    /// ani ostatní zařízení, kdežto neuklizené heslo ničemu nevadí: jinému serveru se nepošle.
    public func save(_ profile: ConnectionProfile, discardingFrom secrets: any SecretStore) throws {
        let old = self[profile.id]
        try save(profile)
        if let old { try? secrets.discardInvalidated(from: old, to: profile) }
    }

    func write(_ profile: ConnectionProfile, modified: Date?) throws {
        try files.write(profile, modified: modified)
        profiles = profiles.filter { $0.id != profile.id } + [profile]
        if !isInBatch { finish() }
    }

    /// Víc uložení najednou: seřadí a ohlásí je až nakonec.
    func together(_ work: () -> Void) {
        isInBatch = true
        work()
        isInBatch = false
        finish()
    }

    private func finish() {
        profiles = ItemFiles.sorted(profiles)
        onEvent?(.changed)
    }

    /// Čemu patří soubory, které nejde přečíst. Do takových se nesmí zapisovat.
    var unreadableIDs: Set<UUID> { ItemFiles<ConnectionProfile>.ids(of: unreadableFiles) }

    public func delete(_ id: UUID) throws {
        onEvent?(.deleting(id))
        try files.remove(id)
        profiles.removeAll { $0.id == id }
    }

    static func decode(_ data: Data) throws -> ConnectionProfile { try ItemFiles.decode(data) }
}
