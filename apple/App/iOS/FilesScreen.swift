import RemoteKit
import SwiftUI

/// Soubory na serveru SSH přes celou obrazovku. Rozdělaný přenos po zavření doběhne a jde se k němu vrátit.
struct FilesScreen: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let id: UUID

    var body: some View {
        NavigationStack {
            ZStack {
                if let files = app.files[id] {
                    FilesView(files: files, close: { dismiss() }).id(ObjectIdentifier(files))
                    SessionStatusView(session: files, connect: { app.files(for: id)?.connect() }, close: { dismiss() })
                }
            }
        }
        .prompts(of: app.files[id])
        .noticeAlert(app.files[id])
        .presentationSizing(.page)
        .onAppear { app.showedFiles(id) }
        .onChange(of: app.files[id] == nil) { _, isGone in if isGone { dismiss() } }
        .onDisappear { app.leftFiles(id) }
    }
}

/// Totéž pro Mac, jehož soubory jdou přes relaci.
struct MacFilesScreen: View {
    @Environment(\.dismiss) private var dismiss
    let session: SessionModel

    var body: some View {
        NavigationStack { MacFilesView(session: session, close: { dismiss() }) }.presentationSizing(.page)
            .onDisappear { session.macFiles.clearForm() }
    }
}
