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
    /// Proč se SSH klíč nedal při posledním pokusu použít. Nic neříká o tom, jestli ho server zná.
    var keyFailure: String? { get }
    /// Sdělení, které spojení nepřerušuje.
    var notice: String? { get set }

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

    public var pendingPrompt: LoginBroker.PendingPrompt? { login.pending }

    public func answerPrompt(_ response: PromptResponse, remember: Bool = false) { login.answer(response, remember: remember) }

    public func forgetCredentials() { login.forget() }
}
