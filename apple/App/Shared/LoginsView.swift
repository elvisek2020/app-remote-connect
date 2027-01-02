import RemoteKit
import SwiftUI

/// Správa přístupových údajů a SSH klíčů.
struct LoginsView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var sheet: Sheet?
    @State private var deleted: AccessLogin?
    @State private var deviceKey: KeyDescription?
    @State private var problem: String?

    private enum Sheet: Identifiable {
        case login(AccessLogin), importedKey, takeover

        var id: String {
            switch self {
            case .login(let login): login.id.uuidString
            case .importedKey: "key"
            case .takeover: "takeover"
            }
        }
    }

    var body: some View {
        FormSheet(title: "Přístupové údaje", height: 440, confirm: .init(title: "Hotovo") { dismiss() }) {
            Section {
                ForEach(app.logins.logins) { login in
                    ItemRow(title: login.name, detail: "\(login.username), \(app.summary(of: login))", usage: usage(login)) { sheet = .login(login) }
                        .itemActions(edit: { sheet = .login(login) }, delete: { deleted = login })
                }
                Button("Přidat údaje…", systemImage: "plus") { sheet = .login(AccessLogin()) }
                Button("Převzít z připojení…", systemImage: "arrow.down.to.line") { sheet = .takeover }
                    .disabled(app.profiles.profiles.isEmpty && app.tunnels.tunnels.isEmpty)
            } footer: {
                Text(app.logins.logins.isEmpty
                    ? "Účet s heslem nebo klíčem uložíš jednou a použiješ ho u víc připojení. Když se heslo změní, opravíš ho jen tady."
                    : "Změna platí hned pro všechna připojení, která údaje používají.")
            }
            Section("SSH klíče") {
                if let deviceKey { KeyRow(key: deviceKey) }
                ForEach(app.sshKeys) { KeyRow(key: KeyDescription($0), imported: $0) }
                Button("Importovat klíč…", systemImage: "square.and.arrow.down") { sheet = .importedKey }
            }
            if !app.logins.unreadableFiles.isEmpty {
                Section { Text("Nešlo načíst: \(app.logins.unreadableFiles.joined(separator: ", "))").font(.footnote).foregroundStyle(.secondary) }
            }
        }
        .sheet(item: $sheet) { sheet in
            switch sheet {
            case .login(let login): LoginEditor(login: login, isNew: app.logins[login.id] == nil)
            case .importedKey: ImportKeyView { _ in }
            case .takeover: TakeoverView()
            }
        }
        .loginDeletion($deleted)
        .problemAlert($problem)
        .onAppear { do { deviceKey = KeyDescription(deviceLine: try app.publicKeyLine()) } catch { problem = error.localizedDescription } }
    }

    private func usage(_ login: AccessLogin) -> String {
        let users = app.users(of: login)
        if users.count == 0 { return "Nepoužívá se" }
        return usersText(users)
    }
}

/// „3 připojení a 1 tunel“
func usersText(_ users: LoginUsers) -> String {
    [
        users.profiles.isEmpty ? nil : "\(users.profiles.count) připojení",
        users.tunnels.isEmpty ? nil : counted(users.tunnels.count, "tunel", "tunely", "tunelů"),
    ].compactMap(\.self).joined(separator: " a ")
}

/// Řádek správy: název, podrobnosti a kdo položku používá. Klepnutí ji otevře.
struct ItemRow: View {
    let title: String, detail: String, usage: String
    let open: () -> Void
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize

    var body: some View {
        Button(action: open) {
            HStack(spacing: 12) {
                let layout = dynamicTypeSize.isAccessibilitySize ? AnyLayout(VStackLayout(alignment: .leading)) : AnyLayout(HStackLayout(spacing: 12))
                layout {
                    VStack(alignment: .leading, spacing: 1) {
                        Text(title).foregroundStyle(Color.primary)
                        Text(detail).font(.footnote).foregroundStyle(.secondary)
                    }
                    if !dynamicTypeSize.isAccessibilitySize { Spacer(minLength: 0) }
                    Text(usage).font(.footnote).foregroundStyle(.secondary)
                }
                if dynamicTypeSize.isAccessibilitySize { Spacer(minLength: 0) }
                Image(systemName: "chevron.right").font(.footnote.weight(.semibold)).foregroundStyle(.tertiary).accessibilityHidden(true)
            }
            .twoLineRow()
            .contentShape(.rect)
        }
        .buttonStyle(.plain)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(.isButton)
        .accessibilityHint("Otevře úpravu")
    }
}

extension View {
    fileprivate func loginDeletion(_ login: Binding<AccessLogin?>, onDelete: @escaping () -> Void = {}) -> some View {
        modifier(LoginDeletion(login: login, onDelete: onDelete))
    }

    /// Upravit a smazat podržením, pravým tlačítkem i tažením do strany.
    func itemActions(edit: @escaping () -> Void, delete: @escaping () -> Void) -> some View {
        contextMenu {
            Button("Upravit", systemImage: "pencil", action: edit)
            Divider()
            Button("Smazat…", systemImage: "trash", role: .destructive, action: delete)
        }
        .swipeActions {
            Button("Smazat", systemImage: "trash", role: .destructive, action: delete)
            Button("Upravit", systemImage: "pencil", action: edit)
        }
    }
}

