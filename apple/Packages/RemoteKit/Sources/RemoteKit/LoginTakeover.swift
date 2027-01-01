import Foundation

/// Návrh společných přístupových údajů z těch, které mají připojení a tunely u sebe. Heslo v něm není, jen jestli nějaké je.
public struct LoginProposal: Sendable, Hashable, Identifiable {
    public let id: UUID
    /// Pod jakým názvem se uloží. Uživatel ho může změnit.
    public var name: String
    public let username: String
    public let method: SSHLoginMethod
    public let hasPassword: Bool
    /// Stejné údaje už tu jsou, takže se k nim položky jen připojí.
    public let alreadyExists: Bool
    public let profiles: [UUID]
    public let tunnels: [UUID]
}

/// Jak převzetí dopadlo.
public struct TakeoverResult: Sendable, Equatable {
    /// Kolik přístupových údajů přibylo.
    public var added = 0
    /// Kolik připojení a tunelů na ně přešlo.
    public var switched = 0
    /// Co se uložit nepodařilo a proč, pro uživatele.
    public var failures: [String] = []
}

extension ConnectionLibrary {
    /// Co musí mít položky stejné, aby z nich byly jedny údaje. Jen uvnitř: nese heslo.
    private struct Identity: Hashable, Redacted {
        var username: String
        var password: String?
        var method: SSHLoginMethod

        static func == (left: Self, right: Self) -> Bool { (left.username, left.password, left.method) == (right.username, right.password, right.method) }
    }

    /// Skupiny vlastních údajů, které jde převzít: stejný účet se stejným heslem a klíčem je jedna. Bez uloženého hesla a klíče
    /// není co sdílet.
    public func loginProposals() throws -> [LoginProposal] {
        var order: [Identity] = [], profileIDs: [Identity: [UUID]] = [:], tunnelIDs: [Identity: [UUID]] = [:]
        for profile in profiles.profiles {
            guard let identity = try identity(of: profile) else { continue }
            if profileIDs[identity] == nil { order.append(identity) }
            profileIDs[identity, default: []].append(profile.id)
        }
        for tunnel in tunnels.tunnels {
            guard let identity = try identity(of: tunnel) else { continue }
            if profileIDs[identity] == nil, tunnelIDs[identity] == nil { order.append(identity) }
            tunnelIDs[identity, default: []].append(tunnel.id)
        }
        let existing = try existing()
        var names = Set(logins.logins.map(\.name))
        return order.map { identity in
            let same = existing[identity].flatMap { logins[$0] }
            let name = same?.name ?? Self.freeName(identity.username, names)
            names.insert(name)
            return LoginProposal(
                id: same?.id ?? UUID(), name: name, username: identity.username, method: identity.method, hasPassword: identity.password != nil,
                alreadyExists: same != nil, profiles: profileIDs[identity] ?? [], tunnels: tunnelIDs[identity] ?? []
            )
        }
    }

    /// Provede návrhy, které uživatel vybral. Vlastní heslo položky zmizí, až když je uložené ve společných údajích a položka
    /// na ně ukazuje. Co se od návrhu změnilo, to se vynechá.
    public func takeOver(_ proposals: [LoginProposal]) -> TakeoverResult {
        var result = TakeoverResult()
        for proposal in proposals {
            do {
                let profiles = try proposal.profiles.compactMap { id in try self.profiles[id].flatMap { item in try identity(of: item).map { (item, $0) } } }
                let tunnels = try proposal.tunnels.compactMap { id in try self.tunnels[id].flatMap { item in try identity(of: item).map { (item, $0) } } }
                guard let shared = (profiles.map(\.1) + tunnels.map(\.1)).first(where: {
                    $0.username == proposal.username && $0.method == proposal.method && ($0.password != nil) == proposal.hasPassword
                }) else { continue }
                if proposal.alreadyExists {
                    guard try existing()[shared] == proposal.id else { continue }
                } else {
                    try add(AccessLogin(id: proposal.id, name: proposal.name, username: shared.username, method: shared.method), password: shared.password)
                    result.added += 1
                }
                for (profile, identity) in profiles where identity == shared {
                    attempt(profile.displayName, &result) {
                        var profile = profile
                        (profile.login, profile.username) = (proposal.id, shared.username)
                        try self.profiles.save(profile)
                        for kind in ConnectionProfile.secretKinds { try secrets.discard(for: profile.id, kind: kind) }
                    }
                }
                for (tunnel, identity) in tunnels where identity == shared {
                    attempt(tunnel.name, &result) {
                        var tunnel = tunnel
                        (tunnel.login, tunnel.username) = (proposal.id, shared.username)
                        try self.tunnels.save(tunnel)
                        try discardPassword(ofTunnel: tunnel.id)
                    }
                }
            } catch {
                result.failures.append("\(proposal.name): \(ConnectionExport.reason(error))")
            }
        }
        return result
    }

    private func attempt(_ name: String, _ result: inout TakeoverResult, _ work: () throws -> Void) {
        do {
            try work()
            result.switched += 1
        } catch {
            result.failures.append("\(name): \(ConnectionExport.reason(error))")
        }
    }

    /// Údaje bez hesla, které k nim patří, by se tvářily jako hotové. Když ho nejde uložit, nevzniknou.
    private func add(_ login: AccessLogin, password: String?) throws {
        try logins.save(login)
        guard let password else { return }
        do {
            try secrets.save(Credentials(username: login.username, password: password, server: ""), for: login.id, kind: .login)
        } catch {
            try? logins.delete(login.id)
            throw error
        }
    }

    private func existing() throws -> [Identity: UUID] {
        var existing: [Identity: UUID] = [:]
        for login in logins.logins {
            let password = try secrets.credentials(for: login, kind: .login)?.password
            existing[Identity(username: login.username, password: password, method: login.sshLoginMethod)] = login.id
        }
        return existing
    }

    private func identity(of profile: ConnectionProfile) throws -> Identity? {
        guard access(for: profile).account.login == nil else { return nil }
        let isSSH = profile.kind == .ssh, saved = try secrets.credentials(for: profile, kind: isSSH ? .ssh : .screenSharing)
        // K ploše se klíčem nepřihlašuje.
        return identity(profile.username.isEmpty ? saved?.username ?? "" : profile.username, saved, isSSH ? profile.sshLoginMethod : .password)
    }

    private func identity(of tunnel: SavedTunnel) throws -> Identity? {
        guard tunnel.login.flatMap({ logins[$0] }) == nil else { return nil }
        return identity(tunnel.username, try password(of: tunnel), tunnel.sshLoginMethod)
    }

    private func identity(_ username: String, _ saved: Credentials?, _ method: SSHLoginMethod) -> Identity? {
        guard !username.isEmpty, saved != nil || method != .password else { return nil }
        return Identity(username: username, password: saved?.password, method: method)
    }

    private static func freeName(_ username: String, _ taken: Set<String>) -> String {
        var number = 1
        while true {
            let suffix = number == 1 ? "" : " \(number)", name = String(username.prefix(ConnectionFolder.longestName - suffix.count)) + suffix
            if !taken.contains(name) { return name }
            number += 1
        }
    }
}
