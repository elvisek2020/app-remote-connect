import RemoteKit
import SwiftUI

struct LibraryView: View {
    @Environment(AppModel.self) private var app
    @State private var edited: ConnectionProfile?
    @State private var deleted: ConnectionProfile?
    #if os(macOS)
    @Environment(\.openWindow) private var openWindow
    #endif

    var body: some View {
        @Bindable var app = app
        NavigationStack {
            content
                .navigationTitle("Připojení")
                .toolbar {
                    ToolbarItem(placement: .primaryAction) {
                        Menu("Přidat", systemImage: "plus") {
                            Button("Mac", systemImage: "macbook") { edited = ConnectionProfile() }
                            Button("Počítač s Windows", systemImage: "pc") { edited = ConnectionProfile(kind: .windows) }
                            Button("SSH server", systemImage: "terminal") { edited = ConnectionProfile(kind: .ssh) }
                        }
                    }
                }
        }
        .sheet(item: $edited) { profile in
            ProfileEditor(profile: profile, isNew: app.profiles[profile.id] == nil)
        }
        .confirmationDialog(
            "Smazat připojení \(deleted?.displayName ?? "")?", isPresented: .init(get: { deleted != nil }, set: { if !$0 { deleted = nil } }),
            presenting: deleted
        ) { profile in
            Button("Smazat", role: .destructive) { app.delete(profile) }
        } message: { _ in
            Text("Smaže se i uložené heslo.")
        }
        .alert("Něco se nepovedlo", isPresented: .init(get: { app.errorMessage != nil }, set: { if !$0 { app.errorMessage = nil } })) {
            Button("OK") {}
        } message: {
            Text(app.errorMessage ?? "")
        }
        #if os(iOS)
        .fullScreenCover(item: $app.presented) { presented in
            switch app.sessions[presented.id] {
            case let session as SessionModel: SessionScreen(session: session) { app.closeSession(presented.id) }
            case let session as TerminalModel: TerminalScreen(session: session) { app.closeSession(presented.id) }
            default: Color.black
            }
        }
        #endif
        .task {
            // Spuštění rovnou do ukázky, pro kontrolu obrazu bez sítě.
            if ProcessInfo.processInfo.arguments.contains("-demo") { open(AppModel.demo) }
        }
    }

    @ViewBuilder private var content: some View {
        if app.profiles.profiles.isEmpty {
            ContentUnavailableView {
                Label("Zatím žádné připojení", systemImage: "display")
            } description: {
                Text("Přidej Mac se Sdílením obrazovky, počítač s Windows a Vzdálenou plochou nebo SSH server.")
            } actions: {
                Button("Přidat Mac") { edited = ConnectionProfile() }.buttonStyle(.borderedProminent)
                Button("Přidat Windows") { edited = ConnectionProfile(kind: .windows) }.buttonStyle(.borderedProminent)
                Button("Přidat SSH server") { edited = ConnectionProfile(kind: .ssh) }.buttonStyle(.borderedProminent)
                Button("Vyzkoušet ukázku") { open(AppModel.demo) }
            }
        } else {
            List {
                ForEach(app.profiles.profiles) { profile in
                    Button { open(profile) } label: { ProfileRow(profile: profile, isConnected: app.isConnected(profile.id)) }
                        .buttonStyle(.plain)
                        .contextMenu {
                            Button("Upravit", systemImage: "pencil") { edited = profile }
                            Button("Smazat", systemImage: "trash", role: .destructive) { deleted = profile }
                        }
                        .swipeActions {
                            Button("Smazat", systemImage: "trash", role: .destructive) { deleted = profile }
                            Button("Upravit", systemImage: "pencil") { edited = profile }
                        }
                }
                if !app.profiles.unreadableFiles.isEmpty {
                    Text("Nešlo načíst: \(app.profiles.unreadableFiles.joined(separator: ", "))")
                        .font(.footnote).foregroundStyle(.secondary)
                }
            }
        }
    }

    private func open(_ profile: ConnectionProfile) {
        guard let session = app.session(for: profile.id) else { return }
        #if os(macOS)
        session.connect()
        openWindow(id: "session", value: session.id)
        #else
        app.presented = AppModel.Presented(id: session.id)
        #endif
    }
}

private struct ProfileRow: View {
    let profile: ConnectionProfile
    let isConnected: Bool

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: icon).font(.title2).foregroundStyle(.tint).frame(width: 36)
            VStack(alignment: .leading, spacing: 2) {
                Text(profile.displayName).font(.headline)
                Text(detail).font(.subheadline).foregroundStyle(.secondary)
            }
            Spacer()
            if isConnected { Text("Připojeno").font(.footnote).foregroundStyle(.green) }
        }
        .padding(.vertical, 6)
        .contentShape(.rect)
    }

    private var icon: String {
        switch profile.kind {
        case .windows: "pc"
        case .ssh: "terminal"
        case .macScreenSharing, .demo: "macbook"
        }
    }

    private var detail: String {
        var text = profile.username.isEmpty ? profile.host : "\(profile.username) na \(profile.host)"
        if profile.tunnelRoute != nil { text += " přes SSH" }
        return text
    }
}
