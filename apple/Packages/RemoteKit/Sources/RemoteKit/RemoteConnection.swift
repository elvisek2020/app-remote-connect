import Foundation
import RemoteDesktopCore

/// Co mají společné relace s plochou a terminál: stav, otázky a ovládání připojení.
@MainActor
public protocol RemoteConnection: AnyObject {
    nonisolated var id: UUID { get }
    var profile: ConnectionProfile { get }
    var phase: SessionModel.Phase { get }
    var login: LoginBroker { get }
    /// Účty a tunel, se kterými se připojoval poslední pokus.
    var access: ConnectionAccess { get }
    /// Rychlé připojení: není uložené, heslo se neukládá a volba uložit ho se nenabízí.
    var isTemporary: Bool { get }
    /// Proč se SSH klíč nedal při posledním pokusu použít. Nic neříká o tom, jestli ho server zná.
    var keyFailure: String? { get }
    /// Sdělení, které spojení nepřerušuje.
    var notice: String? { get set }
    /// Aplikace je zamčená: relace běží dál, ale nedostane vstup ani schránku a svou sem nedá.
    var isInputBlocked: Bool { get }

    func setInputBlocked(_ isBlocked: Bool)
    func connect()
    func close() async
    /// Klíč byl smazaný: běžící relace pokračuje, ale znovu se jím nepřihlásí.
    func forgetImportedKey()
}

extension RemoteConnection {
    public var isBusy: Bool {
        switch phase {
        case .connecting, .connected, .reconnecting: true
        case .idle, .failed, .ended: false
        }
    }

    /// Spojení je, nebo se navazuje, bez ověření serveru. Uložené připojení už může mít volbu jinak.
    public var skipsServerCheck: Bool { login.skipsServerCheck }

    /// Rychlé připojení k uložení mezi ostatní, bez hesla. Účet, který uživatel doplnil až při přihlášení, v něm je.
    public var profileToSave: ConnectionProfile {
        var profile = profile
        if profile.username.isEmpty { profile.username = login.confirmedUsername ?? "" }
        return profile
    }

    public var pendingPrompt: LoginBroker.PendingPrompt? { login.pending }

    public func answerPrompt(_ response: PromptResponse, remember: Bool = false) { login.answer(response, remember: remember) }

    public func forgetCredentials() { login.forget() }
}
