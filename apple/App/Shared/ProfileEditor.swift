import RemoteKit
import SwiftUI

struct ProfileEditor: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var profile: ConnectionProfile
    private let original: ConnectionProfile
    private let isNew: Bool
    private let onSave: () -> Void
    @State private var asksToForgetKey = false
    @State private var deviceKeyLine: String?
    @State private var importsKey = false
    @State private var deletedKey: SSHKeyInfo?
    /// Chyba z editoru se ukáže v něm; hláška ze seznamu by ho zavřela i s tím, co uživatel napsal.
    @State private var problem: String?

    init(profile: ConnectionProfile, isNew: Bool, onSave: @escaping () -> Void = {}) {
        _profile = State(initialValue: profile)
        original = profile
        self.isNew = isNew
        self.onSave = onSave
    }

    var body: some View {
        NavigationStack {
            Form {
                switch profile.kind {
                case .windows: windows
                case .ssh: ssh
                case .macScreenSharing: mac
                }
                if !app.folders.folders.isEmpty {
                    Section {
                        Picker("Složka", selection: folder) {
                            Text("Bez složky").tag(UUID?.none)
                            ForEach(app.folders.folders) { Text($0.name).tag(UUID?.some($0.id)) }
                        }
                    }
                }
                if !isNew {
                    Section {
                        Button("Zapomenout uložená hesla") { attempt { try app.forgetPasswords(profile) } }
                    } footer: {
                        Text(forgettingNote)
                    }
                }
            }
            .formStyle(.grouped)
            .navigationTitle(title)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Zrušit") { dismiss() } }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Uložit") {
                        attempt {
                            try app.save(profile.trimmed(), editedFrom: original)
                            onSave()
                            dismiss()
                        }
                    }
                    .disabled(!profile.trimmed().isComplete)
                }
            }
        }
        .alert("Něco se nepovedlo", isPresented: .init(get: { problem != nil && !importsKey }, set: { if !$0 { problem = nil } })) {
            Button("OK") {}
        } message: {
            Text(problem ?? "")
        }
        .sheet(isPresented: $importsKey) {
            ImportKeyView { profile.sshLoginMethod = .importedKey($0.id) }
        }
        #if os(macOS)
        .frame(width: 480, height: 520)
        #endif
    }

    private func attempt(_ work: () throws -> Void) {
        do { try work() } catch { problem = error.localizedDescription }
    }

    private var forgettingNote: String {
        let key = profile.importedKey == nil ? "" : " Heslo uložené s importovaným klíčem zůstane, odstraníš ho smazáním klíče."
        return "Při dalším připojení se aplikace na heslo zeptá." + app.sync.deletionReach(passwordsOf: profile.id).note + key
    }

    /// Údaj o složce, která tu není, zůstane, dokud uživatel nevybere jinou.
    private var folder: Binding<UUID?> {
        Binding { app.folder(of: profile)?.id } set: { profile.folder = $0 }
    }

    private var title: String {
        guard isNew else { return "Upravit připojení" }
        return switch profile.kind {
        case .windows: "Nové Windows"
        case .ssh: "Nový SSH server"
        case .macScreenSharing: "Nový Mac"
        }
    }

    @ViewBuilder private var mac: some View {
        Section {
            LabeledField("Adresa", text: $profile.host, prompt: "mac.local nebo 192.168.1.10").plainInput()
            LabeledContent("Port") { PortField(port: $profile.port) }
            LabeledField("Název", text: $profile.name, prompt: "Volitelný")
            LabeledField("Uživatel na Macu", text: $profile.username, prompt: "Jméno účtu").plainInput()
        } footer: {
            Text("Na Macu zapni Nastavení › Obecné › Sdílení › Sdílení obrazovky. Kvůli kritické chybě CVE-2026-65400 potřebuje aspoň macOS 26.6.1, 15.7.9 nebo 14.8.9.")
        }
        Section {
            Picker("Obraz", selection: $profile.pictureMode) {
                Text("Standardní").tag(ConnectionProfile.PictureMode.standard)
                Text("Vysoký výkon").tag(ConnectionProfile.PictureMode.highPerformance)
            }
            .disabled(profile.tunnel != nil)
            Toggle("Společná textová schránka", isOn: $profile.sharesClipboard)
        } footer: {
            Text("Vysoký výkon posílá obraz jako video. Displeje vzdáleného Macu jsou po dobu relace zhasnuté a nejde přes SSH tunel.")
        }
        Section {
            Toggle("Připojit přes SSH tunel", isOn: usesTunnel)
            if profile.tunnel != nil {
                LabeledField("SSH server", text: tunnel.host, prompt: "Stejný jako adresa").plainInput()
                LabeledField("Uživatel SSH", text: tunnel.username, prompt: "Jméno účtu").plainInput()
                LabeledContent("Port SSH") { PortField(port: tunnel.port) }
                if !isNew { forgetKey("Zapomenout klíč SSH serveru", "Při dalším připojení ověříš otisk klíče znovu.") }
            }
        }
    }

    @ViewBuilder private var windows: some View {
        Section {
            LabeledField("Adresa", text: $profile.host, prompt: "pc.local nebo 192.168.1.20").plainInput()
            LabeledContent("Port") { PortField(port: $profile.port) }
            LabeledField("Název", text: $profile.name, prompt: "Volitelný")
            LabeledField("Uživatel", text: $profile.username, prompt: "Jméno nebo e-mail účtu").plainInput()
        } footer: {
            Text("Ve Windows zapni Nastavení › Systém › Vzdálená plocha. Windows Home ji nemá. Pro doménový účet napiš FIRMA\\jméno.")
        }
        Section {
            Toggle("Plné rozlišení displeje", isOn: .init(get: { profile.usesFullResolution == true }, set: { profile.usesFullResolution = $0 }))
            Toggle("Společná textová schránka", isOn: $profile.sharesClipboard)
        } footer: {
            Text("Plné rozlišení je ostřejší, ale přenáší čtyřikrát víc bodů.")
        }
        if !isNew {
            Section { forgetKey("Zapomenout certifikát počítače", "Při dalším připojení ověříš otisk certifikátu znovu.") }
        }
    }

    @ViewBuilder private var ssh: some View {
        Section {
            LabeledField("Adresa", text: $profile.host, prompt: "server.local nebo 192.168.1.30").plainInput()
            LabeledContent("Port") { PortField(port: $profile.port) }
            LabeledField("Název", text: $profile.name, prompt: "Volitelný")
            LabeledField("Uživatel", text: $profile.username, prompt: "Jméno účtu").plainInput()
        }
        Section {
            Picker("Přihlášení", selection: $profile.sshLoginMethod) {
                Text("Heslem").tag(ConnectionProfile.SSHLoginMethod.password)
                Text("Klíčem zařízení").tag(ConnectionProfile.SSHLoginMethod.deviceKey)
                ForEach(app.sshKeys) { Text($0.name).tag(ConnectionProfile.SSHLoginMethod.importedKey($0.id)) }
                if let id = profile.importedKey, selectedKey == nil {
                    Text("Klíč už tu není").tag(ConnectionProfile.SSHLoginMethod.importedKey(id))
                }
            }
            if let selectedKey {
                LabeledContent("Otisk") { Text(selectedKey.fingerprint).font(.footnote.monospaced()).textSelection(.enabled) }
                publicKeyRow(selectedKey.authorizedKeysLine)
                Button(app.syncsSecrets ? "Smazat klíč ze všech zařízení" : "Smazat klíč ze zařízení", systemImage: "trash", role: .destructive) { deletedKey = selectedKey }
            } else if profile.sshLoginMethod == .deviceKey, let deviceKeyLine {
                publicKeyRow(deviceKeyLine)
            }
            Button("Importovat klíč…", systemImage: "square.and.arrow.down") { importsKey = true }
        } footer: {
            switch profile.sshLoginMethod {
            case .password: Text("Klíč, který už na serveru používáš, můžeš importovat.")
            case .deviceKey: Text("Klíč vznikl v tomto zařízení a jeho tajná část ho neopustí. Veřejný klíč přidej na serveru jako řádek do souboru ~/.ssh/authorized_keys. Dokud tam nebude, zeptá se aplikace na heslo.")
            case .importedKey: Text((app.syncsSecrets ? "Klíč je v Klíčence tohoto zařízení a posílá se i na ostatní. " : "Klíč je v Klíčence tohoto zařízení. ") + "Když ho server nepřijme, zeptá se aplikace na heslo.")
            }
        }
        .onChange(of: profile.sshLoginMethod, initial: true) {
            if profile.sshLoginMethod == .deviceKey, deviceKeyLine == nil { attempt { deviceKeyLine = try app.publicKeyLine() } }
        }
        .confirmationDialog(
            "Smazat klíč \(deletedKey?.name ?? "")?", isPresented: .init(get: { deletedKey != nil }, set: { if !$0 { deletedKey = nil } }),
            titleVisibility: .visible, presenting: deletedKey
        ) { key in
            Button("Smazat", role: .destructive) {
                let returns = app.sync.deletionReach(key: key.id) == .untilTurnedOn
                attempt { try app.deleteKey(key) }
                if !returns, !app.sshKeys.contains(key) { profile.sshLoginMethod = .password }
            }
        } message: { key in
            let users = app.profiles(using: key).map(\.displayName)
            let reach = app.sync.deletionReach(key: key.id), returns = reach == .untilTurnedOn
            Text("Původní soubor ani servery se nezmění." + (returns ? "" : " Z aplikace klíč nepůjde obnovit.") + reach.note + (users.isEmpty ? "" : " \(returns ? "Do té doby se na heslo zeptají" : "Na heslo se přepnou") připojení: \(users.joined(separator: ", "))."))
        }
        if !isNew {
            Section { forgetKey("Zapomenout klíč SSH serveru", "Při dalším připojení ověříš otisk klíče znovu.") }
        }
    }

    private var selectedKey: SSHKeyInfo? { app.sshKeys.first { $0.id == profile.importedKey } }

    @ViewBuilder private func publicKeyRow(_ line: String) -> some View {
        Text(line).font(.footnote.monospaced()).lineLimit(4).truncationMode(.middle).textSelection(.enabled).foregroundStyle(.secondary)
        Button("Zkopírovat veřejný klíč", systemImage: "doc.on.doc") { app.pasteboard.setPlainText(line) }
    }

    private func forgetKey(_ title: String, _ message: String) -> some View {
        Button(title) { asksToForgetKey = true }
            .confirmationDialog("\(title)?", isPresented: $asksToForgetKey) {
                Button("Zapomenout", role: .destructive) {
                    Task {
                        do { try await app.forgetHostKey(profile) } catch { problem = error.localizedDescription }
                    }
                }
            } message: {
                Text("\(message) Pokud je soubor s klíči poškozený, zapomenou se klíče všech počítačů.")
            }
    }

    private var usesTunnel: Binding<Bool> {
        Binding {
            profile.tunnel != nil
        } set: { isOn in
            profile.tunnel = isOn ? .init(username: profile.username) : nil
            if isOn { profile.pictureMode = .standard }
        }
    }

    private var tunnel: Binding<ConnectionProfile.Tunnel> {
        Binding { profile.tunnel ?? .init() } set: { profile.tunnel = $0 }
    }
}

