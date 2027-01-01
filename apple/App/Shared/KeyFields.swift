import CryptoKit
import RemoteKit
import SwiftUI

/// Co o SSH klíči ukázat. Tajná část tu není.
struct KeyDescription {
    let name: String
    /// Řádek pro server do souboru `~/.ssh/authorized_keys`.
    let line: String
    let algorithm: String
    let fingerprint: String

    init(_ key: SSHKeyInfo) {
        (name, line) = (key.name, key.authorizedKeysLine)
        (algorithm, fingerprint) = (Self.title(key.algorithm), key.fingerprint)
    }

    /// Klíč tohoto zařízení.
    init?(deviceLine line: String) {
        let parts = line.split(separator: " ")
        guard parts.count >= 2, let data = Data(base64Encoded: String(parts[1])) else { return nil }
        (name, self.line) = ("Klíč zařízení", line)
        algorithm = Self.title(String(parts[0]))
        fingerprint = "SHA256:" + Data(SHA256.hash(data: data)).base64EncodedString().replacing("=", with: "")
    }

    var shortFingerprint: String { fingerprint.count > 20 ? "\(fingerprint.prefix(13))…\(fingerprint.suffix(5))" : fingerprint }

    /// Otisk k zobrazení. Systém by ho na konci řádku rozdělil spojovníkem, který v něm není; takhle se zalomí kdekoli a beze změny.
    /// Kopírovat se musí původní text.
    static func breakable(_ fingerprint: String) -> String { fingerprint.map(String.init).joined(separator: "\u{200B}") }

    /// Název druhu klíče z jeho jména v SSH.
    static func title(_ algorithm: String) -> String {
        switch algorithm {
        case "ssh-ed25519": "Ed25519"
        case "ssh-rsa": "RSA"
        case "ecdsa-sha2-nistp256": "ECDSA P-256"
        case "ecdsa-sha2-nistp384": "ECDSA P-384"
        case "ecdsa-sha2-nistp521": "ECDSA P-521"
        default: algorithm
        }
    }
}

/// Klíč na jednom řádku, všechno ostatní je v nabídce.
struct KeyRow: View {
    @Environment(AppModel.self) private var app
    let key: KeyDescription
    /// Importovaný klíč, který jde smazat. Klíč zařízení je napořád.
    var imported: SSHKeyInfo?
    /// Klíč už v zařízení není a po zapnutí synchronizace se nevrátí.
    var onDelete: () -> Void = {}
    @State private var isCopied = false
    @State private var showsFingerprint = false
    @State private var asksToDelete = false
    @State private var problem: String?

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: "key.fill").foregroundStyle(.secondary).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 1) {
                Text(key.name).lineLimit(1).truncationMode(.middle)
                if isCopied {
                    HStack(spacing: 4) {
                        Image(systemName: "checkmark").accessibilityHidden(true)
                        Text("Veřejný klíč je ve schránce")
                    }
                    .foregroundStyle(.green).font(.footnote)
                } else {
                    Text("\(key.algorithm), \(key.shortFingerprint)").font(.footnote).foregroundStyle(.secondary).lineLimit(1)
                }
            }
            .accessibilityElement(children: .combine)
            Spacer(minLength: 8)
            Menu("Možnosti klíče \(key.name)", systemImage: "ellipsis.circle") {
                Button("Zkopírovat veřejný klíč", systemImage: "doc.on.doc", action: copy)
                Button("Zobrazit celý otisk", systemImage: "number") { showsFingerprint = true }
                if imported != nil {
                    Divider()
                    Button("Smazat klíč…", systemImage: "trash", role: .destructive) { asksToDelete = true }
                }
            }
            .labelStyle(.iconOnly).menuIndicator(.hidden).fixedSize()
            #if os(macOS)
            .buttonStyle(.borderless)
            #endif
        }
        .twoLineRow()
        .task(id: isCopied) {
            guard isCopied, (try? await Task.sleep(for: .seconds(3))) != nil else { return }
            withAnimation { isCopied = false }
        }
        .alert("Otisk: \(key.name)", isPresented: $showsFingerprint) {
            Button("Zkopírovat otisk") { app.pasteboard.setPlainText(key.fingerprint) }
            Button("Hotovo", role: .cancel) {}
        } message: {
            Text(KeyDescription.breakable(key.fingerprint))
        }
        .confirmationDialog("Smazat klíč \(key.name)?", isPresented: $asksToDelete, titleVisibility: .visible) {
            Button("Smazat", role: .destructive, action: delete)
        } message: {
            Text(deletionNote)
        }
        .problemAlert($problem)
    }

    private func copy() {
        app.pasteboard.setPlainText(key.line)
        withAnimation { isCopied = true }
        AccessibilityNotification.Announcement("Veřejný klíč je ve schránce").post()
    }

    private var returns: Bool { imported.map { app.sync.deletionReach(key: $0.id) == .untilTurnedOn } ?? false }

    private var deletionNote: String {
        guard let imported else { return "" }
        let users = app.users(of: imported).names
        return "Původní soubor ani servery se nezmění." + (returns ? "" : " Z aplikace klíč nepůjde obnovit.") + app.sync.deletionReach(key: imported.id).note
            + (users.isEmpty ? "" : " \(returns ? "Do té doby se na heslo zeptají" : "Na heslo se přepnou"): \(users.joined(separator: ", ")).")
    }

    private func delete() {
        guard let imported else { return }
        let returns = returns
        do { try app.deleteKey(imported) } catch { problem = error.localizedDescription }
        if !returns, !app.sshKeys.contains(imported) { onDelete() }
    }
}

