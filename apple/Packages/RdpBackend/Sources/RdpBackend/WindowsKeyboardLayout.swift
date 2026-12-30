import Foundation
import RemoteDesktopCore
#if os(macOS)
import Carbon
#else
import UIKit
#endif

/// Rozložení klávesnice, které se oznámí Windows. Text se posílá jako znaky, takže na něm záleží
/// hlavně u zkratek: Ctrl+Z musí být Z i tam, kde má klávesnice prohozené Y a Z.
public struct WindowsKeyboardLayout: Sendable, Hashable {
    var identifier: UInt32
    /// Písmena Y a Z jsou proti americké klávesnici prohozená (QWERTZ).
    var swapsYAndZ: Bool
    /// Kde jsou klávesy, které Windows berou jako mínus a plus, třeba pro Ctrl+plus.
    var minus: KeyCode { Self.isCentralEuropean(identifier) ? .slash : .hyphen }
    var plus: KeyCode {
        switch identifier & 0xFFFF {
        case 0x0405, 0x041B: .hyphen
        case 0x0407: .closeBracket
        default: .equal
        }
    }

    private static func isCentralEuropean(_ identifier: UInt32) -> Bool { [0x0405, 0x041B, 0x0407].contains(identifier & 0xFFFF) }

    static let us = WindowsKeyboardLayout(identifier: 0x0409, swapsYAndZ: false)

    /// Podle názvu rozložení macOS (`com.apple.keylayout.Czech`) nebo jazyka klávesnice iOS (`cs-CZ`).
    init(localName name: String) {
        let name = name.replacing("com.apple.keylayout.", with: "")
        switch name {
        case "Czech-QWERTY": self.init(identifier: 0x1_0405, swapsYAndZ: false)
        case "Slovak-QWERTY": self.init(identifier: 0x1_041B, swapsYAndZ: false)
        case _ where name == "Czech" || name.hasPrefix("cs"): self.init(identifier: 0x0405, swapsYAndZ: true)
        case _ where name == "Slovak" || name.hasPrefix("sk"): self.init(identifier: 0x041B, swapsYAndZ: true)
        case _ where name == "German" || name.hasPrefix("German-") || name == "de" || name.hasPrefix("de-"):
            self.init(identifier: 0x0407, swapsYAndZ: true)
        case _ where name.hasPrefix("British") || name == "en-GB": self.init(identifier: 0x0809, swapsYAndZ: false)
        default: self = .us
        }
    }

    init(identifier: UInt32, swapsYAndZ: Bool) {
        self.identifier = identifier
        self.swapsYAndZ = swapsYAndZ
    }

    @MainActor static func current() -> WindowsKeyboardLayout {
        #if os(macOS)
        guard let source = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue(),
              let property = TISGetInputSourceProperty(source, kTISPropertyInputSourceID)
        else { return .us }
        return WindowsKeyboardLayout(localName: Unmanaged<CFString>.fromOpaque(property).takeUnretainedValue() as String)
        #else
        return WindowsKeyboardLayout(localName: UITextInputMode.activeInputModes.first?.primaryLanguage ?? "")
        #endif
    }
}
