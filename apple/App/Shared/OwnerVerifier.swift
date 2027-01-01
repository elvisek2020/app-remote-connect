import LocalAuthentication
import RemoteKit

/// Ověření, že zařízení drží jeho majitel: Face ID, Touch ID, kód nebo heslo k účtu Macu. Volá ho jen `AppLock`, aby se vědělo,
/// že dialog, který aplikaci odsune z popředí, je její.
enum OwnerVerifier {
    static func ask(_ reason: OwnerReason) async -> OwnerCheck {
        #if DEBUG
        if let owner = TestSupport.owner { return await owner() }
        #endif
        let context = LAContext()
        do {
            var problem: NSError?
            guard context.canEvaluatePolicy(.deviceOwnerAuthentication, error: &problem) else { throw problem ?? LAError(.authenticationFailed) }
            return try await context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason.text) ? .verified : .canceled
        } catch let error as LAError {
            return switch error.code {
            case .userCancel, .appCancel, .systemCancel: .canceled
            case .passcodeNotSet: .notSetUp
            default: .failed(error.localizedDescription)
            }
        } catch {
            return .failed(error.localizedDescription)
        }
    }
}

extension OwnerReason {
    // Mac text připojí za „RemoteApps se pokouší“.
    fileprivate var text: String {
        #if os(macOS)
        switch self {
        case .unlock: "odemknout aplikaci"
        case .turnOn: "zapnout zámek aplikace"
        case .turnOff: "vypnout zámek aplikace"
        case .change: "změnit zámek aplikace"
        case .export: "vyexportovat hesla a SSH klíče"
        }
        #else
        switch self {
        case .unlock: "Odemkni aplikaci."
        case .turnOn: "Potvrď zapnutí zámku aplikace."
        case .turnOff: "Potvrď vypnutí zámku aplikace."
        case .change: "Potvrď změnu zámku aplikace."
        case .export: "Potvrď export hesel a SSH klíčů."
        }
        #endif
    }
}

extension OwnerCheck {
    /// Co s tím má uživatel udělat. Nil, když to zrušil sám.
    var advice: String? {
        switch self {
        case .verified, .canceled: nil
        case .notSetUp:
            #if os(macOS)
            "Tvůj účet na Macu nemá heslo, takže není čím ověřit, že jsi to ty. Nastav ho v Nastavení systému › Uživatelé a skupiny a zkus to znovu."
            #else
            "Zařízení nemá kód, takže není čím ověřit, že jsi to ty. Zapni ho v Nastavení › Face ID (nebo Touch ID) a kód a zkus to znovu."
            #endif
        case .busy: "Zrovna běží jiné ověření. Dokonči ho a zkus to znovu."
        case .failed(let reason): "Ověření se nepovedlo. \(reason)"
        }
    }
}