/// Výběr SSH klíče a pod ním vybraný klíč. Importovat jde rovnou z výběru.
struct KeyFields: View {
    @Environment(AppModel.self) private var app
    let title: String
    /// Popisky pro přihlášení bez klíče a klíčem zařízení.
    let none: String, device: String
    @Binding var method: SSHLoginMethod
    @State private var importsKey = false
    @State private var deviceKey: KeyDescription?
    @State private var problem: String?

    private enum Choice: Hashable { case method(SSHLoginMethod), importing }

    var body: some View {
        Picker(title, selection: .init(get: { Choice.method(method) }, set: { choice in
            switch choice {
            case .method(let new): method = new
            case .importing: importsKey = true
            }
        })) {
            Text(none).tag(Choice.method(.password))
            Text(device).tag(Choice.method(.deviceKey))
            ForEach(app.sshKeys) { Text($0.name).tag(Choice.method(.importedKey($0.id))) }
            if case .importedKey(let id) = method, selected == nil { Text("Klíč už tu není").tag(Choice.method(.importedKey(id))) }
            Divider()
            Text("Importovat klíč…").tag(Choice.importing)
        }
        .sheet(isPresented: $importsKey) { ImportKeyView { method = .importedKey($0.id) } }
        .onChange(of: method, initial: true) {
            guard method == .deviceKey, deviceKey == nil else { return }
            do { deviceKey = KeyDescription(deviceLine: try app.publicKeyLine()) } catch { problem = error.localizedDescription }
        }
        .problemAlert($problem)
        if let selected {
            KeyRow(key: KeyDescription(selected), imported: selected) { method = .password }
        } else if method == .deviceKey, let deviceKey {
            KeyRow(key: deviceKey)
        }
    }

    private var selected: SSHKeyInfo? {
        if case .importedKey(let id) = method { app.sshKeys.first { $0.id == id } } else { nil }
    }

    /// Co je k vybranému způsobu potřeba vědět hned.
    static func note(_ method: SSHLoginMethod) -> String? {
        switch method {
        case .password: nil
        case .deviceKey: "Veřejný klíč z nabídky ⋯ přidej na serveru do ~/.ssh/authorized_keys. Do té doby se aplikace zeptá na heslo."
        case .importedKey: "Když server klíč nepřijme, zeptá se aplikace na heslo."
        }
    }
}
