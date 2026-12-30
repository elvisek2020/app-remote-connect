import RemoteDesktopInteraction
import RemoteKit
import RemoteSurface
import SwiftUI

struct SessionWindow: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let id: UUID
    /// Vždy ta relace, kterou drží aplikace, aby zavření okna ukončilo právě ji.
    private var session: SessionModel? { app.sessions[id] }

    var body: some View {
        ZStack {
            Color.black
            if let session {
                MacSurface(session: session).id(ObjectIdentifier(session))
                SessionStatusView(session: session, connect: { app.session(for: id)?.connect() }, close: { dismiss() })
                    .environment(\.colorScheme, .dark)
            }
        }
        .navigationTitle(session?.info?.remoteName ?? session?.profile.displayName ?? "Relace")
        .toolbar { if let session, session.phase == .connected { controls(session) } }
        .sheet(item: .constant(session?.pendingPrompt)) { pending in
            if let session { PromptSheet(session: session, prompt: pending.prompt) }
        }
        .noticeAlert(session)
        .onAppear { app.session(for: id)?.connect() }
        .onChange(of: session == nil) { if session == nil { dismiss() } }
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
