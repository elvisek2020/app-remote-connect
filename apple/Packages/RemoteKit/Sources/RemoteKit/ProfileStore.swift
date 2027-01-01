import Foundation
import Observation

/// Uložená připojení.
@Observable
public final class ProfileStore: ItemStore<ConnectionProfile> {
    /// Tunely, které mají starší soubory přímo v sobě. Převede je `SyncModel`.
    @ObservationIgnored private(set) var oldTunnels: [UUID: SavedTunnel] = [:]

    public var profiles: [ConnectionProfile] { items }

    public static func defaultDirectory() -> URL { .remoteApps("Profiles") }

    override public func reload() {
        oldTunnels = [:]
        super.reload()
    }

    override func inspect(_ item: ConnectionProfile, _ data: Data) { oldTunnels[item.id] = OldTunnel.find(in: data) }

    override func checked(_ item: ConnectionProfile) throws -> ConnectionProfile {
        let profile = item.normalized()
        // Takový soubor by aplikace příště nepřečetla.
        guard profile.kind != .web || profile.webLink != nil else { throw ProfileStoreError.link }
        return profile
    }

    override func write(_ item: ConnectionProfile, modified: Date?) throws {
        try super.write(item, modified: modified)
        oldTunnels[item.id] = nil
    }

    /// Přepíše soubor do nové podoby. Není to úprava uživatele, takže mu zůstane čas.
    func finishConversion(_ id: UUID) throws {
        guard oldTunnels[id] != nil, let profile = self[id], let modified = files.modified(id) else { return }
        try files.write(profile, modified: modified)
        oldTunnels[id] = nil
    }

    /// Uloží úpravu a uklidí hesla, která k ní nepatří. V tomhle pořadí, protože nepovedené uložení nesmí o heslo připravit
    /// ani ostatní zařízení, kdežto neuklizené heslo ničemu nevadí: jinému serveru se nepošle.
    public func save(_ profile: ConnectionProfile, discardingFrom secrets: any SecretStore) throws {
        let old = self[profile.id]
        try save(profile)
        if let old { try? secrets.discardInvalidated(from: old, to: profile) }
    }

    static func decode(_ data: Data) throws -> ConnectionProfile { try ItemFiles.decode(data) }
}
