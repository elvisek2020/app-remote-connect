import Foundation

/// Kdo používá přístupové údaje. U tunelu jen připojení.
public struct LoginUsers: Sendable, Equatable {
    public var profiles: [ConnectionProfile] = []
    public var tunnels: [SavedTunnel] = []

    public var count: Int { profiles.count + tunnels.count }
    public var names: [String] { profiles.map(\.displayName) + tunnels.map { "tunel \($0.name)" } }
}

/// Co udělat s heslem při ukládání přístupových údajů.
public enum PasswordEdit: Sendable, Redacted {
    /// Nechat uložené, i když se změnilo jméno: uživatel v tom okně pole pro heslo viděl.
    case keep
    case set(String)
    case remove
}

/// Všechno, co má uživatel v zařízení uložené, a úpravy, které sahají na víc míst najednou. Pořadí kroků je zvolené tak, aby pád
/// uprostřed nic neztratil a žádné heslo nezůstalo tam, kam nepatří.
@MainActor
public struct ConnectionLibrary {
    public let profiles: ProfileStore
    public let folders: FolderStore
    public let logins: LoginStore
    public let tunnels: TunnelStore
    let secrets: any SecretStore
    let keys: any SSHKeyStore

    public init(profiles: ProfileStore, folders: FolderStore, logins: LoginStore, tunnels: TunnelStore, secrets: any SecretStore, keys: any SSHKeyStore) {
        (self.profiles, self.folders, self.logins, self.tunnels) = (profiles, folders, logins, tunnels)
        (self.secrets, self.keys) = (secrets, keys)
    }

    public var tree: ConnectionTree { ConnectionTree(folders: folders.folders, profiles: profiles.profiles) }

    /// Účet, heslo a tunel, které pro připojení platí teď.
    public func access(for profile: ConnectionProfile) -> ConnectionAccess { ConnectionAccess(profile, logins: { logins[$0] }, tunnels: { tunnels[$0] }) }

    // MARK: - Připojení

    /// Uloží úpravu a uklidí hesla, která k ní přestala patřit.
    ///
    /// - Parameter original: Podoba, ze které vyšel editor. Mezitím mohlo připojení změnit jiné zařízení a jeho změny se nesmí
    ///   vrátit zpátky.
    public func save(_ profile: ConnectionProfile, editedFrom original: ConnectionProfile? = nil) throws {
        var profile = profile.trimmed()
        let current = profiles[profile.id]
        // Kdyby se od právě vybraných údajů odpojilo, je z čeho pokračovat.
        if profile.login != original?.login, let login = profile.login.flatMap({ logins[$0] }) { profile.username = login.username }
        if let original, let current, current != original { profile = profile.rebased(from: original, onto: current) }
        // Totéž, kdyby údaje později zmizely.
        if let login = profile.login.flatMap({ logins[$0] }) { profile.username = login.username }
        if profile.sshTunnel != nil { profile.pictureMode = .standard }
        let tree = tree
        // V jiné složce by staré číslo znamenalo náhodné místo.
        if let current, tree.folder(of: current)?.id != tree.folder(of: profile)?.id { profile.order = nil }
        try profiles.save(profile, discardingFrom: secrets)
    }

    /// Nové připojení k úpravě v editoru. Když všechna stejného druhu přímo v té složce používají tytéž přístupové údaje,
    /// předvyplní i je; rozhodne až uživatel, který je v editoru uvidí.
    ///
    /// - Parameter folder: Složka, ve které vzniká.
    public func newProfile(_ kind: ConnectionProfile.Kind, in folder: UUID?) -> ConnectionProfile {
        var profile = ConnectionProfile(kind: kind, folder: folder.flatMap { folders[$0]?.id })
        guard let folder = profile.folder else { return profile }
        let used = Set(tree.profiles(in: folder).filter { $0.kind == kind }.map { $0.login.flatMap { logins[$0]?.id } })
        if used.count == 1, let login = used.first { profile.login = login }
        return profile
    }

    /// Přiřadí přístupové údaje připojením, která uživatel vybral. Každé dostane vlastní odkaz, složka si nic nepamatuje.
    ///
    /// - Parameters:
    ///   - login: Nil údaje odebere. Zůstane jméno účtu a na heslo se aplikace zeptá jako po smazání údajů.
    ///   - chosen: Připojení v podobě, kterou uživatel viděl. Co mezitím vede jinam, se nezmění, jinak by heslo dostal server,
    ///     který nikdo nevybral.
    /// - Returns: Co se nepodařilo a proč, pro uživatele. Taková připojení zůstala, jak byla.
    public func assign(login: UUID?, to chosen: [ConnectionProfile]) -> [String] {
        if let login, logins[login] == nil { return ["Vybrané přístupové údaje už tu nejsou, nic se nezměnilo."] }
        var failures: [String] = []
        profiles.together {
            for seen in chosen where seen.kind != .web {
                guard var profile = profiles[seen.id], profile.login != login else { continue }
                guard profile.leads(like: seen) else {
                    failures.append("\(profile.displayName): Adresa připojení se mezitím změnila, zkontroluj ji a zkus to znovu.")
                    continue
                }
                do {
                    let old = profile.login.flatMap { logins[$0] }
                    profile.login = login
                    if login == nil, let old {
                        profile.username = old.username
                        try profiles.save(profile)
                        // Heslo z doby před přístupovými údaji by teď začalo znovu platit, aniž by o něm uživatel věděl.
                        for kind in ConnectionProfile.secretKinds { try secrets.discard(for: profile.id, kind: kind) }
                    } else {
                        try save(profile)
                    }
                } catch {
                    failures.append("\(profile.displayName): \(ConnectionExport.reason(error))")
                }
            }
        }
        return failures
    }

