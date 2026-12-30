import RemoteDesktopInteraction
import RemoteKit
import RemoteSurface
import SwiftUI

struct SessionWindow: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let id: UUID
    @State private var session: SessionModel?

    var body: some View {
        ZStack {
            Color.black
            if let session {
                MacSurface(session: session)
                SessionStatusView(session: session) { dismiss() }
                    .environment(\.colorScheme, .dark)
            }
        }
        .navigationTitle(session?.info?.remoteName ?? session?.profile.displayName ?? "Relace")
        .toolbar { if let session, session.phase == .connected { controls(session) } }
        .sheet(item: .constant(session?.pendingPrompt)) { pending in
            if let session { PromptSheet(session: session, prompt: pending.prompt) }
        }
        .onAppear {
            guard session == nil, let session = app.session(for: id) else { return }
            self.session = session
            session.connect()
        }
        .onDisappear { app.closeSession(id) }
    }

    @ToolbarContentBuilder private func controls(_ session: SessionModel) -> some ToolbarContent {
        ToolbarItemGroup {
            Picker("Velikost", selection: .init(get: { session.zoomMode }, set: { session.setZoom($0) })) {
                Text("Přizpůsobit").tag(ViewportModel.ZoomMode.fit)
                Text("1:1").tag(ViewportModel.ZoomMode.actualSize)
            }
            .pickerStyle(.segmented)
            if session.layout.displays.count > 1 { DisplayMenu(session: session) }
            ShortcutMenu(session: session)
        }
    }
}
