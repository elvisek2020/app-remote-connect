import Foundation
import Observation
import RemoteDesktopCore

/// Odpovídá na otázky při připojování: co ví, doplní sám, na zbytek se zeptá uživatele. Pamatuje si
/// hesla jen pro server a účet, u kterých prošla.
@MainActor
@Observable
public final class LoginBroker {
    public struct PendingPrompt: Identifiable, Sendable {
        public let id: Int
        public let prompt: SessionPrompt
    }

    public private(set) var pending: PendingPrompt?

    /// Kam se připojení přihlašuje: na cíl, nebo na SSH server tunelu před ním.
    private enum Role: CaseIterable { case target, tunnel }

    @ObservationIgnored private let kind: ConnectionProfile.Kind
    /// Uživatel u připojení zvolil, že se server neověřuje. Platí pro poslední pokus.
    private(set) var skipsServerCheck: Bool
    @ObservationIgnored private let secrets: any SecretStore
    /// Účty a hesla, které platí pro tenhle pokus.
    @ObservationIgnored private var access: ConnectionAccess
    @ObservationIgnored private var counter = 0
    @ObservationIgnored private var continuation: CheckedContinuation<PromptResponse, Never>?
    /// Přihlášení, které uživatel zadal v tomto pokusu a zatím neví, jestli platí.
    @ObservationIgnored private var entered: [Role: (credentials: Credentials, remember: Bool)] = [:]
    /// Přihlášení, které už jednou prošlo; jen v paměti, pro obnovení spojení. Pro jiný účet nebo server neplatí.
    @ObservationIgnored private var verified: [Role: (account: ConnectionAccess.Account, credentials: Credentials)] = [:]
    /// Uložené heslo, které tenhle pokus odeslal.
    @ObservationIgnored private var tried: [Role: Credentials] = [:]
    /// Proč automatické obnovení nemohlo pokračovat bez uživatele.
    @ObservationIgnored private(set) var automaticFailure: ConnectionFailure?
    /// Heslo k importovanému klíči z Klíčenky.
    @ObservationIgnored var savedPassphrase: String?
    /// Heslo, které už klíč otevřelo; jen v paměti, pro obnovení spojení.
    @ObservationIgnored private var verifiedPassphrase: String?
    /// Uživatel zrušil otázku na heslo ke klíči, takže se místo něj nemá ptát na heslo k účtu.
    @ObservationIgnored private(set) var isCancelled = false
    /// Účet, který cílový počítač naposledy přijal.
    @ObservationIgnored private(set) var confirmedUsername: String?

    init(profile: ConnectionProfile, secrets: any SecretStore, access: ConnectionAccess? = nil) {
        kind = profile.kind
        skipsServerCheck = Self.skipsServerCheck(profile)
        self.secrets = secrets
        self.access = access ?? ConnectionAccess(profile)
    }

    private static func skipsServerCheck(_ profile: ConnectionProfile) -> Bool { profile.skipsServerCheck && profile.kind.hasServerCheck }

    private func role(_ context: PromptContext) -> Role { context.isSSH && kind != .ssh ? .tunnel : .target }

    private func account(_ role: Role, in access: ConnectionAccess) -> ConnectionAccess.Account? {
        role == .tunnel ? access.tunnel?.account : access.account
    }

    /// Pro jeden pokus o připojení. Automatický pokus se uživatele nikdy neptá.
    ///
    /// - Parameters:
    ///   - profile: Připojení s volbou Neověřovat server, jak platí teď.
    ///   - access: Účty a tunel, jak jsou uložené teď.
    ///   - isCurrent: Jestli pokus ještě platí; na otázky starších se neodpovídá.
    func handler(
        automatic: Bool, profile: ConnectionProfile? = nil, access: ConnectionAccess? = nil, isCurrent: @escaping @MainActor @Sendable () -> Bool
    ) -> any PromptHandler {
        if let profile { skipsServerCheck = Self.skipsServerCheck(profile) }
        if let access { self.access = access }
        automaticFailure = nil
        entered = [:]
        tried = [:]
        isCancelled = false
        return PromptRelay { [weak self] prompt in
            guard let self, isCurrent() else { return .cancel }
            return await self.resolve(prompt, automatic: automatic)
        }
    }

    private func resolve(_ prompt: SessionPrompt, automatic: Bool) async -> PromptResponse {
        if isCancelled { return .cancel }
        if skipsServerCheck, case .hostKey = prompt { return .trustHostKey(remember: false) }
        if case .keyPassphrase(let request) = prompt {
            if request.attempt == 1, let known = verifiedPassphrase ?? savedPassphrase { return .passphrase(known) }
            if automatic { return .cancel }
        }
        if case .credentials(let request) = prompt {
            let role = role(request.context)
            if request.attempt == 1, let known = knownCredentials(role) {
                tried[role] = known
                return .credentials(username: known.username, password: known.password)
            }
            if request.attempt > 1 { entered[role] = nil }
            if automatic { automaticFailure = .authenticationFailed(detail: request.previousFailure) }
        }
        if automatic {
            if case .hostKey(let challenge) = prompt { automaticFailure = .hostKeyRejected(host: challenge.host) }
            return .cancel
        }
        return await ask(prompt)
    }

