import RemoteKit
import RemoteSurface
import SwiftUI

struct TerminalScreen: View {
    let session: TerminalModel
    let connect: () -> Void
    let close: () -> Void
    @AppStorage(TerminalFont.key) private var fontSize = TerminalFont.standard
    @State private var keyboard = TerminalKeyboard()

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()
            VStack(spacing: 0) {
                TerminalHeader(session: session, keyboard: keyboard, close: close)
                TerminalSurface(session: session, fontSize: fontSize, keyboard: keyboard) { UIPasteboard.general.string = $0 }
                    .accessibilityIdentifier("terminál")
                    .padding(.horizontal, 4)
                TerminalKeyBar(keyboard: keyboard, close: close)
            }
            SessionStatusView(session: session, connect: connect, close: close)
        }
        .environment(\.colorScheme, .dark)
        .noticeAlert(session)
        .sheet(item: .constant(session.pendingPrompt)) { PromptSheet(session: session, prompt: $0.prompt) }
        .onReceive(NotificationCenter.default.publisher(for: UIScene.willEnterForegroundNotification)) { _ in session.enterForeground() }
    }
}

/// Stav klávesnice čte jen záhlaví a lišta kláves, aby její pohyb nepřekresloval celou obrazovku.
private struct TerminalHeader: View {
    let session: TerminalModel
    let keyboard: TerminalKeyboard
    let close: () -> Void
    @Environment(\.horizontalSizeClass) private var horizontalSizeClass
    @Environment(\.verticalSizeClass) private var verticalSizeClass

    var body: some View {
        // Při psaní na ležícím iPhonu patří místo textu; zavření i skrytí klávesnice má lišta kláves.
        if verticalSizeClass != .compact || !keyboard.isActive {
            HStack(spacing: 4) {
                Button("Odpojit", systemImage: "xmark", action: close)
                Text(session.title ?? session.profile.displayName).lineLimit(1).truncationMode(.middle)
                    .font(.subheadline).foregroundStyle(.secondary).frame(maxWidth: .infinity)
                FontSizeButtons()
                Button("Klávesnice", systemImage: "keyboard") { if keyboard.isActive { keyboard.hide() } else { keyboard.show() } }
                    .disabled(session.phase != .connected)
            }
            // Na stojícím iPhonu je při psaní každý řádek textu dobrý.
            .labelStyle(ControlLabel(height: horizontalSizeClass == .compact && keyboard.isActive ? 34 : 40))
            .padding(.horizontal, 8)
        }
    }
}
