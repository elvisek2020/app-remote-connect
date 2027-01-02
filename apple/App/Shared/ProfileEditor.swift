import RemoteKit
import SwiftUI
import UniformTypeIdentifiers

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
    @State private var showsStyle = false
    @State private var asksToSkipCheck = false
    /// Sdílená složka není v připojení, ukládá se zvlášť. Na začátku a teď.
    @State private var folders: (original: SharedFolder?, chosen: SharedFolder?)?
    @State private var picksFolder = false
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
            isChanged: profile != original || folders?.chosen != folders?.original, cancel: { dismiss() },
            confirm: .init(title: "Uložit", isEnabled: profile.trimmed().isComplete, perform: save)
        ) {
            server
            if profile.kind != .web {
                AccountSection(
                    login: $profile.login, username: $profile.username, method: $profile.sshLoginMethod, usesKeys: profile.kind == .ssh,
                    prompt: profile.kind == .windows ? "Jméno nebo e-mail účtu" : "Jméno účtu",
                    note: purpose == .new && original.login != nil && profile.login == original.login ? "Vybrané jsou údaje, které v téhle složce používají ostatní." : nil
                )
            }
            switch profile.kind {
            case .windows: windowsOptions
            case .macScreenSharing: macOptions
            case .ssh: terminalOptions
            case .web: EmptyView()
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
            if profile.kind.hasServerCheck || canForget { rareOptions }
        }
        .sheet(item: $newTunnel) { TunnelEditor(tunnel: $0, isNew: true) { profile.sshTunnel = $0.id } }
        .sheet(isPresented: $showsStyle) { ProfileStyleEditor(profile: $profile) }
        .alert("Neověřovat server?", isPresented: $asksToSkipCheck) {
            Button("Neověřovat", role: .destructive) { profile.skipsServerCheck = true }
            Button("Zrušit", role: .cancel) {}
        } message: {
            Text(ServerCheckText.warning(sharesFolder: sharesFolder))
        }
        .problemAlert($problem)
        .onAppear {
            guard folders == nil else { return }
            let folder = app.sharedFolders.folder(of: original)
            folders = (folder, folder)
        }
    }

    private func save() {
        do {
            let edited = profile.trimmed()
            var profile = profile.trimmed()
            // Vlastní klíč by u společných údajů jen vypadal, že se používá.
            if let login = profile.login, login != original.login, app.logins[login] != nil { profile.sshLoginMethod = .password }
            if case .copy(let id) = purpose {
                try app.save(copy: profile, of: id)
            } else {
                try app.save(profile, editedFrom: original)
            }
            if profile.kind == .windows, let folders { app.sharedFolders.set(folders.chosen, for: edited) }
            onSave()
            dismiss()
        } catch {
            problem = error.localizedDescription
        }
    }

    // MARK: - Server

    private var server: some View {
        Section {
            HStack(spacing: 10) {
                styleButton
                LabeledField("Název", text: $profile.name, prompt: "Volitelný")
            }
            if profile.kind == .web {
                LabeledField("Adresa", text: .init(get: { profile.url ?? "" }, set: { profile.url = $0 }), prompt: hostPrompt).plainInput()
            } else {
                ServerFields(host: $profile.host, port: $profile.port, prompt: hostPrompt)
            }
        } footer: {
            // Místo obvyklé poznámky, aby okno nenarostlo.
            if profile.skipsServerCheck { ServerCheckNote(sharesFolder: sharesFolder) } else { serverNote }
        }
    }

    private var serverNote: some View {
        Group {
            switch profile.kind {
            case .windows:
                note("Windows Home Vzdálenou plochu nemá.", help: "Ve Windows zapni Nastavení › Systém › Vzdálená plocha. Jméno doménového účtu piš jako FIRMA\\jméno.")
            case .macScreenSharing:
                note("Mac musí mít zapnuté Sdílení obrazovky.", help: "Sdílení obrazovky zapneš na Macu v Nastavení › Obecné › Sdílení.")
            case .ssh:
                EmptyView()
            case .web:
                if profile.url?.isEmpty == false, profile.trimmed().webLink == nil {
                    Text("Tohle není adresa webu. Začíná http:// nebo https:// a jméno ani heslo do ní nepatří.").foregroundStyle(.red)
                } else {
                    Text("Otevře se ve výchozím prohlížeči. Heslo vyplní jeho správce hesel.")
                }
            }
        }
    }

    /// Ikona je rovnou u názvu, vlastní řádek by se do okna na iPadu nevešel.
    private var styleButton: some View {
        Button { showsStyle = true } label: {
            Image(systemName: profile.symbol).font(.body).foregroundStyle(profile.tint).frame(width: 34, height: 28)
                .background(.quaternary, in: .rect(cornerRadius: 8)).contentShape(.rect)
        }
        .buttonStyle(.borderless)
        .help("Ikona a barva v seznamu")
        .accessibilityLabel("Ikona a barva")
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
        case .web: "https://nas.local:5001"
        }
    }

    // MARK: - Možnosti

    private var windowsOptions: some View {
        Section {
            Toggle(isOn: .init(get: { profile.usesFullResolution == true }, set: { profile.usesFullResolution = $0 })) {
                HelpLabel("Plné rozlišení", "Obraz je ostřejší, ale přenáší se čtyřikrát víc bodů. Hodí se na rychlou síť.")
            }
            clipboard
            Toggle(isOn: .init(get: { folders?.chosen != nil }, set: { if $0 { pickFolder() } else { folders?.chosen = nil } })) {
                HelpLabel("Sdílet složku", "Windows ji uvidí jako disk RemoteApps. Platí jen v tomto zařízení.")
            }
            .fileImporter(isPresented: $picksFolder, allowedContentTypes: [.folder]) { result in
                switch result {
                case .success(let url): share(url)
                case .failure(let error): problem = error.localizedDescription
                }
            }
            if let folder = folders?.chosen {
                LabeledContent {
                    Button("Vybrat…", action: pickFolder).accessibilityLabel("Vybrat sdílenou složku")
                } label: {
                    Text(folder.name).lineLimit(1).truncationMode(.middle)
                    Text("Vzdálený počítač uvidí a může měnit všechno v téhle složce.")
                }
                .twoLineRow()
            }
        }
    }

    private func pickFolder() {
        #if DEBUG
        if let file = TestSupport.exchangeFile { return share(file.deletingLastPathComponent()) }
        #endif
        picksFolder = true
    }

    private func share(_ url: URL) {
        do { folders?.chosen = try SharedFolder(url) } catch { problem = "Složku nejde sdílet. \(error.localizedDescription)" }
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

    private var terminalOptions: some View {
        Section {
            Toggle(isOn: .init(get: { profile.tmux != nil }, set: { profile.tmux = $0 ? original.tmux ?? TmuxSession.standardName : nil })) {
                HelpLabel("Pokračovat v tmux", "Po výpadku se vrátíš tam, kde jsi skončil. Na serveru musí být tmux.")
            }
            if profile.tmux != nil {
                LabeledField("Název relace", text: .init(get: { profile.tmux ?? "" }, set: { profile.tmux = $0 }), prompt: TmuxSession.standardName).plainInput()
            }
        } footer: {
            if let name = profile.trimmed().tmux, !TmuxSession.isValid(name) {
                Text("Název relace má 1 až 32 znaků: písmena bez háčků a čárek, číslice, pomlčku a podtržítko.").foregroundStyle(.red)
            }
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

    // MARK: - Vzácné volby

    private var sharesFolder: Bool { profile.kind == .windows && folders?.chosen != nil }

    /// Heslo společných údajů patří i jiným připojením, mění se jen v nich.
    private var canForgetPassword: Bool { original.kind != .web && original.login.flatMap { app.logins[$0] } == nil }
    private var canForgetIdentity: Bool { original.kind.hasServerCheck || original.sshTunnel != nil }
    private var canForget: Bool { purpose == .edit && (canForgetPassword || canForgetIdentity) }
    private var isCertificate: Bool { original.kind == .windows }

    private var rareOptions: some View {
        ExtraMenu(title: "Další volby") {
            if profile.kind.hasServerCheck {
                Toggle("Neověřovat server", systemImage: "lock.open", isOn: .init(get: { profile.skipsServerCheck }, set: { if $0 { asksToSkipCheck = true } else { profile.skipsServerCheck = false } }))
            }
            if canForget {
                Section("Zapomenout") {
                    if canForgetPassword { Button("Heslo…", systemImage: "key.slash") { forgotten = .password } }
                    if canForgetIdentity { Button(isCertificate ? "Certifikát počítače…" : "Klíč SSH serveru…", systemImage: "lock.rotation") { forgotten = .identity } }
                }
            }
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

enum ServerCheckText {
    static let state = "Server se neověřuje"
    static func warning(sharesFolder: Bool) -> String {
        "Aplikace nepozná, když se za server někdo vydává, a pošle mu tvoje heslo\(sharesFolder ? " a zpřístupní i sdílenou složku" : ""). Zapínej jen v síti, které věříš."
    }
}

/// Připojení má vypnutou kontrolu serveru.
private struct ServerCheckNote: View {
    let sharesFolder: Bool

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 6) {
            Label(ServerCheckText.state, systemImage: "lock.open").foregroundStyle(.orange)
            HelpButton(ServerCheckText.warning(sharesFolder: sharesFolder))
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
            let title = Self.indent(tree.level(of: folder.id)) + folder.name
            Group { if showsIcons { Label(title, systemImage: folder.knownIcon.symbol) } else { Text(title) } }.tag(UUID?.some(folder.id))
        }
    }

    /// Nabídka má na iOS pevnou šířku, takže se od páté úrovně odsazuje už jen po čtvrtinách.
    private static func indent(_ level: Int) -> String {
        #if os(iOS)
        let wide = min(level - 1, 3)
        return String(repeating: "\u{2003}", count: wide) + String(repeating: "\u{2005}", count: level - 1 - wide)
        #else
        String(repeating: "\u{2003}", count: level - 1)
        #endif
    }
}
