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

    @ObservationIgnored private let profile: ConnectionProfile
    @ObservationIgnored private let secrets: any SecretStore
    @ObservationIgnored private var counter = 0
    @ObservationIgnored private var continuation: CheckedContinuation<PromptResponse, Never>?
    /// Přihlášení, které uživatel zadal v tomto pokusu a zatím neví, jestli platí.
    @ObservationIgnored private var entered: [SecretKind: (credentials: Credentials, remember: Bool)] = [:]
    /// Přihlášení, které už jednou prošlo; jen v paměti, pro obnovení spojení.
    @ObservationIgnored private var verified: [SecretKind: Credentials] = [:]
    /// Uložené heslo, které tenhle pokus odeslal.
    @ObservationIgnored private var tried: [SecretKind: Credentials] = [:]
    /// Proč automatické obnovení nemohlo pokračovat bez uživatele.
    @ObservationIgnored private(set) var automaticFailure: ConnectionFailure?
    /// Heslo k importovanému klíči z Klíčenky.
    @ObservationIgnored var savedPassphrase: String?
    /// Heslo, které už klíč otevřelo; jen v paměti, pro obnovení spojení.
    @ObservationIgnored private var verifiedPassphrase: String?
    /// Uživatel zrušil otázku na heslo ke klíči, takže se místo něj nemá ptát na heslo k účtu.
    @ObservationIgnored private(set) var isCancelled = false

    init(profile: ConnectionProfile, secrets: any SecretStore) {
        self.profile = profile
        self.secrets = secrets
    }

    /// Pro jeden pokus o připojení. Automatický pokus se uživatele nikdy neptá.
    ///
    /// - Parameter isCurrent: Jestli pokus ještě platí; na otázky starších se neodpovídá.
    func handler(automatic: Bool, isCurrent: @escaping @MainActor @Sendable () -> Bool) -> any PromptHandler {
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
        if case .keyPassphrase(let request) = prompt {
            if request.attempt == 1, let known = verifiedPassphrase ?? savedPassphrase { return .passphrase(known) }
            if automatic { return .cancel }
        }
        if case .credentials(let request) = prompt {
            let kind: SecretKind = request.context.isSSH ? .ssh : .screenSharing
            if request.attempt == 1, let known = knownCredentials(kind) {
                tried[kind] = known
                return .credentials(username: known.username, password: known.password)
            }
            if request.attempt > 1 { entered[kind] = nil }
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
            entered[request.context.isSSH ? .ssh : .screenSharing] = (Credentials(username: username, password: password), remember)
        case (.keyPassphrase, .cancel): isCancelled = true
        case (.hostKey(let challenge), .trustHostKey):
            // Změněný klíč se nedá odkliknout; nejdřív je potřeba vědomě zapomenout ten starý.
            if case .changed = challenge.status { response = .cancel }
        default: break
        }
        continuation.resume(returning: response)
    }

    private func knownCredentials(_ kind: SecretKind) -> Credentials? {
        if let known = verified[kind] { return known }
        // Heslo platí jen pro server a účet, u kterých prošlo. Připojení mohlo mezitím změnit i jiné zařízení.
        return try? secrets.credentials(for: profile, kind: kind)
    }

    /// Připojení prošlo: zadaná hesla platí. Vrací sdělení, když se některé nepodařilo uložit.
    ///
    /// - Parameter passphrase: Heslo, které při tom otevřelo importovaný klíč.
    func commit(passphrase: String? = nil) -> String? {
        var notice: String?
        verifiedPassphrase = passphrase
        for kind in SecretKind.allCases {
            if let entry = entered[kind] {
                var credentials = entry.credentials
                credentials.server = profile.server(for: kind)
                verified[kind] = credentials
                if entry.remember {
                    do {
                        try secrets.save(credentials, for: profile.id, kind: kind)
                    } catch {
                        notice = "Heslo se nepodařilo uložit. \(error.localizedDescription)"
                    }
                } else if let tried = tried[kind], (try? secrets.credentials(for: profile, kind: kind)) == tried {
                    // Uložené heslo právě neprošlo; příště by jen přidalo neúspěšný pokus. Jiné, než které se zkusilo, mohlo
                    // mezitím uložit jiné zařízení.
                    try? secrets.discard(for: profile.id, kind: kind)
                }
            } else if verified[kind] == nil, let known = knownCredentials(kind) {
                verified[kind] = known
            }
        }
        entered = [:]
        tried = [:]
        return notice
    }

    /// Aspoň jedno přihlášení už prošlo, takže se dá spojení obnovit bez uživatele.
    var hasVerified: Bool { !verified.isEmpty }

    /// Zapomene hesla i v běžící relaci. Další připojení se na ně zeptá.
    func forget() {
        verified = [:]
        verifiedPassphrase = nil
        for kind in entered.keys { entered[kind]?.remember = false }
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
