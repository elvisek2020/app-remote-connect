import RemoteDesktopCore
import Testing
@testable import RdpBackend

struct InputTranslatorTests {
    var translator = InputTranslator(layout: .us)

    private mutating func key(_ key: KeyCode, _ phase: KeyEvent.Phase, _ text: String? = nil, base: String? = nil, _ modifiers: KeyModifiers = [], isRepeat: Bool = false) -> [RdpInput] {
        translator.translate(.key(KeyEvent(key: key, characters: text, charactersIgnoringModifiers: base ?? text, modifiers: modifiers, phase: phase, isRepeat: isRepeat)))
    }

    private func down(_ code: UInt8, _ isExtended: Bool = false) -> RdpInput { .key(Scancode(code: code, isExtended: isExtended), isDown: true) }
    private func up(_ code: UInt8, _ isExtended: Bool = false) -> RdpInput { .key(Scancode(code: code, isExtended: isExtended), isDown: false) }
    private func unit(_ text: String) -> UInt16 { text.utf16.first! }

    @Test mutating func textIsSentAsCharacters() {
        #expect(key(.digit5, .down, "ř") == [.unicode(unit("ř"), isDown: true)])
        #expect(key(.digit5, .down, "ř", isRepeat: true) == [.unicode(unit("ř"), isDown: true)])
        #expect(key(.digit5, .down, "ř") == [])
        #expect(key(.digit5, .up, "ř") == [.unicode(unit("ř"), isDown: false)])
        #expect(translator.translate(.text("a\n")) == [.unicode(97, isDown: true), .unicode(97, isDown: false), down(0x1C), up(0x1C)])
        #expect(translator.translate(.text("😀")).count == 4)
    }

    @Test mutating func commandActsAsControl() {
        #expect(key(.leftCommand, .down) == [down(0x1D)])
        #expect(key(.c, .down, "c", .leftCommand) == [down(0x2E)])
        #expect(key(.c, .up, "c", .leftCommand) == [up(0x2E)])
        // Control drží Ctrl dál, i když se Command pustí.
        #expect(key(.leftControl, .down) == [])
        #expect(key(.leftCommand, .up) == [])
        #expect(key(.leftControl, .up) == [up(0x1D)])
        #expect(key(.rightCommand, .down) == [down(0x5B, true)])
    }

    @Test mutating func undoIsTheLetterZOnQwertz() {
        translator.layout = WindowsKeyboardLayout(localName: "com.apple.keylayout.Czech")
        _ = key(.leftCommand, .down)
        // Na české klávesnici Macu je Z na místě amerického Y; Windows s českým rozložením také.
        #expect(key(.y, .down, "z", .leftCommand) == [down(0x15)])
        translator.layout = .us
        #expect(key(.b, .down, "z", .leftCommand) == [down(0x2C)])
    }

    @Test mutating func optionIsAltForShortcuts() {
        #expect(key(.leftOption, .down) == [])
        #expect(key(.tab, .down, nil, .leftOption) == [down(0x38), down(0x0F)])
        #expect(key(.tab, .up, nil, .leftOption) == [up(0x0F)])
        #expect(key(.tab, .down, nil, .leftOption) == [down(0x0F)])
        _ = key(.tab, .up, nil, .leftOption)
        #expect(key(.leftOption, .up) == [up(0x38)])
        _ = key(.leftOption, .down)
        #expect(key(.f, .down, "ƒ", base: "f", .leftOption) == [down(0x38), down(0x21)])
    }

    @Test mutating func optionComposesCharacters() {
        _ = key(.leftOption, .down)
        #expect(key(.digit2, .down, "@", base: "ě", .leftOption) == [.unicode(unit("@"), isDown: true)])
        #expect(key(.digit2, .up, "@", base: "ě", .leftOption) == [.unicode(unit("@"), isDown: false)])
        // Alt se vůbec neposlal, takže se ve Windows neotevře nabídka.
        #expect(key(.leftOption, .up) == [])
        _ = key(.rightOption, .down)
        #expect(key(.f, .down, "ƒ", base: "f", .rightOption) == [.unicode(unit("ƒ"), isDown: true)])
    }

    @Test mutating func optionAloneOpensTheMenu() {
        _ = key(.leftOption, .down)
        #expect(key(.leftOption, .up) == [down(0x38), up(0x38)])
    }

    @Test mutating func spaceIsAKey() {
        #expect(key(.space, .down, " ") == [down(0x39)])
    }

    @Test mutating func releaseAllLeavesNothingHeld() {
        var held: Set<RdpInput> = []
        var steps: [RdpInput] = []
        steps += key(.leftCommand, .down) + key(.leftShift, .down) + key(.leftOption, .down)
        steps += key(.tab, .down, nil, [.leftOption, .leftCommand]) + key(.a, .down, "a", .leftCommand)
        steps += translator.translate(.pointer(PointerEvent(display: DisplayID(1), position: PixelPoint(x: 5, y: 5), buttons: [.primary, .back], layoutGeneration: 1)))
        steps += translator.translate(.releaseAll)
        for step in steps {
            switch step {
            case .key(let code, let isDown): if isDown { held.insert(.key(code, isDown: true)) } else { held.remove(.key(code, isDown: true)) }
            case .mouse(let flags, _, _, _) where flags & 0x7000 != 0, .extraButton(let flags, _, _):
                let button = RdpInput.mouse(flags: flags & 0x7FFF, wheel: 0, x: 0, y: 0)
                if flags & 0x8000 != 0 { held.insert(button) } else { held.remove(button) }
            default: break
            }
        }
        #expect(held.isEmpty)
        #expect(translator.translate(.releaseAll).isEmpty)
    }

