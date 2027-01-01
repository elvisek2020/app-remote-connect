import RemoteKit
import SwiftUI

/// Správa SSH tunelů.
struct TunnelsView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var edited: SavedTunnel?
    @State private var deleted: SavedTunnel?

    var body: some View {
        FormSheet(title: "SSH tunely", height: 360, confirm: .init(title: "Hotovo") { dismiss() }) {
            Section {
                ForEach(app.tunnels.tunnels) { tunnel in
                    ItemRow(title: tunnel.name, detail: detail(tunnel), usage: usage(tunnel)) { edited = tunnel }
                        .itemActions(edit: { edited = tunnel }, delete: { deleted = tunnel })
                }
                Button("Přidat tunel…", systemImage: "plus") { edited = SavedTunnel() }
            } footer: {
                Text(app.tunnels.tunnels.isEmpty
                    ? "Přes tunel se dostaneš k Macu, který není z internetu vidět. Stačí SSH server ve stejné síti, nebo přímo na tom Macu. Tunel pak vybereš v úpravě připojení VNC / Apple Sharing."
                    : "Tunel vybereš v úpravě připojení VNC / Apple Sharing.")
            }
            if !app.tunnels.unreadableFiles.isEmpty {
                Section { Text("Nešlo načíst: \(app.tunnels.unreadableFiles.joined(separator: ", "))").font(.footnote).foregroundStyle(.secondary) }
            }
        }
        .sheet(item: $edited) { TunnelEditor(tunnel: $0, isNew: app.tunnels[$0.id] == nil) }
        .tunnelDeletion($deleted)
    }

    private func detail(_ tunnel: SavedTunnel) -> String {
        let login = tunnel.login.flatMap { app.logins[$0] }
        let server = tunnel.port == 22 ? tunnel.host : tunnel.endpoint.description
        return "\(login?.username ?? tunnel.username) na \(server)" + (login.map { ", údaje \($0.name)" } ?? "")
    }

    private func usage(_ tunnel: SavedTunnel) -> String {
        let count = app.users(of: tunnel).count
        return count == 0 ? "Nepoužívá se" : "\(count) připojení"
    }
}

extension View {
    fileprivate func tunnelDeletion(_ tunnel: Binding<SavedTunnel?>, onDelete: @escaping () -> Void = {}) -> some View {
        modifier(TunnelDeletion(tunnel: tunnel, onDelete: onDelete))
    }
}

private struct TunnelDeletion: ViewModifier {
    @Environment(AppModel.self) private var app
    @Binding var tunnel: SavedTunnel?
    let onDelete: () -> Void
    @State private var problem: String?

    func body(content: Content) -> some View {
        content
            .alert(
                "Smazat tunel \(tunnel?.name ?? "")?", isPresented: .init(get: { tunnel != nil }, set: { if !$0 { tunnel = nil } }),
                presenting: tunnel
            ) { tunnel in
                Button("Smazat", role: .destructive) {
                    do {
                        try app.delete(tunnel)
                        onDelete()
                    } catch { problem = error.localizedDescription }
                }
                Button("Zrušit", role: .cancel) {}
            } message: { tunnel in
                let users = app.users(of: tunnel).map(\.displayName)
                Text((users.isEmpty ? "Žádné připojení ho nepoužívá." : "Používá ho: \(users.joined(separator: ", ")). Dokud v nich nevybereš jiný, nepřipojí se.")
                    + app.sync.deletionReach(tunnel: tunnel.id).note)
            }
            .problemAlert($problem)
    }
}

struct TunnelEditor: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var tunnel: SavedTunnel
    private let original: SavedTunnel
    private let isNew: Bool
    private let onSave: (SavedTunnel) -> Void
    @State private var deleted: SavedTunnel?
    @State private var forgotten: Forgotten?
    @State private var problem: String?

    private enum Forgotten { case password, hostKey }

    init(tunnel: SavedTunnel, isNew: Bool, onSave: @escaping (SavedTunnel) -> Void = { _ in }) {
        _tunnel = State(initialValue: tunnel)
        original = tunnel
        self.isNew = isNew
        self.onSave = onSave
    }

    var body: some View {
        FormSheet(
            title: isNew ? "Nový SSH tunel" : "Upravit SSH tunel", isChanged: tunnel != original,
            cancel: { dismiss() }, confirm: .init(title: "Uložit", isEnabled: tunnel.isComplete, perform: save)
        ) {
            Section {
                LabeledField("Název", text: $tunnel.name, prompt: "Třeba Domů")
                ServerFields(host: $tunnel.host, port: $tunnel.port, prompt: "server.local")
            } footer: {
                if tunnel.name.count > ConnectionFolder.longestName { Text("Název může mít nejvýš \(ConnectionFolder.longestName) znaků.").foregroundStyle(.red) }
            }
            AccountSection(login: $tunnel.login, username: $tunnel.username, method: $tunnel.sshLoginMethod, usesKeys: true)
        } extra: {
            if !isNew {
                ExtraMenu(title: "Další akce") {
                    if app.hasPassword(original) { Button("Zapomenout heslo…", systemImage: "key.slash") { forgotten = .password } }
                    Button("Zapomenout klíč serveru…", systemImage: "lock.rotation") { forgotten = .hostKey }
                    Divider()
                    Button("Smazat tunel…", systemImage: "trash", role: .destructive) { deleted = original }
                }
                .confirmationDialog(
                    forgotten == .password ? "Zapomenout heslo?" : "Zapomenout klíč serveru?",
                    isPresented: .init(get: { forgotten != nil }, set: { if !$0 { forgotten = nil } }), titleVisibility: .visible, presenting: forgotten
                ) { what in
                    Button("Zapomenout", role: .destructive) { forget(what) }
                } message: { what in
                    switch what {
                    case .password: Text("Při dalším připojení se na něj aplikace zeptá." + app.sync.deletionReach(passwordsOf: tunnel.id).note)
                    case .hostKey: Text(ForgettingText.hostKey)
                    }
                }
            }
        }
        .tunnelDeletion($deleted) { dismiss() }
        .problemAlert($problem)
    }

    private func forget(_ what: Forgotten) {
        switch what {
        case .password: do { try app.forgetPassword(of: original) } catch { problem = error.localizedDescription }
        case .hostKey: Task { do { try await app.forgetHostKey(of: original) } catch { problem = error.localizedDescription } }
        }
    }

    private func save() {
        do {
            // Vlastní klíč by u společných údajů jen vypadal, že se používá.
            if let login = tunnel.login, login != original.login, app.logins[login] != nil { tunnel.sshLoginMethod = .password }
            try app.save(tunnel, editedFrom: isNew ? nil : original)
            onSave(tunnel)
            dismiss()
        } catch {
            problem = error.localizedDescription
        }
    }
}

enum ForgettingText {
    static let hostKey = "Při dalším připojení ověříš otisk klíče znovu. Pokud je soubor s klíči poškozený, zapomenou se klíče všech počítačů."
    static let certificate = "Při dalším připojení ověříš otisk certifikátu znovu. Pokud je soubor s klíči poškozený, zapomenou se klíče všech počítačů."
}
