import RemoteKit
import UIKit

/// iOS se při čtení schránky ptá uživatele, proto ji aplikace sama nečte: text odsud se posílá
/// tlačítkem Vložit. Opačným směrem funguje schránka sama.
final class SystemPasteboard: LocalPasteboard {
    let changeCount = 0
    func plainText() -> String? { nil }
    func setPlainText(_ text: String) { UIPasteboard.general.string = text }
}
