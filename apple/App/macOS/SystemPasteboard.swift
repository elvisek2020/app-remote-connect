import AppKit
import RemoteKit

final class SystemPasteboard: LocalPasteboard {
    private let pasteboard = NSPasteboard.general
    /// Značky, kterými správci hesel označují obsah, jenž se nemá šířit.
    private static let concealed: Set<NSPasteboard.PasteboardType> = [
        .init("org.nspasteboard.ConcealedType"), .init("org.nspasteboard.TransientType"),
    ]

    var changeCount: Int { pasteboard.changeCount }

    func plainText() -> String? {
        guard Self.concealed.isDisjoint(with: pasteboard.types ?? []) else { return nil }
        return pasteboard.string(forType: .string)
    }

    func setPlainText(_ text: String) {
        pasteboard.clearContents()
        pasteboard.setString(text, forType: .string)
    }
}
