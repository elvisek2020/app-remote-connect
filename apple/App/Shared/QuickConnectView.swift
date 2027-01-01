import RemoteKit
import SwiftUI

/// Připojení na adresu, která v seznamu není. Nikam se neuloží.
struct QuickConnectView: View {
    @Environment(\.dismiss) private var dismiss
    @State private var text: String
    /// Druh, který uživatel vybral sám. Jinak platí odhad podle adresy.
    @State private var chosen: ConnectionProfile.Kind?
    @FocusState private var isFocused: Bool
    private let connect: (ConnectionProfile) -> Void

    init(address: String = "", connect: @escaping (ConnectionProfile) -> Void) {
        _text = State(initialValue: address)
        self.connect = connect
    }

    private var reading: QuickAddress.Reading { QuickAddress.read(text) }
    private var address: QuickAddress? { if case .address(let address) = reading { address } else { nil } }
    private var kind: ConnectionProfile.Kind? { chosen ?? address?.kind }

    private var profile: ConnectionProfile? {
        guard let address, let kind else { return nil }
        let profile = address.profile(kind)
        return profile.isComplete ? profile : nil
    }

    private var problem: String? {
        if case .invalid(let reason) = reading { return reason }
        guard let address else { return nil }
        // Terminál se na účet nezeptá, patří do adresy.
        if kind == .ssh, address.username.isEmpty { return "Pro SSH napiš i účet, třeba jana@\(address.host)." }
        return kind == nil ? "Vyber druh připojení." : nil
    }

    var body: some View {
        FormSheet(title: "Rychlé připojení", cancel: { dismiss() }, confirm: .init(title: "Připojit", isEnabled: profile != nil, perform: start)) {
            Section {
                LabeledField("Adresa", text: $text, prompt: "jana@server.local:22 nebo rdp://pc.local").plainInput()
                    .focused($isFocused).submitLabel(.go).onSubmit(start)
                Picker("Druh", selection: .init(get: { kind }, set: { chosen = $0 })) {
                    if kind == nil { Text("Vybrat").tag(ConnectionProfile.Kind?.none) }
                    ForEach(ConnectionProfile.Kind.listed.filter { $0 != .web }, id: \.self) { Text($0.title).tag(ConnectionProfile.Kind?.some($0)) }
                }
            } footer: {
                VStack(alignment: .leading, spacing: 8) {
                    if let problem { Text(problem).foregroundStyle(.red) }
                    Text("Připojení se nikam neuloží, ani jeho heslo. Do seznamu ho můžeš přidat, až se připojíš.")
                }
            }
        }
        .onAppear { isFocused = true }
        // Napsané ssh:// nebo rdp:// má přednost před dřívější volbou.
        .onChange(of: text.contains("://")) { chosen = nil }
    }

    private func start() {
        guard let profile else { return }
        connect(profile)
        dismiss()
    }
}

/// Přidá běžící rychlé připojení do seznamu. U ostatních relací není vidět.
struct AddToListButton: View {
    @Environment(AppModel.self) private var app
    let session: any RemoteConnection

    var body: some View {
        if app.canAddToList(session) {
            Button("Uložit připojení", systemImage: "bookmark") { app.addToList(session) }.help("Přidat rychlé připojení do seznamu, bez hesla")
        }
    }
}
