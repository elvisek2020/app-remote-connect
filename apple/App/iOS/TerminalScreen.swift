import RemoteKit
import RemoteSurface
import SwiftUI

struct TerminalScreen: View {
    let session: TerminalModel
    let connect: () -> Void
    let close: () -> Void
    @AppStorage(TerminalFont.key) private var fontSize = TerminalFont.standard
    @State private var keyboard = TerminalKeyboard()
    @State private var showsFiles = false

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()
            VStack(spacing: 0) {
                TerminalHeader(session: session, keyboard: keyboard, showsFiles: $showsFiles, close: close)
                TerminalSurface(session: session, fontSize: fontSize, keyboard: keyboard) { UIPasteboard.general.string = $0 }
                    .accessibilityIdentifier("terminál")
                    .padding(.horizontal, 4)
                TerminalKeyBar(keyboard: keyboard, close: close)
            }
            SessionStatusView(session: session, connect: connect, close: close)
        }
        .environment(\.colorScheme, .dark)
        .noticeAlert(session)
        .prompts(of: session)
        .sheet(isPresented: $showsFiles) { FilesScreen(id: session.id) }
    }
}

/// Stav klávesnice čte jen záhlaví a lišta kláves, aby její pohyb nepřekresloval celou obrazovku.
private struct TerminalHeader: View {
    let session: TerminalModel
    let keyboard: TerminalKeyboard
    @Binding var showsFiles: Bool
    let close: () -> Void
    @Environment(AppModel.self) private var app
    @Environment(\.horizontalSizeClass) private var horizontalSizeClass
    @Environment(\.verticalSizeClass) private var verticalSizeClass

    var body: some View {
        // Při psaní na ležícím iPhonu patří místo textu; zavření i skrytí klávesnice má lišta kláves.
        if verticalSizeClass != .compact || !keyboard.isActive {
            HStack(spacing: 4) {
                Button("Odpojit", systemImage: "xmark", action: close)
                VStack(spacing: 0) {
                    Text(session.title ?? session.profile.displayName).lineLimit(1).truncationMode(.middle).font(.subheadline).foregroundStyle(.secondary)
                    if session.skipsServerCheck { Text(ServerCheckText.state).lineLimit(1).font(.caption2).foregroundStyle(.orange) }
                }
                .frame(maxWidth: .infinity)
                AddToListButton(session: session)
                FontSizeButtons()
                Button("Soubory", systemImage: app.files[session.id]?.transfers.isActive == true ? "arrow.up.arrow.down.circle" : "externaldrive") {
                    app.files(for: session.id)?.connect()
                    showsFiles = true
                }
                Button("Klávesnice", systemImage: "keyboard") { if keyboard.isActive { keyboard.hide() } else { keyboard.show() } }
                    .disabled(session.phase != .connected)
            }
            // Na stojícím iPhonu je při psaní každý řádek textu dobrý.
            .labelStyle(ControlLabel(height: horizontalSizeClass == .compact && keyboard.isActive ? 34 : 40))
            .padding(.horizontal, 8)
        }
    }
}
