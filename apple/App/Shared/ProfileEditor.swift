import RemoteKit
import SwiftUI

struct ProfileEditor: View {
    enum Purpose: Equatable {
        case new, edit
        /// Kopie uloženého připojení. Dokud ji uživatel neuloží, nikde není.
        case copy(of: UUID)
    }

    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var profile: ConnectionProfile
    private let original: ConnectionProfile
    private let purpose: Purpose
    private let onSave: () -> Void
    @State private var newTunnel: SavedTunnel?
    @State private var forgotten: Forgotten?
    /// Chyba z editoru se ukáže v něm; hláška ze seznamu by ho zavřela i s tím, co uživatel napsal.
    @State private var problem: String?

    private enum Forgotten { case password, identity }

    init(profile: ConnectionProfile, purpose: Purpose, onSave: @escaping () -> Void = {}) {
        _profile = State(initialValue: profile)
        original = profile
        self.purpose = purpose
        self.onSave = onSave
    }

    var body: some View {
        FormSheet(
            title: purpose == .edit ? "Upravit připojení" : "Nové připojení", subtitle: (profile.kind.title, profile.kind.symbol),
            isChanged: profile != original, cancel: { dismiss() },
            confirm: .init(title: "Uložit", isEnabled: profile.trimmed().isComplete, perform: save)
        ) {
            server
            AccountSection(
                login: $profile.login, username: $profile.username, method: $profile.sshLoginMethod, usesKeys: profile.kind == .ssh,
                prompt: profile.kind == .windows ? "Jméno nebo e-mail účtu" : "Jméno účtu"
            )
            switch profile.kind {
            case .windows: windowsOptions
            case .macScreenSharing: macOptions
            case .ssh: EmptyView()
            }
            Section {
                Picker(selection: folder) {
                    Text("Bez složky").tag(UUID?.none)
                    FolderOptions(tree: app.tree)
                } label: {
                    Text("Složka")
                } currentValueLabel: {
                    // Bez odsazení, které z krátkého místa ukrojí název.
                    Text(app.folder(of: profile)?.name ?? "Bez složky")
                }
                Toggle("Oblíbené", isOn: $profile.isFavorite)
            }
        } extra: {
            if purpose == .edit, canForgetPassword || canForgetIdentity { forgetting }
        }
        .sheet(item: $newTunnel) { TunnelEditor(tunnel: $0, isNew: true) { profile.sshTunnel = $0.id } }
        .problemAlert($problem)
    }

    private func save() {
        do {
            var profile = profile.trimmed()
            // Vlastní klíč by u společných údajů jen vypadal, že se používá.
            if let login = profile.login, login != original.login, app.logins[login] != nil { profile.sshLoginMethod = .password }
            if case .copy(let id) = purpose {
                try app.save(copy: profile, of: id)
            } else {
                try app.save(profile, editedFrom: original)
            }
            onSave()
            dismiss()
        } catch {
            problem = error.localizedDescription
        }
    }

    // MARK: - Server

    private var server: some View {
        Section {
            LabeledField("Název", text: $profile.name, prompt: "Volitelný")
            ServerFields(host: $profile.host, port: $profile.port, prompt: hostPrompt)
        } footer: {
            switch profile.kind {
            case .windows:
                note("Windows Home Vzdálenou plochu nemá.", help: "Ve Windows zapni Nastavení › Systém › Vzdálená plocha. Jméno doménového účtu piš jako FIRMA\\jméno.")
            case .macScreenSharing:
                note("Bezpečné od macOS 26.6.1, 15.7.9 a 14.8.9 (CVE-2026-65400).", help: "Na Macu zapni Nastavení › Obecné › Sdílení › Sdílení obrazovky. Starší verze macOS mají ve Sdílení obrazovky kritickou chybu.")
            case .ssh:
                EmptyView()
            }
        }
    }

