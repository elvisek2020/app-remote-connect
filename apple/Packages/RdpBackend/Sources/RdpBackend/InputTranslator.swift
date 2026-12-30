import Foundation
import RemoteDesktopCore

/// Jeden krok vstupu pro Windows.
enum RdpInput: Hashable {
    case key(Scancode, isDown: Bool)
    /// Jednotka UTF-16, kterou Windows vloží jako znak bez ohledu na rozložení klávesnice.
    case unicode(UInt16, isDown: Bool)
    case mouse(flags: UInt16, wheel: Int16, x: UInt16, y: UInt16)
    case extraButton(flags: UInt16, x: UInt16, y: UInt16)
}

/// Převádí události aplikace na vstup Windows a pamatuje si, co je na druhé straně stisknuté.
///
/// - Command funguje jako Ctrl, takže Cmd+C kopíruje. Pravý Command je klávesa Windows.
/// - Option je Alt. Když ale s klávesou skládá znak, který Mac na klávesnici má (Option+2 = @),
///   pošle se ten znak. S levým Option se neskládají písmena, aby zůstaly zkratky jako Alt+F.
/// - Text jde jako znaky, zkratky jako klávesy.
struct InputTranslator {
    var layout: WindowsKeyboardLayout
    /// Měřítko plochy Windows; podle něj se přepočítává posun trackpadem.
    var scale = 1.0

    /// Co která klávesa po stisku poslala a co se tedy s ní musí pustit.
    private var pressed: [KeyCode: [RdpInput]] = [:]
    /// Kolikrát je modifikátor stisknutý. Tentýž může držet lišta na obrazovce i klávesnice.
    private var modifierPresses: [KeyCode: Int] = [:]
    /// Kolik kláves drží tentýž kód: Ctrl drží Control i Command.
    private var holders: [Scancode: Int] = [:]
    /// Držené klávesy Option.
    private var options: Set<KeyCode> = []
    /// Alt se posílá až s klávesou, ke které patří. Samotný stisk a uvolnění by ve Windows otevřel nabídku.
    private var isAltDown = false
    private var optionWasUsed = false
    /// Po klávese Windows přišla další. Samotná by po uvolnění otevřela nabídku Start.
    private var windowsKeyWasUsed = false
    /// Mrtvá klávesa čekající na písmeno. Windows ji se znakem samy nespojí.
    private var accent: Character?

    private var buttons: PointerButtons = []
    private var position: (x: UInt16, y: UInt16)?
    private var wheel = (x: 0.0, y: 0.0)

    init(layout: WindowsKeyboardLayout) { self.layout = layout }

    mutating func translate(_ event: InputEvent) -> [RdpInput] {
        switch event {
        case .key(let event): key(event)
        case .text(let text): compose(text).flatMap(Self.type)
        case .pointer(let event): pointer(event)
        case .scroll(let event): scroll(event)
        case .releaseAll: releaseAll()
        case .gesture, .touch: []
        }
    }

    // MARK: Klávesnice

    private mutating func key(_ event: KeyEvent) -> [RdpInput] {
        guard let key = event.key else {
            return event.phase == .down ? compose(event.characters ?? "").flatMap(Self.type) : []
        }
        if key.modifier != nil, !event.isRepeat {
            let presses = max(0, modifierPresses[key, default: 0] + (event.phase == .down ? 1 : -1))
            modifierPresses[key] = presses
            if event.phase == .up, presses > 0 { return [] }
        }
        if key == .leftOption || key == .rightOption { return option(key, isDown: event.phase == .down) }
        if event.phase == .up {
            return (pressed.removeValue(forKey: key) ?? []).reversed().flatMap { release($0) }
        }
        if let held = pressed[key] {
            // Opakování podržené klávesy; druhý stisk bez uvolnění se zahodí.
            return event.isRepeat && key.modifier == nil ? held : []
        }
        if let modifier = Self.modifierScancode(key) {
            pressed[key] = [.key(modifier, isDown: true)]
            holders[modifier, default: 0] += 1
            if key == .rightCommand { windowsKeyWasUsed = false }
            return holders[modifier] == 1 ? [.key(modifier, isDown: true)] : []
        }

        windowsKeyWasUsed = true

        if let accent = Self.deadKey(event) {
            if !options.isEmpty { optionWasUsed = true }
            // Druhá mrtvá klávesa za sebou napíše tu první.
            defer { self.accent = accent }
            return self.accent.map(Self.type) ?? []
        }
        if key == .space, let accent {
            self.accent = nil
            return Self.type(accent)
        }
        if let text = text(for: event, key: key).map({ compose($0) }) {
            if !options.isEmpty { optionWasUsed = true }
            let units: [RdpInput] = text.utf16.map { .unicode($0, isDown: true) }
            pressed[key] = units
            return units
        }
        accent = nil
        guard let scancode = Scancode(position(for: event, key: key)) else { return [] }
        pressed[key] = [.key(scancode, isDown: true)]
        holders[scancode, default: 0] += 1
        return pressAlt() + [.key(scancode, isDown: true)]
    }