    private func ask(_ prompt: SessionPrompt) async -> PromptResponse {
        answer(.cancel)
        counter += 1
        let id = counter
        return await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                self.continuation = continuation
                pending = PendingPrompt(id: id, prompt: prompt)
            }
        } onCancel: {
            Task { @MainActor [weak self] in
                if self?.pending?.id == id { self?.answer(.cancel) }
            }
        }
    }

    /// Odpověď uživatele. `remember` uloží heslo, ale až když ho druhá strana přijme.
    func answer(_ response: PromptResponse, remember: Bool = false) {
        guard let continuation, let pending else { return }
        self.continuation = nil
        self.pending = nil
        var response = response
        switch (pending.prompt, response) {
        case (.credentials(let request), .credentials(let username, let password)):
            entered[role(request.context)] = (Credentials(username: username, password: password), remember)
        case (.keyPassphrase, .cancel): isCancelled = true
        case (.hostKey(let challenge), .trustHostKey):
            // Změněný klíč se nedá odkliknout; nejdřív je potřeba vědomě zapomenout ten starý.
            if case .changed = challenge.status { response = .cancel }
        default: break
        }
        continuation.resume(returning: response)
    }

    private func knownCredentials(_ role: Role) -> Credentials? {
        guard let account = account(role, in: access) else { return nil }
        if let known = verified[role], known.account == account { return known.credentials }
        // Stejné přístupové údaje právě prošly tunelem. Uložené heslo může být staré a uživatel ho zrovna opravil.
        if role == .target, account.login != nil, access.tunnel?.account.login == account.login, let entry = entered[.tunnel],
           account.accepts(owned(entry.credentials, by: account)) { return entry.credentials }
        return savedCredentials(account)?.credentials
    }

    /// Heslo platí jen pro server a účet, u kterých prošlo. Obojí mohlo mezitím změnit i jiné zařízení.
    private func savedCredentials(_ account: ConnectionAccess.Account) -> (place: ConnectionAccess.SecretPlace, credentials: Credentials)? {
        for place in [account.secret, account.older].compactMap(\.self) {
            if let saved = try? secrets.credentials(for: place.owner, kind: place.kind), account.accepts(saved) { return (place, saved) }
        }
        return nil
    }

    private func owned(_ credentials: Credentials, by account: ConnectionAccess.Account) -> Credentials {
        var credentials = credentials
        credentials.server = account.secret.server
        return credentials
    }

    /// Připojení prošlo: zadaná hesla platí. Vrací sdělení, když se některé nepodařilo uložit.
    ///
    /// - Parameters:
    ///   - passphrase: Heslo, které při tom otevřelo importovaný klíč.
    ///   - current: Účty, jak jsou uložené teď. Přístupové údaje mohl mezitím někdo změnit nebo smazat.
    func commit(passphrase: String? = nil, current: ConnectionAccess? = nil) -> String? {
        var notice: String?
        verifiedPassphrase = passphrase
        for role in Role.allCases {
            guard let account = account(role, in: access) else { continue }
            if let entry = entered[role] {
                let credentials = owned(entry.credentials, by: account)
                verified[role] = (account, credentials)
                if entry.remember {
                    do {
                        if account.login != nil, !account.accepts(credentials) {
                            notice = "Heslo se neuložilo. Přihlásil ses jiným účtem, než jaký mají přístupové údaje."
                            continue
                        }
                        // Ke smazaným údajům nebo tunelu by heslo zůstalo navždy.
                        let now = self.account(role, in: current ?? access)
                        guard now?.secret == account.secret, now?.username == account.username else {
                            notice = "Heslo se neuložilo, protože se přístupové údaje nebo tunel mezitím změnily."
                            continue
                        }
                        try secrets.save(credentials, for: account.secret.owner, kind: account.secret.kind)
                    } catch {
                        notice = "Heslo se nepodařilo uložit. \(error.localizedDescription)"
                    }
                } else if account.login == nil, let tried = tried[role], let saved = savedCredentials(account), saved.credentials == tried {
                    // Uložené heslo právě neprošlo; příště by jen přidalo neúspěšný pokus. Jiné, než které se zkusilo, mohlo
                    // mezitím uložit jiné zařízení. Společné heslo zůstává, ostatní připojení ho můžou potřebovat.
                    try? secrets.discard(for: saved.place.owner, kind: saved.place.kind)
                }
            } else if let known = tried[role] ?? knownCredentials(role) {
                verified[role] = (account, known)
            }
        }
        entered = [:]
        tried = [:]
        confirmedUsername = verified[.target]?.credentials.username
        return notice
    }

    /// Převezme hesla, která už prošla v jiné relaci téhož připojení. Uživatel je nezadává podruhé a uložit je nemusí.
    func adopt(_ other: LoginBroker) { (verified, verifiedPassphrase) = (other.verified, other.verifiedPassphrase) }

    /// Aspoň jedno přihlášení už prošlo, takže se dá spojení obnovit bez uživatele.
    var hasVerified: Bool { !verified.isEmpty }

    /// Zapomene hesla i v běžící relaci. Další připojení se na ně zeptá.
    func forget() {
        verified = [:]
        tried = [:]
        verifiedPassphrase = nil
        for role in entered.keys { entered[role]?.remember = false }
    }

    /// Relace se zavírá: žádná otázka nesmí zůstat viset a hesla nemají v paměti co dělat.
    func reset() {
        answer(.cancel)
        entered = [:]
        tried = [:]
        verified = [:]
        forgetPassphrase()
    }

    /// Klíč byl smazaný nebo se relace zavírá.
    func forgetPassphrase() {
        savedPassphrase = nil
        verifiedPassphrase = nil
    }
}

private struct PromptRelay: PromptHandler {
    let answer: @MainActor @Sendable (SessionPrompt) async -> PromptResponse

    func resolve(_ prompt: SessionPrompt) async -> PromptResponse { await answer(prompt) }
}