    /// Kopie k otevření v editoru. Dokud ji `save(copy:of:)` neuloží, nikde není.
    public func copy(of profile: ConnectionProfile) -> ConnectionProfile {
        var copy = profile
        copy.id = UUID()
        (copy.order, copy.isFavorite) = (nil, false)
        // Kopie kopie nemá mít dvě přípony.
        let base = profile.displayName.replacing(#/ – kopie( \d+)?$/#, with: "").trimmed, taken = Set(profiles.profiles.map(\.displayName))
        var number = 1
        repeat {
            let suffix = number == 1 ? " – kopie" : " – kopie \(number)"
            copy.name = String(base.prefix(500 - suffix.count)) + suffix
            number += 1
        } while taken.contains(copy.name)
        return copy
    }

    /// Uloží kopii hned za originál. Heslo zkopíruje, jen když po úpravě pořád patří stejnému serveru a účtu.
    public func save(copy: ConnectionProfile, of original: UUID) throws {
        try save(copy)
        guard let source = profiles[original], let saved = profiles[copy.id] else { return }
        if access(for: saved).account.login == nil, !saved.username.isEmpty || source.username.isEmpty {
            // Nepovedené kopírování nevadí, aplikace se na heslo zeptá.
            for kind in ConnectionProfile.secretKinds {
                guard let password = try? secrets.credentials(for: source, kind: kind), saved.accepts(password, kind: kind) else { continue }
                try? secrets.save(password, for: saved.id, kind: kind)
            }
        }
        let tree = tree
        if tree.folder(of: saved)?.id == tree.folder(of: source)?.id { try store(tree.moving(profile: saved.id, .after(original))) }
    }

    public func delete(profile id: UUID) throws {
        try secrets.deleteAll(for: id)
        try profiles.delete(id)
    }

    /// Uloží připojení, která se změnila přesunem nebo řazením.
    public func store(_ changed: [ConnectionProfile]) throws { try profiles.together { for profile in changed { try profiles.save(profile) } } }

    public func store(_ changed: [ConnectionFolder]) throws { try folders.together { for folder in changed { try folders.save(folder) } } }

    // MARK: - Složky

    /// Uloží složku i s umístěním. Kam se nevejde, tam ji neuloží a vyhodí `ProfileStoreError.folderDepth`.
    public func save(_ folder: ConnectionFolder, editedFrom original: ConnectionFolder? = nil) throws {
        guard let current = folders[folder.id] else {
            let parent = folder.parent.flatMap { folders[$0]?.id }
            guard tree.canAddFolder(to: parent) else { throw ProfileStoreError.folderDepth }
            return try folders.save(folder)
        }
        var changed = original.map { folder.rebased(from: $0, onto: current) } ?? folder
        (changed.parent, changed.order) = (current.parent, current.order)
        let parent = folder.parent.flatMap { folders[$0]?.id }, isMoved = folder.parent != (original ?? current).parent
        if isMoved, !tree.canMove(folder: folder.id, to: parent) { throw ProfileStoreError.folderDepth }
        if changed != current { try folders.save(changed) }
        if isMoved { try store(tree.moving(folder: folder.id, to: parent) ?? []) }
    }

    /// Obsah složky přejde do nadřazené, nebo na nejvyšší úroveň.
    public func delete(folder id: UUID) throws {
        let changed = tree.deleting(folder: id)
        try store(changed.folders)
        try store(changed.profiles)
        try folders.delete(id)
    }

    // MARK: - Přístupové údaje

    public func users(ofLogin id: UUID) -> LoginUsers {
        LoginUsers(profiles: profiles.profiles.filter { $0.login == id }, tunnels: tunnels.tunnels.filter { $0.login == id })
    }

    public func hasPassword(_ login: AccessLogin) throws -> Bool { try secrets.credentials(for: login, kind: .login) != nil }

    public func save(_ login: AccessLogin, password: PasswordEdit = .keep, editedFrom original: AccessLogin? = nil) throws {
        var login = login.trimmed()
        let current = logins[login.id]
        if let original, let current, current != original {
            var rebased = login.rebased(from: original, onto: current)
            // Heslo zadané v editoru patří ke jménu, které u něj uživatel viděl.
            if case .set = password { rebased.username = login.username }
            login = rebased
        }
        // Nechat jde jen heslo k účtu, ze kterého editor vyšel. K jinému ho mohlo mezitím uložit jiné zařízení.
        let old = try current.flatMap { $0.username == (original ?? $0).username ? try secrets.credentials(for: $0, kind: .login) : nil }
        try logins.save(login)
        let new: String? = switch password {
        case .set(let text): text.isEmpty ? nil : text
        case .keep: current?.username == login.username ? nil : old?.password
        case .remove: nil
        }
        if let new {
            try secrets.save(Credentials(username: login.username, password: new, server: ""), for: login.id, kind: .login)
        } else if case .remove = password {
            try secrets.delete(for: login.id, kind: .login)
        } else if let current {
            try? secrets.discardInvalidated(from: current, to: login)
        }
    }

    /// Smaže přístupové údaje i s heslem. Kdo je používal, dostane jejich jméno a na heslo se aplikace zeptá.
    ///
    /// - Parameter returns: Po zapnutí synchronizace se údaje z iCloudu vrátí. Odkaz na ně proto zůstane, jinak by se od nich
    ///   odpojila i ostatní zařízení.
    public func delete(login id: UUID, returns: Bool = false) throws {
        guard let login = logins[id] else { return }
        let users = users(ofLogin: id)
        for var profile in users.profiles {
            profile.username = login.username
            if !returns { profile.login = nil }
            try profiles.save(profile)
            for kind in ConnectionProfile.secretKinds { try secrets.discard(for: profile.id, kind: kind) }
        }
        for var tunnel in users.tunnels {
            tunnel.username = login.username
            if !returns { tunnel.login = nil }
            try tunnels.save(tunnel)
            try discardPassword(ofTunnel: tunnel.id)
        }
        try secrets.delete(for: id, kind: .login)
        try logins.delete(id)
    }

    // MARK: - Tunely

    public func users(ofTunnel id: UUID) -> [ConnectionProfile] { profiles.profiles.filter { $0.sshTunnel == id } }

    /// Vlastní heslo tunelu, i když ho ještě má připojení ze starší verze.
    func password(of tunnel: SavedTunnel) throws -> Credentials? {
        if let own = try secrets.credentials(for: tunnel, kind: .ssh) { return own }
        for user in users(ofTunnel: tunnel.id) where user.kind == .macScreenSharing {
            if let old = try secrets.credentials(for: user.id, kind: .ssh), tunnel.accepts(old, kind: .ssh) { return old }
        }
        return nil
    }

    public func hasPassword(_ tunnel: SavedTunnel) throws -> Bool { try password(of: tunnel) != nil }

    public func save(_ tunnel: SavedTunnel, editedFrom original: SavedTunnel? = nil) throws {
        var tunnel = tunnel.trimmed()
        let current = tunnels[tunnel.id]
        if tunnel.login != original?.login, let login = tunnel.login.flatMap({ logins[$0] }) { tunnel.username = login.username }
        if let original, let current, current != original { tunnel = tunnel.rebased(from: original, onto: current) }
        if let login = tunnel.login.flatMap({ logins[$0] }) { tunnel.username = login.username }
        try tunnels.save(tunnel)
        if let current { try? secrets.discardInvalidated(from: current, to: tunnel) }
    }

    /// Připojení, která tunel používala, ho v sobě mají dál, takže se bez něj nepřipojí.
    public func delete(tunnel id: UUID) throws {
        try forgetPassword(ofTunnel: id)
        try tunnels.delete(id)
    }

    public func forgetPassword(ofTunnel id: UUID) throws { try withPasswords(ofTunnel: id) { try secrets.delete(for: $0, kind: .ssh) } }

    /// Heslo, které přestalo platit. O novějším z jiného zařízení se tu ještě nemusí vědět, a to zůstane.
    func discardPassword(ofTunnel id: UUID) throws { try withPasswords(ofTunnel: id) { try secrets.discard(for: $0, kind: .ssh) } }

    /// Připojení ze starší verze ho můžou mít ještě u sebe a z nich by se vrátilo.
    private func withPasswords(ofTunnel id: UUID, _ work: (UUID) throws -> Void) throws {
        for user in users(ofTunnel: id) where user.kind == .macScreenSharing { try work(user.id) }
        try work(id)
    }

    // MARK: - SSH klíče

    public func users(ofKey id: UUID) -> KeyUsers { KeyUsers(of: id, profiles: profiles.profiles, logins: logins.logins, tunnels: tunnels.tunnels) }

    public func store(_ switched: KeyUsers) throws {
        for profile in switched.profiles { try profiles.save(profile) }
        for login in switched.logins { try logins.save(login) }
        for tunnel in switched.tunnels { try tunnels.save(tunnel) }
    }
}