private struct LoginDeletion: ViewModifier {
    @Environment(AppModel.self) private var app
    @Binding var login: AccessLogin?
    let onDelete: () -> Void
    @State private var problem: String?

    func body(content: Content) -> some View {
        content
            .alert(
                "Smazat údaje \(login?.name ?? "")?", isPresented: .init(get: { login != nil }, set: { if !$0 { login = nil } }),
                presenting: login
            ) { login in
                Button("Smazat", role: .destructive) {
                    do {
                        try app.delete(login)
                        onDelete()
                    } catch { problem = error.localizedDescription }
                }
                Button("Zrušit", role: .cancel) {}
            } message: { login in
                let users = app.users(of: login).names
                Text((users.isEmpty ? "Žádné připojení je nepoužívá." : "Používá je: \(users.joined(separator: ", ")). Zůstane v nich jméno a na heslo se aplikace zeptá.")
                    + app.sync.deletionReach(login: login.id).note)
            }
            .problemAlert($problem)
    }
}

/// Jedny přístupové údaje. Uložené heslo se nikdy neukazuje, jde jen změnit nebo odebrat.
struct LoginEditor: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var login: AccessLogin
    private let original: AccessLogin
    private let isNew: Bool
    private let onSave: (AccessLogin) -> Void
    @State private var password = ""
    @State private var passwordState = PasswordState.entered
    @State private var deleted: AccessLogin?
    @State private var problem: String?
    @FocusState private var isPasswordFocused: Bool

    private enum PasswordState { case saved, entered, removed }

    init(login: AccessLogin, isNew: Bool, onSave: @escaping (AccessLogin) -> Void = { _ in }) {
        _login = State(initialValue: login)
        original = login
        self.isNew = isNew
        self.onSave = onSave
    }

    var body: some View {
        FormSheet(
            title: isNew ? "Nové přístupové údaje" : "Upravit údaje", isChanged: login != original || !password.isEmpty || passwordState == .removed,
            cancel: { dismiss() }, confirm: .init(title: "Uložit", isEnabled: login.isComplete, perform: save)
        ) {
            Section {
                LabeledField("Název", text: $login.name, prompt: "Třeba Správce serverů")
                LabeledField("Uživatel", text: $login.username, prompt: "Jméno nebo e-mail účtu").plainInput()
                passwordRow
            } footer: {
                if login.name.count > ConnectionFolder.longestName {
                    Text("Název může mít nejvýš \(ConnectionFolder.longestName) znaků.").foregroundStyle(.red)
                } else if passwordState == .removed {
                    Text("Heslo se odebere po uložení. Aplikace se na něj zeptá při připojení.")
                } else {
                    Text(app.syncsSecrets ? "Heslo je jen v Klíčence, i na ostatních zařízeních se synchronizací." : "Heslo je jen v Klíčence tohoto zařízení.")
                }
            }
            Section {
                KeyFields(title: "SSH klíč", none: "Žádný", device: "Klíč zařízení", method: $login.sshLoginMethod)
            } footer: {
                Text(KeyFields.note(login.sshLoginMethod) ?? "Klíč se použije jen pro Terminal / SSH a SSH tunely.")
            }
        } extra: {
            if !isNew { Button("Smazat údaje…", role: .destructive) { deleted = original } }
        }
        .onAppear { if !isNew, passwordState == .entered, password.isEmpty, app.hasPassword(original) { passwordState = .saved } }
        .loginDeletion($deleted) { dismiss() }
        .problemAlert($problem)
    }

    @ViewBuilder private var passwordRow: some View {
        switch passwordState {
        case .entered:
            LabeledContent("Heslo") {
                SecureField("Heslo", text: $password, prompt: Text("Zeptá se při připojení")).labelsHidden().multilineTextAlignment(.trailing)
                    .focused($isPasswordFocused)
                    #if os(iOS)
                    // Jinak systém po uložení nabídne uložit heslo k serveru i do Hesel.
                    .textContentType(.oneTimeCode)
                    #endif
                    .passwordInput()
            }
        case .saved:
            savedPassword("uložené") {
                Button("Změnit") {
                    passwordState = .entered
                    isPasswordFocused = true
                }
                .accessibilityLabel("Změnit heslo")
                Button("Odebrat", role: .destructive) { passwordState = .removed }.accessibilityLabel("Odebrat heslo")
            }
        case .removed:
            savedPassword("odebere se") { Button("Vrátit") { passwordState = .saved }.accessibilityLabel("Vrátit heslo") }
        }
    }

    private func savedPassword(_ state: String, @ViewBuilder buttons: () -> some View) -> some View {
        HStack(spacing: 14) {
            Text("Heslo")
            Spacer(minLength: 0)
            Text(state).foregroundStyle(.secondary)
            buttons().buttonStyle(.borderless)
        }
    }

    private func save() {
        do {
            let edit: PasswordEdit = switch passwordState {
            case .saved: .keep
            case .entered: password.isEmpty ? .keep : .set(password)
            case .removed: .remove
            }
            try app.save(login, password: edit, editedFrom: isNew ? nil : original)
            // S vyplněným polem by systém po zavření okna nabídl uložit heslo k serveru i do Hesel.
            password = ""
            onSave(login)
            dismiss()
        } catch {
            problem = error.localizedDescription
        }
    }
}
