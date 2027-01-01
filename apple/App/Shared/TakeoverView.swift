import RemoteKit
import SwiftUI

/// Z vlastních účtů u připojení a tunelů udělá společné přístupové údaje. Hesla se neukazují a po převzetí se nezadávají znovu.
struct TakeoverView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var items: [Item] = []
    @State private var result: TakeoverResult?
    @State private var problem: String?

    private struct Item: Identifiable {
        var proposal: LoginProposal
        var isChosen = true
        var id: UUID { proposal.id }
    }

    private var chosen: [LoginProposal] { items.filter(\.isChosen).map(\.proposal) }

    var body: some View {
        FormSheet(title: "Převzít z připojení", height: 400, cancel: result == nil && !items.isEmpty ? { dismiss() } : nil, confirm: confirm) {
            if let result {
                summary(result)
            } else if items.isEmpty {
                Section { Text("Žádné připojení nemá vlastní uložené heslo ani klíč, není co převzít.").foregroundStyle(.secondary) }
            } else {
                Section {
                    ForEach($items) { row($0) }
                } footer: {
                    Text("Stejný účet se stejným heslem a klíčem je jedna položka. Hesla se přesunou k údajům a znovu je zadávat nemusíš."
                        + (app.sync.isEnabled ? "\n\nNejdřív aktualizuj RemoteApps na všech zařízeních se zapnutou synchronizací. Připojení upravené ve starší verzi by se od údajů zase odpojilo." : ""))
                }
            }
        }
        .onAppear { if result == nil { load() } }
        .problemAlert($problem)
    }

    private var confirm: FormAction {
        if result != nil || items.isEmpty { return .init(title: "Hotovo") { dismiss() } }
        return .init(title: "Převzít", isEnabled: !chosen.isEmpty && chosen.allSatisfy { ConnectionFolder.validName($0.name) != nil }) { result = app.takeOver(chosen) }
    }

    private func row(_ item: Binding<Item>) -> some View {
        let proposal = item.wrappedValue.proposal
        return HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                if proposal.alreadyExists {
                    Text(proposal.name)
                    Text("Tyhle údaje už máš, položky se k nim jen připojí.").font(.footnote).foregroundStyle(.secondary)
                } else {
                    TextField("Název", text: item.proposal.name).labelsHidden().accessibilityLabel("Název údajů pro \(proposal.username)")
                        .disabled(!item.wrappedValue.isChosen)
                }
                Text(account(proposal)).font(.footnote).foregroundStyle(.secondary)
                Text("Pro: \(users(proposal))").font(.footnote).foregroundStyle(.secondary)
            }
            Toggle("Převzít \(proposal.name)", isOn: item.isChosen).labelsHidden()
        }
    }

    private func account(_ proposal: LoginProposal) -> String {
        [proposal.username, app.keyTitle(proposal.method), proposal.hasPassword ? "uložené heslo" : nil].compactMap(\.self).joined(separator: ", ")
    }

    private func users(_ proposal: LoginProposal) -> String {
        (proposal.profiles.compactMap { app.profiles[$0]?.displayName } + proposal.tunnels.compactMap { app.tunnels[$0].map { "tunel \($0.name)" } }).joined(separator: ", ")
    }

    @ViewBuilder private func summary(_ result: TakeoverResult) -> some View {
        Section {
            if result.failures.isEmpty { Label("Hotovo", systemImage: "checkmark.circle").foregroundStyle(.green) }
            LabeledContent("Nové přístupové údaje", value: result.added, format: .number)
            LabeledContent("Připojení a tunely, které je používají", value: result.switched, format: .number)
        }
        if !result.failures.isEmpty {
            Section("Nepodařilo se převzít") { ForEach(Array(result.failures.enumerated()), id: \.offset) { Text($0.element).font(.callout) } }
        }
    }

    private func load() {
        do { items = try app.loginProposals().map { Item(proposal: $0) } } catch { problem = error.localizedDescription }
    }
}
