import RemoteKit
import SwiftUI

/// Okno Soubory. K serveru SSH má vlastní spojení, k Macu používá jeho relaci.
struct FilesWindow: View {
    static let group = "files"

    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let id: UUID

    private var files: FilesModel? { app.files[id] }
    private var mac: SessionModel? { files == nil ? app.sessions[id] as? SessionModel : nil }
    private var transfers: Transfers? { files?.transfers ?? mac?.macFiles.transfers }

    var body: some View {
        // Lišta okna potřebuje jeden stálý obsah, jinak by po obnovení spojení zmizela.
        ZStack {
            if let files {
                FilesView(files: files).id(ObjectIdentifier(files))
                SessionStatusView(session: files, connect: { app.files(for: id)?.connect() }, close: { dismiss() })
            } else if let mac {
                MacFilesView(session: mac).id(ObjectIdentifier(mac))
            }
        }
        .frame(minWidth: 460, minHeight: 340)
        .prompts(of: files)
        .noticeAlert(files)
        .confirmsEndingTransfers(transfers, toMac: mac != nil)
        .onChange(of: files == nil && mac == nil) { _, isGone in if isGone { dismiss() } }
        .onDisappear { app.closeFiles(id) }
    }
}

extension View {
    /// Zavření okna by přenos zrušilo, proto se na něj zeptá.
    /// - Parameter toMac: Přenáší se přes Sdílení obrazovky. Mac si z nedokončeného nahrání nechá, co už přišlo.
    func confirmsEndingTransfers(_ transfers: Transfers?, toMac: Bool) -> some View { modifier(EndingTransfers(transfers: transfers, toMac: toMac)) }
}

private struct EndingTransfers: ViewModifier {
    @Environment(\.dismiss) private var dismiss
    let transfers: Transfers?
    let toMac: Bool
    @State private var isConfirmed = false

    func body(content: Content) -> some View {
        content.dismissalConfirmationDialog("Přenos ještě běží", shouldPresent: !isConfirmed && transfers?.isActive == true) {
            Button("Zavřít a zrušit přenos", role: .destructive) {
                isConfirmed = true
                transfers?.cancelAll()
                // Až bude volba platit, jinak by se okno zeptalo znovu.
                Task { dismiss() }
            }
            Button("Nechat otevřené", role: .cancel) {}
        } message: {
            Text("Zavřením okna se zruší. " + (leavesCopy ? "Na Macu může zůstat neúplná kopie, smaž ji tam." : "Nedokončený soubor se smaže."))
        }
    }

    private var leavesCopy: Bool { toMac && transfers?.items.contains { $0.direction == .upload && $0.state == .running } == true }
}
