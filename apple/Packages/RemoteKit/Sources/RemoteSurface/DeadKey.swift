import RemoteKit
#if os(macOS)
import AppKit
import Carbon

/// Znaménko mrtvé klávesy. Událost klávesnice u ní nemá žádný znak, takže se na něj musí zeptat
/// rozložení klávesnice.
enum DeadKey {
    static func accent(for event: NSEvent) -> String? {
        guard event.type == .keyDown, event.characters?.isEmpty != false, event.modifierFlags.isDisjoint(with: [.command, .control]),
              let source = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue()
        else { return nil }
        return accent(keyCode: event.keyCode, shift: event.modifierFlags.contains(.shift), option: event.modifierFlags.contains(.option), layout: source)
    }

    static func accent(keyCode: UInt16, shift: Bool, option: Bool, layout: TISInputSource) -> String? {
        guard let property = TISGetInputSourceProperty(layout, kTISPropertyUnicodeKeyLayoutData) else { return nil }
        let data = Unmanaged<CFData>.fromOpaque(property).takeUnretainedValue() as Data
        return data.withUnsafeBytes { bytes in
            guard let table = bytes.baseAddress?.assumingMemoryBound(to: UCKeyboardLayout.self) else { return nil }
            var state: UInt32 = 0
            func press(_ keyCode: UInt16, _ modifiers: Int) -> String? {
                var characters = [UniChar](repeating: 0, count: 4)
                var length = 0
                let status = UCKeyTranslate(
                    table, keyCode, UInt16(kUCKeyActionDown), UInt32(modifiers >> 8 & 0xFF), UInt32(LMGetKbdType()),
                    0, &state, characters.count, &length, &characters
                )
                return status == noErr ? String(utf16CodeUnits: characters, count: length) : nil
            }
            // Mrtvá klávesa nic nenapíše a změní stav. Znaménko prozradí písmeno, které po ní vznikne;
            // samotné s mezerníkem bývá jiné, česká čárka se píše jako apostrof.
            guard press(keyCode, (shift ? shiftKey : 0) | (option ? optionKey : 0)) == "", state != 0 else { return nil }
            let pending = state
            for letter in [kVK_ANSI_A, kVK_ANSI_E, kVK_ANSI_U, kVK_ANSI_O, kVK_ANSI_C, kVK_ANSI_N, kVK_ANSI_S] {
                state = pending
                let scalars = Array((press(UInt16(letter), 0) ?? "").decomposedStringWithCanonicalMapping.unicodeScalars)
                if scalars.count == 2, let accent = accents[scalars[1].value] { return accent }
            }
            return nil
        }
    }

    /// Samostatná podoba skládacích znamének.
    private static let accents: [UInt32: String] = [
        0x300: "`", 0x301: "´", 0x302: "^", 0x303: "~", 0x306: "˘", 0x307: "˙", 0x308: "¨", 0x30A: "°", 0x30B: "˝", 0x30C: "ˇ",
        0x327: "¸", 0x328: "˛",
    ]
}
#else
import UIKit

/// Znaménko mrtvé klávesy na připojené klávesnici. UIKit ho nehlásí, proto podle jazyka a pozice.
enum DeadKey {
    static func accent(for key: UIKey, language: String?) -> String? {
        guard key.modifierFlags.isDisjoint(with: [.command, .control, .alternate]) else { return nil }
        return accent(for: key.keyCode, shift: key.modifierFlags.contains(.shift), language: language)
    }

    static func accent(for code: UIKeyboardHIDUsage, shift: Bool, language: String?) -> String? {
        switch (language?.prefix(2), code) {
        case ("cs", .keyboardEqualSign), ("sk", .keyboardEqualSign): shift ? "ˇ" : "´"
        case ("de", .keyboardEqualSign): shift ? "`" : "´"
        case ("de", .keyboardGraveAccentAndTilde): shift ? nil : "^"
        default: nil
        }
    }
}
#endif
