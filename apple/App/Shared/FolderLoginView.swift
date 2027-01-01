import RemoteKit
import SwiftUI

/// Nastaví přístupové údaje připojením ve složce i v podsložkách. Složka si nic nepamatuje, údaje dostane každé připojení zvlášť.
struct FolderLoginView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let folder: ConnectionFolder
    @State private var items: [Item] = []
    @State private var choice = Choice.unset
    @State private var newLogin: AccessLogin?
    @State private var problem: String?

    private struct Item: Identifiable {
        /// Podoba, kterou uživatel vidí. Co mezitím vede jinam, tomu se údaje nenastaví.
        let profile: ConnectionProfile
        /// Podsložka, ve které je.
        let folder: String?
        var isChosen = true
        var id: UUID { profile.id }
    }

    private enum Choice: Hashable {
        /// Připojení mají údaje různé a uživatel zatím nevybral.
        case unset
        case own, saved(UUID), new
    }

    private var chosenLogin: AccessLogin? { if case .saved(let id) = choice { app.logins[id] } else { nil } }

    /// Co se potvrzením změní.
    private var changed: [ConnectionProfile] {
        guard chosenLogin != nil || choice == .own else { return [] }
        return items.filter { $0.isChosen && $0.profile.login != chosenLogin?.id }.map(\.profile)
    }

    var body: some View {
        FormSheet(
            title: "Údaje pro složku \(folder.name)", height: 460, cancel: { dismiss() },
            confirm: .init(title: "Nastavit", isEnabled: !changed.isEmpty, perform: save)
        ) {
            Section {
                Picker("Přístupové údaje", selection: .init(get: { choice }, set: choose)) {
                    if choice == .unset { Text("Vybrat").tag(Choice.unset) }
                    Text("Bez společných údajů").tag(Choice.own)
                    if !app.logins.logins.isEmpty {
                        Divider()
                        ForEach(app.logins.logins) { Text($0.name).tag(Choice.saved($0.id)) }
                    }
                    Divider()
                    Text("Nové…").tag(Choice.new)
                }
                .sheet(item: $newLogin) { LoginEditor(login: $0, isNew: true) { choice = .saved($0.id) } }
            } footer: {
                Text(explanation)
            }
            Section("Připojení") {
                ForEach($items) { $item in
                    Toggle(isOn: $item.isChosen) {
                        VStack(alignment: .leading, spacing: 2) {
                            Text([item.profile.displayName, item.folder].compactMap(\.self).joined(separator: " · "))
                            // I s obvyklým portem: tady se rozhoduje, kam půjde heslo.
                            Text("\(item.profile.kind.title), \(item.profile.endpoint.description)\(item.profile.sshTunnel == nil ? "" : " přes SSH")").font(.footnote).foregroundStyle(.secondary)
                            Text(current(item.profile)).font(.footnote).foregroundStyle(.secondary)
                        }
                    }
                    .twoLineRow()
                }
            }
        }
        .onAppear { if items.isEmpty { load() } }
        .problemAlert($problem)
    }

    private var explanation: String {
        if let login = chosenLogin { return "Účet \(login.username), \(app.summary(of: login)). Heslo z údajů se pošle všem zaškrtnutým serverům." }
        return choice == .own
            ? "Zaškrtnutým připojením zůstane jméno účtu a na heslo se zeptají. Která mají vlastní účet, zůstanou beze změny."
            : "Vyber, čím se mají připojení v téhle složce a v podsložkách přihlašovat."
    }

    private func current(_ profile: ConnectionProfile) -> String {
        if let login = profile.login.flatMap({ app.logins[$0] }) { return "Teď má údaje \(login.name)" }
        return profile.username.isEmpty ? "Teď nemá žádný účet" : "Teď má vlastní účet \(profile.username)"
    }

    private func choose(_ choice: Choice) { if choice == .new { newLogin = AccessLogin(name: folder.name) } else { self.choice = choice } }

    private func load() {
        let tree = app.tree
        items = tree.allProfiles(in: folder.id).filter { $0.kind != .web }.map { profile in
            let inner = tree.folder(of: profile)
            return Item(profile: profile, folder: inner?.id == folder.id ? nil : inner?.name)
        }
        // Předvybrané jsou jen údaje, které mají všechna.
        let logins = Set(items.map { $0.profile.login.flatMap { app.logins[$0]?.id } })
        if choice == .unset, logins.count == 1, let login = logins.first { choice = login.map(Choice.saved) ?? .own }
    }

    private func save() {
        let failures = app.assign(login: chosenLogin?.id, to: changed)
        if failures.isEmpty { return dismiss() }
        // Zbytek už údaje má; okno ukáže, kterých se to netýká.
        load()
        problem = failures.joined(separator: "\n")
    }
}