    private func note(_ text: String, help: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 6) {
            Text(text)
            HelpButton(help)
        }
    }

    private var hostPrompt: String {
        switch profile.kind {
        case .windows: "pc.local nebo 192.168.1.20"
        case .macScreenSharing: "mac.local nebo 192.168.1.10"
        case .ssh: "server.local nebo 192.168.1.30"
        }
    }

    // MARK: - Možnosti

    private var windowsOptions: some View {
        Section {
            Toggle(isOn: .init(get: { profile.usesFullResolution == true }, set: { profile.usesFullResolution = $0 })) {
                HelpLabel("Plné rozlišení", "Obraz je ostřejší, ale přenáší se čtyřikrát víc bodů. Hodí se na rychlou síť.")
            }
            clipboard
        }
    }

    private var macOptions: some View {
        Section {
            Picker(selection: $profile.pictureMode) {
                Text("Standardní").tag(ConnectionProfile.PictureMode.standard)
                Text("Vysoký výkon").tag(ConnectionProfile.PictureMode.highPerformance)
            } label: {
                HelpLabel("Obraz", "Vysoký výkon posílá obraz jako video. Displeje vzdáleného Macu jsou po dobu relace zhasnuté a přes SSH tunel to nejde.")
            }
            .disabled(profile.sshTunnel != nil)
            clipboard
            Picker("SSH tunel", selection: .init(get: { profile.sshTunnel.map(TunnelChoice.saved) ?? .none }, set: choose)) {
                Text("Žádný").tag(TunnelChoice.none)
                if !app.tunnels.tunnels.isEmpty {
                    Divider()
                    ForEach(app.tunnels.tunnels) { Text($0.name).tag(TunnelChoice.saved($0.id)) }
                }
                if let id = profile.sshTunnel, app.tunnels[id] == nil { Text("Tunel už tu není").tag(TunnelChoice.saved(id)) }
                Divider()
                Text("Nový…").tag(TunnelChoice.new)
            }
            .onChange(of: profile.sshTunnel) { if profile.sshTunnel != nil { profile.pictureMode = .standard } }
        }
    }

    private enum TunnelChoice: Hashable { case none, saved(UUID), new }

    private func choose(_ choice: TunnelChoice) {
        switch choice {
        case .none: profile.sshTunnel = nil
        case .saved(let id): profile.sshTunnel = id
        case .new: newTunnel = SavedTunnel()
        }
    }

    private var clipboard: some View { Toggle("Společná schránka", isOn: $profile.sharesClipboard).help("Přenáší se jen text.") }

    /// Údaj o složce, která tu není, zůstane, dokud uživatel nevybere jinou.
    private var folder: Binding<UUID?> { Binding { app.folder(of: profile)?.id } set: { profile.folder = $0 } }

    // MARK: - Zapomenutí

    /// Heslo společných údajů patří i jiným připojením, mění se jen v nich.
    private var canForgetPassword: Bool { original.login.flatMap { app.logins[$0] } == nil }
    private var canForgetIdentity: Bool { original.kind != .macScreenSharing || original.sshTunnel != nil }
    private var isCertificate: Bool { original.kind == .windows }

    private var forgetting: some View {
        ExtraMenu(title: "Zapomenout") {
            if canForgetPassword { Button("Heslo…", systemImage: "key.slash") { forgotten = .password } }
            if canForgetIdentity { Button(isCertificate ? "Certifikát počítače…" : "Klíč SSH serveru…", systemImage: "lock.rotation") { forgotten = .identity } }
        }
        .confirmationDialog(
            forgotten == .password ? "Zapomenout heslo?" : isCertificate ? "Zapomenout certifikát počítače?" : "Zapomenout klíč SSH serveru?",
            isPresented: .init(get: { forgotten != nil }, set: { if !$0 { forgotten = nil } }), titleVisibility: .visible, presenting: forgotten
        ) { what in
            Button("Zapomenout", role: .destructive) { forget(what) }
        } message: { what in
            switch what {
            case .password: Text(passwordNote)
            case .identity: Text(isCertificate ? ForgettingText.certificate : ForgettingText.hostKey)
            }
        }
    }

    private var passwordNote: String {
        let key = original.importedKey == nil ? "" : " Heslo k importovanému klíči zůstane, zmizí až se smazaným klíčem."
        return "Při dalším připojení se na něj aplikace zeptá." + app.sync.deletionReach(passwordsOf: original.id).note + key
    }

    private func forget(_ what: Forgotten) {
        // Zapomíná se to, co patří k uloženému připojení, ne k rozepsaným úpravám.
        let saved = app.profiles[original.id] ?? original
        switch what {
        case .password: do { try app.forgetPasswords(saved) } catch { problem = error.localizedDescription }
        case .identity: Task { do { try await app.forgetHostKey(saved) } catch { problem = error.localizedDescription } }
        }
    }
}

/// Složky do výběru, podsložky odsazené.
struct FolderOptions: View {
    let tree: ConnectionTree
    /// V nabídce ano, v řádku formuláře by ikona vybrané složky jen ubírala místo názvu.
    var showsIcons = false
    var isOffered: (ConnectionFolder) -> Bool = { _ in true }

    var body: some View {
        ForEach(tree.allFolders.filter(isOffered)) { folder in
            let title = String(repeating: "\u{2003}", count: tree.level(of: folder.id) - 1) + folder.name
            Group { if showsIcons { Label(title, systemImage: folder.knownIcon.symbol) } else { Text(title) } }.tag(UUID?.some(folder.id))
        }
    }
}
