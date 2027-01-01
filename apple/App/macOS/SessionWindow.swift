import RemoteDesktopInteraction
import RemoteKit
import RemoteSurface
import SwiftUI

struct SessionWindow: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let id: UUID
    @AppStorage(TerminalFont.key) private var fontSize = TerminalFont.standard
    @Environment(\.openWindow) private var openWindow
    @State private var asksForCurtain = false
    /// Vždy ta relace, kterou drží aplikace, aby zavření okna ukončilo právě ji.
    private var session: (any RemoteConnection)? { app.sessions[id] }
    private var desktop: SessionModel? { session as? SessionModel }
    private var terminal: TerminalModel? { session as? TerminalModel }

    var body: some View {
        ZStack {
            Color.black
            if let desktop {
                MacSurface(session: desktop).id(ObjectIdentifier(desktop))
                    .overlay(alignment: .bottomLeading) { PictureMeterLabel(session: desktop).id(ObjectIdentifier(desktop)) }
            }
            if let terminal {
                TerminalSurface(session: terminal, fontSize: fontSize) { app.pasteboard.setPlainText($0) }
                    .id(ObjectIdentifier(terminal))
                    .padding(6)
            }
            if let session {
                SessionStatusView(session: session, connect: { app.session(for: id)?.connect() }, close: { dismiss() })
                    .environment(\.colorScheme, .dark)
            }
        }
        .navigationTitle(terminal?.title ?? desktop?.info?.remoteName ?? session?.profile.displayName ?? "Relace")
        .navigationSubtitle(session?.skipsServerCheck == true ? ServerCheckText.state : desktop?.curtain == .raised ? "Obrazovka Macu je zakrytá" : "")
        .toolbar {
            if let session, app.canAddToList(session) { ToolbarItem { AddToListButton(session: session) } }
            if let desktop, desktop.phase == .connected { controls(desktop) }
            if terminal != nil {
                ToolbarItemGroup {
                    FontSizeButtons()
                    Button("Soubory", systemImage: "externaldrive", action: openFiles).help("Soubory na serveru")
                }
            }
        }
        .prompts(of: session)
        .noticeAlert(session)
        .curtainAlert(desktop, isPresented: $asksForCurtain)
        .confirmsEndingTransfers(desktop?.macFiles.transfers, toMac: true)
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
            if session.profile.kind == .macScreenSharing {
                Menu("Mac", systemImage: "ellipsis") { MacMenuItems(session: session, openFiles: openFiles) { asksForCurtain = true } }.help("Soubory, zakrytí obrazovky a menší obraz")
            }
        }
    }

    private func openFiles() {
        if terminal != nil { app.files(for: id)?.connect() }
        openWindow(id: FilesWindow.group, value: id)
    }
}
