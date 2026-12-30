import Foundation
import RemoteDesktopCore

/// Co mají společné relace s plochou a terminál: stav, otázky a ovládání připojení.
@MainActor
public protocol RemoteConnection: AnyObject {
    nonisolated var id: UUID { get }
    var profile: ConnectionProfile { get }
    var phase: SessionModel.Phase { get }
    var login: LoginBroker { get }
    /// Sdělení, které spojení nepřerušuje.
    var notice: String? { get set }

    func connect()
    func close() async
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