    @Test mutating func mouse() {
        let press = PointerEvent(display: DisplayID(1), position: PixelPoint(x: 10.7, y: 20), buttons: .primary, layoutGeneration: 1)
        #expect(translator.translate(.pointer(press)) == [.mouse(flags: 0x0800, wheel: 0, x: 10, y: 20), .mouse(flags: 0x9000, wheel: 0, x: 10, y: 20)])
        #expect(translator.translate(.pointer(press)) == [])
        var release = press
        release.buttons = []
        #expect(translator.translate(.pointer(release)) == [.mouse(flags: 0x1000, wheel: 0, x: 10, y: 20)])
    }

    @Test mutating func scrolling() {
        func step(_ dx: Double, _ dy: Double, _ isPrecise: Bool) -> InputEvent {
            .scroll(ScrollEvent(display: DisplayID(1), position: .zero, deltaX: dx, deltaY: dy, isPrecise: isPrecise, layoutGeneration: 1))
        }
        _ = translator.translate(step(0, 0, true))
        // Obsah dolů je kolečko nahoru, tedy kladné.
        #expect(translator.translate(step(0, 1, false)) == [.mouse(flags: 0x0200, wheel: 120, x: 0, y: 0)])
        #expect(translator.translate(step(0, -1, false)) == [.mouse(flags: 0x0200, wheel: -120, x: 0, y: 0)])
        #expect(translator.translate(step(1, 0, false)) == [.mouse(flags: 0x0400, wheel: -120, x: 0, y: 0)])
        // Malé kroky se sečtou.
        #expect(translator.translate(step(0, 6.25, true)) == [])
        #expect(translator.translate(step(0, 6.25, true)) == [.mouse(flags: 0x0200, wheel: 30, x: 0, y: 0)])
    }

    /// Mrtvá klávesa přijde bez znaku, jen se znaménkem.
    private mutating func dead(_ accent: String) -> [RdpInput] {
        let event = KeyEvent(key: .equal, charactersIgnoringModifiers: accent, phase: .down)
        var up = event
        up.phase = .up
        return translator.translate(.key(event)) + translator.translate(.key(up))
    }

    @Test mutating func deadKeysComposeCzechLetters() {
        for (accent, letter, result) in [("ˇ", "d", "ď"), ("´", "o", "ó"), ("ˇ", "N", "Ň"), ("°", "u", "ů"), ("¨", "u", "ü")] {
            #expect(dead(accent) == [])
            #expect(key(.d, .down, letter) == [.unicode(unit(result), isDown: true)])
            #expect(key(.d, .up, letter) == [.unicode(unit(result), isDown: false)])
        }
        // Bez písmene, ke kterému patří, se napíše zvlášť.
        _ = dead("ˇ")
        #expect(key(.d, .down, "x") == [.unicode(unit("ˇ"), isDown: true), .unicode(unit("x"), isDown: true)])
        _ = key(.d, .up)
        _ = dead("ˇ")
        #expect(key(.space, .down, " ") == [.unicode(unit("ˇ"), isDown: true), .unicode(unit("ˇ"), isDown: false)])
        // Co složil systém, se neskládá podruhé.
        _ = dead("ˇ")
        #expect(key(.d, .down, "ď") == [.unicode(unit("ď"), isDown: true)])
    }

    @Test mutating func aModifierHeldTwiceIsReleasedOnce() {
        #expect(key(.leftControl, .down) == [down(0x1D)])
        #expect(key(.leftControl, .down) == [])
        #expect(key(.leftControl, .up) == [])
        #expect(key(.leftControl, .up) == [up(0x1D)])
    }

    @Test mutating func losingFocusDoesNotOpenMenus() {
        _ = key(.rightCommand, .down)
        #expect(translator.translate(.releaseAll) == [down(0x1D), up(0x1D), up(0x5B, true)])
        #expect(key(.rightCommand, .up) == [])
        _ = key(.leftOption, .down)
        #expect(translator.translate(.releaseAll) == [])
        #expect(key(.leftOption, .up) == [])
        // Vědomé stisknutí klávesy Windows nabídku Start otevře.
        #expect(key(.rightCommand, .down) + key(.rightCommand, .up) == [down(0x5B, true), up(0x5B, true)])
    }

    @Test mutating func zoomShortcutsOnTheCzechLayout() {
        translator.layout = WindowsKeyboardLayout(localName: "cs-CZ")
        _ = key(.leftControl, .down)
        #expect(key(.hyphen, .down, "-", .leftControl) == [down(0x35)])
        #expect(key(.equal, .down, "+", .leftControl) == [down(0x0C)])
    }
}
