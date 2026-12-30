import RemoteDesktopCore
import RemoteDesktopInteraction
import RemoteKit
import SwiftUI

/// Klávesy, které softwarová klávesnice nemá. Modifikátor platí po klepnutí pro další klávesu, po
/// druhém klepnutí zůstane zapnutý.
struct KeyBar: View {
    let session: SessionModel

    private static let functionKeys: [KeyCode] = [.f1, .f2, .f3, .f4, .f5, .f6, .f7, .f8, .f9, .f10, .f11, .f12]

    var body: some View {
        ScrollView(.horizontal) {
            HStack(spacing: 6) {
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
                key("←", "Šipka vlevo", .leftArrow)
                key("↑", "Šipka nahoru", .upArrow)
                key("↓", "Šipka dolů", .downArrow)
                key("→", "Šipka vpravo", .rightArrow)
                key("⌦", "Smazat vpřed", .deleteForward)
                Menu {
                    ForEach(Array(Self.functionKeys.enumerated()), id: \.offset) { index, code in
                        Button("F\(index + 1)") { session.tapKey(code) }
                    }
                } label: { cap("F1–12", isOn: false) }
            }
            .padding(.horizontal, 8)
            .buttonStyle(.plain)
        }
        .scrollIndicators(.hidden)
        .padding(.vertical, 6)
        .background(.regularMaterial)
    }

    private func key(_ label: String, _ name: String, _ code: KeyCode) -> some View {
        Button { session.tapKey(code) } label: { cap(label, isOn: false) }.accessibilityLabel(name)
            .accessibilityIdentifier("lista.\(name)")
    }

    private func modifier(_ modifier: ModifierLatch.Modifier, _ name: String, label: String? = nil) -> some View {
        let state = session.latch.state(of: modifier)
        return Button { session.tapModifier(modifier) } label: {
            cap(label ?? modifier.symbol, isOn: state != .off).overlay(alignment: .bottom) {
                if state == .locked { Capsule().frame(width: 16, height: 2).padding(.bottom, 4) }
            }
        }
        .accessibilityLabel(name)
        .accessibilityIdentifier("lista.\(name)")
        .accessibilityValue(state == .off ? "Vypnuto" : state == .locked ? "Zamčeno" : "Pro další klávesu")
    }

    private func cap(_ label: String, isOn: Bool) -> some View {
        Text(label)
            .font(.body.weight(.medium))
            .foregroundStyle(isOn ? AnyShapeStyle(.black) : AnyShapeStyle(.primary))
            .frame(minWidth: 44, minHeight: 40)
            .padding(.horizontal, 4)
            .background(isOn ? AnyShapeStyle(.white) : AnyShapeStyle(.quaternary), in: .rect(cornerRadius: 8))
    }
}
