import RemoteDesktopCore
import RemoteDesktopInteraction
import RemoteKit
import RemoteSurface
import SwiftUI

/// Klávesy, které softwarová klávesnice nemá. Modifikátor platí po klepnutí pro další klávesu, po
/// druhém klepnutí zůstane zapnutý.
struct KeyBar: View {
    let session: SessionModel
    let hide: () -> Void
    let close: () -> Void

    private static let functionKeys: [KeyCode] = [.f1, .f2, .f3, .f4, .f5, .f6, .f7, .f8, .f9, .f10, .f11, .f12]

    var body: some View {
        KeyStrip(hide: hide, close: close) {
            key("esc", "Escape", .escape)
            if session.profile.kind == .windows {
                modifier(.control, "Control", label: "Ctrl")
                modifier(.option, "Alt", label: "Alt")
                modifier(.shift, "Shift")
                // Klávesu Windows zastupuje pravý Command.
                key("Win", "Klávesa Windows", .rightCommand)
            } else {
                modifier(.control, "Control")
                modifier(.option, "Option")
                modifier(.shift, "Shift")
                modifier(.command, "Command")
            }
            key("⇥", "Tabulátor", .tab)
            key("←", "Šipka vlevo", .leftArrow, repeats: true)
            key("↑", "Šipka nahoru", .upArrow, repeats: true)
            key("↓", "Šipka dolů", .downArrow, repeats: true)
            key("→", "Šipka vpravo", .rightArrow, repeats: true)
            key("⌦", "Smazat vpřed", .deleteForward, repeats: true)
            FunctionKeyMenu { session.tapKey(Self.functionKeys[$0 - 1]) }
        }
    }

    private func key(_ label: String, _ name: String, _ code: KeyCode, repeats: Bool = false) -> some View {
        BarKey(label: Text(label), name: name, repeats: repeats, release: session.releaseHeldKey) { session.tapKey(code, isRepeat: $0) }
    }

    private func modifier(_ modifier: ModifierLatch.Modifier, _ name: String, label: String? = nil) -> some View {
        ModifierKey(label: label ?? modifier.symbol, name: name, state: session.latch.state(of: modifier)) { session.tapModifier(modifier) }
    }
}

/// Totéž pro terminál.
struct TerminalKeyBar: View {
    let keyboard: TerminalKeyboard
    let close: () -> Void

    var body: some View {
        if keyboard.isActive {
            KeyStrip(hide: keyboard.hide, close: close) {
                key("esc", "Escape", .escape)
                ModifierKey(label: "ctrl", name: "Control", state: keyboard.control, action: keyboard.tapControl)
                key("⇥", "Tabulátor", .tab)
                key("←", "Šipka vlevo", .left, repeats: true)
                key("↑", "Šipka nahoru", .up, repeats: true)
                key("↓", "Šipka dolů", .down, repeats: true)
                key("→", "Šipka vpravo", .right, repeats: true)
                key("~", "Vlnovka", .text("~"))
                key("|", "Svislá čára", .text("|"))
                key("/", "Lomítko", .text("/"))
                key("-", "Pomlčka", .text("-"))
                FunctionKeyMenu { keyboard.tap(.function($0)) }
                // Bez toho by v programu, který si řekl o myš, nešel prstem vybrat text.
                BarKey(label: Text(Image(systemName: "hand.draw")), name: "Dotyk vybírá text", isOn: keyboard.selectsByTouch) { _ in
                    keyboard.selectsByTouch.toggle()
                }
                .accessibilityValue(keyboard.selectsByTouch ? "Zapnuto" : "Vypnuto")
            }
        }
    }

    private func key(_ label: String, _ name: String, _ key: TerminalKey, repeats: Bool = false) -> some View {
        BarKey(label: Text(label), name: name, repeats: repeats, release: keyboard.releaseHeldKey) { keyboard.tap(key, isRepeat: $0) }
    }
}

/// Lišta kláves nad klávesnicí. Má v rozvržení vlastní místo, takže obsah nikdy nezakryje.
private struct KeyStrip<Keys: View>: View {
    let hide: () -> Void
    let close: () -> Void
    @ViewBuilder let keys: Keys
    @Environment(\.verticalSizeClass) private var verticalSizeClass

    var body: some View {
        HStack(spacing: 0) {
            // Na ležícím iPhonu zastupuje i horní ovládání, které by ubíralo místo obsahu.
            if verticalSizeClass == .compact {
                BarKey(label: Text(Image(systemName: "xmark")), name: "Odpojit", isPlain: true) { _ in close() }
                Divider().frame(height: 20).padding(.horizontal, 6)
            }
            ScrollView(.horizontal) { HStack(spacing: 0) { keys }.padding(.horizontal, 2) }
                .scrollIndicators(.hidden)
                .scrollBounceBehavior(.basedOnSize, axes: .horizontal)
            BarKey(label: Text(Image(systemName: "keyboard.chevron.compact.down")), name: "Skrýt klávesnici", isPlain: true) { _ in hide() }
        }
        .buttonStyle(KeyStyle())
        .dynamicTypeSize(...DynamicTypeSize.xLarge)
        .background(.regularMaterial)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("lista")
    }
}