    /// Mrtvé klávesy a znaménka, která přidávají k písmenu.
    private static let accents: [Character: Unicode.Scalar] = [
        "´": "\u{301}", "ˇ": "\u{30C}", "¨": "\u{308}", "°": "\u{30A}", "˚": "\u{30A}", "^": "\u{302}", "ˆ": "\u{302}",
        "`": "\u{300}", "~": "\u{303}", "˜": "\u{303}", "˝": "\u{30B}", "˛": "\u{328}", "¸": "\u{327}", "˘": "\u{306}", "˙": "\u{307}",
    ]

    /// Znaménko mrtvé klávesy. Poznají se podle toho, že samy nic nenapíšou.
    private static func deadKey(_ event: KeyEvent) -> Character? {
        guard event.characters == nil, !event.modifiers.hasControl, !event.modifiers.hasCommand,
              let accent = event.charactersIgnoringModifiers?.first, event.charactersIgnoringModifiers?.count == 1, accents[accent] != nil
        else { return nil }
        return accent
    }

    /// Spojí čekající znaménko s prvním písmenem. Když takové písmeno není, napíše je za sebou.
    private mutating func compose(_ text: String) -> String {
        guard let accent, let mark = Self.accents[accent], let first = text.first else { return text }
        self.accent = nil
        // Písmeno, které už znaménko má, složil systém sám.
        if String(first).decomposedStringWithCanonicalMapping.unicodeScalars.count > 1 { return text }
        let composed = (String(first) + String(mark)).precomposedStringWithCanonicalMapping
        guard composed.unicodeScalars.count == 1 else { return String(accent) + text }
        return composed + text.dropFirst()
    }

    /// Znak, který má klávesa napsat, nebo `nil`, když jde o zkratku nebo klávesu bez znaku.
    private func text(for event: KeyEvent, key: KeyCode) -> String? {
        // Mezerník mačká tlačítka v dialozích, a to jako znak neumí.
        guard let text = event.characters, !text.isEmpty, key != .space || !options.isEmpty,
              !event.modifiers.hasControl, !event.modifiers.hasCommand
        else { return nil }
        guard !options.isEmpty else { return text }
        if isAltDown { return nil }
        let base = event.charactersIgnoringModifiers?.lowercased()
        guard text.lowercased() != base, key != .space else { return nil }
        let isLetter = base.map { $0.count == 1 && ("a"..."z").contains($0) } ?? false
        return isLetter && !options.contains(.rightOption) ? nil : text
    }

    /// Klávesa, na které má druhá strana totéž písmeno nebo znaménko. Jinak rozhoduje pozice.
    private func position(for event: KeyEvent, key: KeyCode) -> KeyCode {
        switch event.charactersIgnoringModifiers {
        case "-": return layout.minus
        // Zkratka psaná na obrazovce přichází s pozicí z americké klávesnice.
        case "=" where key == .equal, "+" where key == .equal: return layout.plus
        default: break
        }
        guard let letter = event.charactersIgnoringModifiers?.lowercased().unicodeScalars.first,
              event.charactersIgnoringModifiers?.unicodeScalars.count == 1, ("a"..."z").contains(letter)
        else { return key }
        let position = KeyCode(rawValue: UInt16(letter.value - 0x61) + KeyCode.a.rawValue)
        guard layout.swapsYAndZ else { return position }
        return position == .y ? .z : position == .z ? .y : position
    }

    private static func modifierScancode(_ key: KeyCode) -> Scancode? {
        switch key {
        case .leftControl, .leftCommand: .control
        case .rightControl: Scancode(code: 0x1D, isExtended: true)
        case .rightCommand: Scancode(code: 0x5B, isExtended: true)
        case .leftShift, .rightShift: Scancode(key)
        default: nil
        }
    }

    private mutating func option(_ key: KeyCode, isDown: Bool) -> [RdpInput] {
        if isDown {
            if options.isEmpty { optionWasUsed = false }
            options.insert(key)
            return []
        }
        guard options.remove(key) != nil, options.isEmpty else { return [] }
        if isAltDown {
            isAltDown = false
            return [.key(.alt, isDown: false)]
        }
        // Samotný Option otevře nabídku okna, jako Alt na klávesnici Windows.
        return optionWasUsed ? [] : [.key(.alt, isDown: true), .key(.alt, isDown: false)]
    }

    private mutating func pressAlt() -> [RdpInput] {
        guard !options.isEmpty, !isAltDown else { return [] }
        isAltDown = true
        return [.key(.alt, isDown: true)]
    }

    private mutating func release(_ input: RdpInput) -> [RdpInput] {
        switch input {
        case .key(let scancode, _):
            let count = (holders[scancode] ?? 1) - 1
            holders[scancode] = count > 0 ? count : nil
            return count > 0 ? [] : [.key(scancode, isDown: false)]
        case .unicode(let unit, _): return [.unicode(unit, isDown: false)]
        case .mouse, .extraButton: return []
        }
    }