/// Pole s popiskem vlevo na všech platformách; samotné `TextField` ho na iOS nezobrazí.
private struct LabeledField: View {
    let title: String
    @Binding var text: String
    let prompt: String

    init(_ title: String, text: Binding<String>, prompt: String) {
        self.title = title
        _text = text
        self.prompt = prompt
    }

    var body: some View {
        LabeledContent(title) {
            TextField(title, text: $text, prompt: Text(prompt)).labelsHidden().multilineTextAlignment(.trailing)
        }
    }
}

/// Neplatný text zůstane v poli vidět a port je zatím 0, takže profil nejde uložit.
private struct PortField: View {
    @Binding var port: UInt16
    @State private var text: String

    init(port: Binding<UInt16>) {
        _port = port
        _text = State(initialValue: String(port.wrappedValue))
    }

    private static func port(in text: String) -> UInt16 { UInt16(text.trimmingCharacters(in: .whitespaces)) ?? 0 }

    var body: some View {
        TextField("Port", text: $text).labelsHidden().multilineTextAlignment(.trailing)
            .foregroundStyle(port == 0 ? .red : .primary)
            .onChange(of: text) { port = Self.port(in: text) }
            #if os(iOS)
            // Číselník iPadu po psaní v jiném poli spolkne první ťuknutí na tlačítko pod ním.
            .keyboardType(UIDevice.current.userInterfaceIdiom == .pad ? .numbersAndPunctuation : .numberPad)
            #endif
    }
}

extension View {
    /// Pole pro adresy a jména účtů: bez oprav a velkých písmen.
    func plainInput() -> some View {
        #if os(iOS)
        autocorrectionDisabled().textInputAutocapitalization(.never).keyboardType(.URL)
        #else
        autocorrectionDisabled()
        #endif
    }
}