private struct BarKey: View {
    let label: Text
    let name: String
    var isOn = false
    var isPlain = false
    /// Držená klávesa se opakuje jako na skutečné klávesnici.
    var repeats = false
    /// Uživatel pustil klávesu, která se opakovala.
    var release: () -> Void = {}
    /// Dostane true, když je klávesa pořád držená.
    let action: (Bool) -> Void
    @State private var isHeld = false
    @State private var didRepeat = false

    var body: some View {
        // Puštění po opakování už další stisk nepřidá.
        Button { if didRepeat { finishRepeating() } else { action(false) } } label: { KeyCap(label: label, isOn: isOn, isPlain: isPlain) }
            .buttonStyle(KeyStyle {
                // Hned, ne až v úloze: krátké ťuknutí by ji předběhlo a ztratilo se.
                if $0, didRepeat { finishRepeating() }
                isHeld = $0
            })
            .task(id: isHeld) {
                guard repeats else { return }
                guard isHeld else {
                    // Když prst sjede mimo klávesu, akce tlačítka se nezavolá. Jinak má přednost.
                    try? await Task.sleep(for: .milliseconds(50))
                    if !Task.isCancelled, didRepeat { finishRepeating() }
                    return
                }
                try? await Task.sleep(for: .milliseconds(400))
                while !Task.isCancelled {
                    didRepeat = true
                    action(true)
                    try? await Task.sleep(for: .milliseconds(80))
                }
            }
            .accessibilityLabel(name)
            .accessibilityIdentifier("lista.\(name)")
    }

    private func finishRepeating() {
        didRepeat = false
        release()
    }
}

private struct KeyStyle: ButtonStyle {
    var hold: (Bool) -> Void = { _ in }

    func makeBody(configuration: Configuration) -> some View {
        configuration.label.opacity(configuration.isPressed ? 0.6 : 1)
            .onChange(of: configuration.isPressed) { hold(configuration.isPressed) }
    }
}

private struct ModifierKey: View {
    let label: String
    let name: String
    let state: ModifierLatch.State
    let action: () -> Void

    var body: some View {
        Button(action: action) { KeyCap(label: Text(label), isOn: state != .off, isLocked: state == .locked) }
            .accessibilityLabel(name)
            .accessibilityIdentifier("lista.\(name)")
            .accessibilityValue(state == .off ? "Vypnuto" : state == .locked ? "Zamčeno" : "Pro další klávesu")
    }
}

private struct FunctionKeyMenu: View {
    let tap: (Int) -> Void

    var body: some View {
        Menu {
            ForEach(1...12, id: \.self) { number in Button("F\(number)") { tap(number) } }
        } label: { KeyCap(label: Text("F1–12")) }
            .accessibilityLabel("Funkční klávesy")
            .accessibilityIdentifier("lista.Funkční klávesy")
    }
}

/// Vzhled klávesy. Mezery kolem patří k dotykové ploše, ta tak sahá přes celou výšku lišty.
private struct KeyCap: View {
    let label: Text
    var isOn = false
    var isLocked = false
    var isPlain = false
    @Environment(\.horizontalSizeClass) private var horizontalSizeClass
    @Environment(\.verticalSizeClass) private var verticalSizeClass

    var body: some View {
        // Na iPhonu je potřeba každý bod výšky a na výšku se musí vejít všechny běžné klávesy vedle sebe.
        let isNarrow = horizontalSizeClass == .compact && verticalSizeClass != .compact
        let isCompact = isNarrow || verticalSizeClass == .compact
        label
            .font((isCompact ? Font.callout : .body).weight(.medium))
            .foregroundStyle(isOn ? AnyShapeStyle(.black) : AnyShapeStyle(.primary))
            .fixedSize()
            .frame(minWidth: isNarrow ? 21 : 28)
            .padding(.horizontal, isNarrow ? 3 : 4)
            .frame(height: isCompact ? 32 : 36)
            .background(isOn ? AnyShapeStyle(.white) : isPlain ? AnyShapeStyle(.clear) : AnyShapeStyle(.quaternary), in: .rect(cornerRadius: 8))
            .overlay(alignment: .bottom) {
                if isLocked { Capsule().fill(.black).frame(width: 16, height: 2).padding(.bottom, 3) }
            }
            .padding(.horizontal, isNarrow ? 2 : 2.5)
            .padding(.vertical, isCompact ? 2 : 4)
            .contentShape(.rect)
    }
}
