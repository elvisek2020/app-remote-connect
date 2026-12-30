import RemoteKit
import RemoteSurface
import SwiftUI

struct TerminalScreen: View {
    let session: TerminalModel
    let close: () -> Void
    @AppStorage(TerminalFont.key) private var fontSize = TerminalFont.standard

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()
            VStack(spacing: 0) {
                HStack(spacing: 4) {
                    Button("Odpojit", systemImage: "xmark", action: close)
                    Text(session.title ?? session.profile.displayName).lineLimit(1).truncationMode(.middle)
                        .font(.subheadline).foregroundStyle(.secondary).frame(maxWidth: .infinity)
                    FontSizeButtons()
                }
                .labelStyle(ControlLabel())
                .padding(.horizontal, 8)
                TerminalSurface(session: session, fontSize: fontSize) { UIPasteboard.general.string = $0 }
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
