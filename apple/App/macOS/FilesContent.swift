import RemoteKit
import SwiftUI

/// Soubory na serveru SSH, v záložce i ve vlastním okně. Mají vlastní spojení.
struct FilesContent: View {
    @Environment(AppModel.self) private var app
    let id: UUID
    let close: () -> Void

    private var files: FilesModel? { app.files[id] }

    var body: some View {
        ZStack {
            if let files {
                FilesView(files: files, takesKeys: !app.quiet.contains(.files(id))).id(ObjectIdentifier(files))
                SessionStatusView(session: files, connect: connect, close: close)
            }
        }
        .prompts(of: files)
        .noticeAlert(files)
    }

    private func connect() {
        app.files(for: id)?.connect()
        app.giveKeys(to: .files(id))
    }
}

/// Totéž pro Mac, jehož soubory jdou přes relaci.
struct MacFilesContent: View {
    @Environment(AppModel.self) private var app
    let id: UUID

    var body: some View {
        ZStack { if let mac = app.sessions[id] as? SessionModel { MacFilesView(session: mac).id(ObjectIdentifier(mac)) } }
    }
}
