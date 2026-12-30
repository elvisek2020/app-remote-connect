import RemoteKit
import RemoteSurface
import SwiftUI

struct TerminalScreen: View {
    let session: TerminalModel
    let close: () -> Void
    @AppStorage(TerminalFont.key) private var fontSize = TerminalFont.standard
    @State private var keyboard = TerminalKeyboard()

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()
            VStack(spacing: 0) {
                HStack(spacing: 4) {
                    Button("Odpojit", systemImage: "xmark", action: close)
                    Text(session.title ?? session.profile.displayName).lineLimit(1).truncationMode(.middle)
                        .font(.subheadline).foregroundStyle(.secondary).frame(maxWidth: .infinity)
                    FontSizeButtons()
                    KeyboardButton(keyboard: keyboard).disabled(session.phase != .connected)
                }
                .labelStyle(ControlLabel())
                .padding(.horizontal, 8)
                TerminalSurface(session: session, fontSize: fontSize, keyboard: keyboard) { UIPasteboard.general.string = $0 }
                    .accessibilityIdentifier("terminál")
                    .padding(.horizontal, 4)
            }
            SessionStatusView(session: session, connect: session.connect, close: close)
        }
        .environment(\.colorScheme, .dark)
        .noticeAlert(session)
        .sheet(item: .constant(session.pendingPrompt)) { PromptSheet(session: session, prompt: $0.prompt) }
        .onAppear { session.connect() }
        .onReceive(NotificationCenter.default.publisher(for: UIScene.willEnterForegroundNotification)) { _ in session.enterForeground() }
    }
}

/// Stav klávesnice drží jen tlačítko, aby její pohyb nepřekresloval celou obrazovku.
private struct KeyboardButton: View {
    let keyboard: TerminalKeyboard
    @State private var showsKeys = false

    var body: some View {
        Button("Klávesnice", systemImage: "keyboard") { if showsKeys { keyboard.hide() } else { keyboard.show() } }
            .onReceive(NotificationCenter.default.publisher(for: UIResponder.keyboardWillChangeFrameNotification)) { notification in
                guard let frame = notification.userInfo?[UIResponder.keyboardFrameEndUserInfoKey] as? CGRect,
                      let screen = notification.object as? UIScreen else { return }
                // S hardwarovou klávesnicí zbude na iPadu u okraje jen nízká lišta s Esc a šipkami.
                showsKeys = screen.bounds.maxY - frame.minY > 120
            }
    }
}
