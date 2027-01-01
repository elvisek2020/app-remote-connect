import RemoteKit
import SwiftUI

/// Přihlášení připojení nebo tunelu: uložené přístupové údaje, nebo vlastní účet.
struct AccountSection: View {
    @Environment(AppModel.self) private var app
    @Binding var login: UUID?
    @Binding var username: String
    @Binding var method: SSHLoginMethod
    /// K serveru SSH jde i klíčem, k ploše jen heslem.
    let usesKeys: Bool
    var prompt = "Jméno účtu"
    /// Proč jsou údaje už vybrané.
    var note: String?
    @State private var newLogin: AccessLogin?

    private enum Choice: Hashable { case own, saved(UUID), new }

    private var saved: AccessLogin? { login.flatMap { app.logins[$0] } }

    var body: some View {
        Section {
            Picker("Přístupové údaje", selection: .init(get: { login.map(Choice.saved) ?? .own }, set: choose)) {
                Text("Vlastní").tag(Choice.own)
                if !app.logins.logins.isEmpty {
                    Divider()
                    ForEach(app.logins.logins) { Text($0.name).tag(Choice.saved($0.id)) }
                }
                if let login, saved == nil { Text("Údaje už tu nejsou").tag(Choice.saved(login)) }
                Divider()
                Text("Nové…").tag(Choice.new)
            }
            .sheet(item: $newLogin) { LoginEditor(login: $0, isNew: true) { login = $0.id } }
            if let saved {
                LabeledContent("Účet") {
                    VStack(alignment: .trailing, spacing: 1) {
                        Text(saved.username).foregroundStyle(.primary)
                        Text(app.summary(of: saved, usesKeys: usesKeys)).font(.footnote).foregroundStyle(.secondary)
                    }
                }
                .twoLineRow()
                .accessibilityElement(children: .combine)
            } else {
                LabeledField("Uživatel", text: $username, prompt: prompt).plainInput()
                if usesKeys { KeyFields(title: "Přihlásit se", none: "Heslem", device: "Klíčem zařízení", method: $method) }
            }
        } footer: {
            if saved == nil, usesKeys, let note = KeyFields.note(method) { Text(note) } else if let note { Text(note) }
        }
    }

    private func choose(_ choice: Choice) {
        switch choice {
        case .own: login = nil
        case .saved(let id): login = id
        // Co je napsané v tomhle okně, zůstane; údaje se vyberou až po uložení.
        case .new: newLogin = AccessLogin(name: username.trimmingCharacters(in: .whitespaces), username: username, method: usesKeys ? method : .password)
        }
    }
}

extension AppModel {
    /// Čím se přístupové údaje přihlašují, několika slovy.
    func summary(of login: AccessLogin, usesKeys: Bool = true) -> String {
        let password = hasPassword(login)
        guard usesKeys, let key = keyTitle(login.sshLoginMethod) else { return password ? "heslo je uložené" : "na heslo se zeptá" }
        return password ? "\(key) a heslo" : key
    }

    /// Nil je přihlášení heslem.
    func keyTitle(_ method: SSHLoginMethod) -> String? {
        switch method {
        case .password: nil
        case .deviceKey: "klíč zařízení"
        case .importedKey(let id): sshKeys.first { $0.id == id }.map { "klíč \($0.name)" } ?? "klíč, který tu není"
        }
    }
}