    private static func type(_ character: Character) -> [RdpInput] {
        let special: Scancode? = switch character {
        case "\n", "\r", "\r\n": .enter
        case "\t": .tab
        default: nil
        }
        if let special { return [.key(special, isDown: true), .key(special, isDown: false)] }
        return String(character).utf16.flatMap { [.unicode($0, isDown: true), .unicode($0, isDown: false)] }
    }

    // MARK: Myš

    private enum Flags {
        static let verticalWheel: UInt16 = 0x0200, horizontalWheel: UInt16 = 0x0400
        static let move: UInt16 = 0x0800, down: UInt16 = 0x8000
        static let buttons: [(PointerButtons, UInt16)] = [(.primary, 0x1000), (.secondary, 0x2000), (.middle, 0x4000)]
        static let extra: [(PointerButtons, UInt16)] = [(.back, 0x0001), (.forward, 0x0002)]
    }

    private static func coordinate(_ value: Double) -> UInt16 {
        value.isFinite ? UInt16(min(max(value, 0), Double(UInt16.max))) : 0
    }

    private mutating func move(to point: PixelPoint) -> [RdpInput] {
        let next = (x: Self.coordinate(point.x), y: Self.coordinate(point.y))
        if let position, position == next { return [] }
        position = next
        return [.mouse(flags: Flags.move, wheel: 0, x: next.x, y: next.y)]
    }

    private mutating func pointer(_ event: PointerEvent) -> [RdpInput] {
        var steps = move(to: event.position)
        if !event.buttons.subtracting(buttons).isEmpty {
            steps += pressAlt()
            windowsKeyWasUsed = true
        }
        return steps + setButtons(event.buttons)
    }

    private mutating func setButtons(_ next: PointerButtons) -> [RdpInput] {
        guard let position else { return [] }
        var steps: [RdpInput] = []
        for isDown in [false, true] {
            let changed = isDown ? next.subtracting(buttons) : buttons.subtracting(next)
            let state = isDown ? Flags.down : 0
            for (button, flag) in Flags.buttons where changed.contains(button) {
                steps.append(.mouse(flags: flag | state, wheel: 0, x: position.x, y: position.y))
            }
            for (button, flag) in Flags.extra where changed.contains(button) {
                steps.append(.extraButton(flags: flag | state, x: position.x, y: position.y))
            }
        }
        buttons = next
        return steps
    }

    /// Jeden zub kolečka je 120 jednotek. Trackpad posouvá obsah o skutečnou vzdálenost, zhruba
    /// 50 bodů na zub; drobné kroky se sčítají, protože některé programy malé hodnoty zahazují.
    private mutating func scroll(_ event: ScrollEvent) -> [RdpInput] {
        guard event.deltaX.isFinite, event.deltaY.isFinite else { return [] }
        var steps = move(to: event.position)
        if event.phase == .began { wheel = (0, 0) }
        let units = event.isPrecise ? 120 / (50 * scale) : 120
        wheel.y += event.deltaY * units
        // Kladné deltaX posouvá obsah doprava, kladné vodorovné kolečko naopak.
        wheel.x -= event.deltaX * units
        let smallest = 30.0
        for (value, flag) in [(wheel.y, Flags.verticalWheel), (wheel.x, Flags.horizontalWheel)] {
            var remaining = min(max(value, -1200), 1200)
            while abs(remaining) >= smallest, let position {
                let step = min(max(remaining, -240), 240).rounded(.towardZero)
                steps += pressAlt()
                steps.append(.mouse(flags: flag, wheel: Int16(step), x: position.x, y: position.y))
                remaining -= step
            }
            if flag == Flags.verticalWheel { wheel.y = remaining } else { wheel.x = remaining }
        }
        return steps
    }

    // MARK: Uvolnění

    private mutating func releaseAll() -> [RdpInput] {
        var steps = setButtons([])
        // Ctrl mezi stiskem a uvolněním klávesy Windows zabrání otevření nabídky Start.
        if pressed[.rightCommand] != nil, !windowsKeyWasUsed, holders[.control] == nil {
            steps += [.key(.control, isDown: true), .key(.control, isDown: false)]
        }
        // Nejdřív obyčejné klávesy, modifikátory až po nich.
        let keys = pressed.keys.sorted { ($0.modifier != nil ? 1 : 0, $0.rawValue) < ($1.modifier != nil ? 1 : 0, $1.rawValue) }
        for key in keys { steps += (pressed.removeValue(forKey: key) ?? []).reversed().flatMap { release($0) } }
        if isAltDown { steps.append(.key(.alt, isDown: false)) }
        isAltDown = false
        options = []
        modifierPresses = [:]
        accent = nil
        wheel = (0, 0)
        return steps
    }
}
