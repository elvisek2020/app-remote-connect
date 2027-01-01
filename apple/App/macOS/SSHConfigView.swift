import RemoteKit
import SwiftUI

/// Servery z nastavení `ssh`. Ukáže, co v něm je, a vybrané přidá jako připojení. Nic ze souboru nespouští.
struct SSHConfigView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var file: URL
    /// Dostane připojení, která přibyla.
    private let onImport: ([UUID]) -> Void
    @State private var config: SSHConfig?
    /// Servery, které v seznamu už jsou, a jak se tam jmenují.
    @State private var existing: [UUID: String] = [:]
    @State private var chosen: Set<UUID> = []
    @State private var includesKeys = false
    @State private var folder: UUID?
    @State private var picksFile = false
    @State private var work: Task<Void, Never>?
    @State private var result: SSHConfigResult?
    @State private var problem: String?

    private static let home = FileManager.default.homeDirectoryForCurrentUser

    init(file: URL? = nil, onImport: @escaping ([UUID]) -> Void = { _ in }) {
        _file = State(initialValue: file ?? Self.home.appending(path: ".ssh/config"))
        self.onImport = onImport
    }

    private var hosts: [SSHConfig.Host] { config?.hosts ?? [] }

    var body: some View {
        FormSheet(title: "Import z nastavení ssh", height: 480, cancel: result == nil && work == nil ? { dismiss() } : nil, confirm: confirm) {
            if let result { summary(result) } else { choices }
        }
        .task(id: file) { await load() }
        .fileImporter(isPresented: $picksFile, allowedContentTypes: [.item]) { result in
            switch result {
            case .success(let url): file = url
            case .failure(let error): problem = error.localizedDescription
            }
        }
        .fileDialogDefaultDirectory(Self.home.appending(path: ".ssh"))
        .fileDialogBrowserOptions(.includeHiddenFiles)
    }

    private var confirm: FormAction {
        if result != nil { return .init(title: "Hotovo") { dismiss() } }
        return .init(title: "Přidat", isEnabled: !chosen.isEmpty, isWorking: work != nil, perform: save)
    }

    @ViewBuilder private var choices: some View {
        Section {
            LabeledContent("Soubor") {
                HStack(spacing: 10) {
                    Text((file.path as NSString).abbreviatingWithTildeInPath).lineLimit(1).truncationMode(.middle)
                    Button("Vybrat jiný…") { picksFile = true }
                }
            }
            if let problem { Label(problem, systemImage: "exclamationmark.triangle").foregroundStyle(.red) }
            if config != nil, hosts.isEmpty { Text("Není tu žádný server, který by šel přidat.").foregroundStyle(.secondary) }
        }
        if !hosts.isEmpty {
            Section("Servery") { ForEach(hosts) { row($0) } }
            Section {
                Picker(selection: $folder) {
                    Text("Bez složky").tag(UUID?.none)
                    FolderOptions(tree: app.tree)
                } label: {
                    Text("Složka")
                } currentValueLabel: {
                    Text(folder.flatMap { app.folders[$0]?.name } ?? "Bez složky")
                }
                Toggle("Importovat i klíče", isOn: $includesKeys)
            } footer: {
                Text(includesKeys
                    ? "Soukromé klíče z IdentityFile se uloží do Klíčenky\(app.syncsSecrets ? " a přes iCloud i na ostatní zařízení" : ""). Na heslo ke klíči se aplikace zeptá."
                    : "Servery se budou přihlašovat heslem. Klíč jim můžeš vybrat i později.")
            }
        }
        if let skipped = config?.skipped, !skipped.isEmpty {
            Section("Nepřidá se") {
                ForEach(skipped, id: \.self) { item in
                    VStack(alignment: .leading, spacing: 2) {
                        Text(item.name)
                        Text(item.reason).font(.footnote).foregroundStyle(.secondary)
                    }
                }
            }
        }
        if let notes = config?.notes, !notes.isEmpty {
            Section("Co se nepoužilo") { ForEach(notes, id: \.self) { Text($0).font(.callout).foregroundStyle(.secondary) } }
        }
    }

    private func row(_ host: SSHConfig.Host) -> some View {
        Toggle(isOn: .init(get: { chosen.contains(host.id) }, set: { if $0 { chosen.insert(host.id) } else { chosen.remove(host.id) } })) {
            VStack(alignment: .leading, spacing: 2) {
                Text(host.profile.displayName)
                Text("\(host.profile.username) na \(host.profile.address)").font(.footnote).foregroundStyle(.secondary)
                if let name = existing[host.id] { Text("Už je v seznamu: \(name)").font(.footnote).foregroundStyle(.orange) }
                if includesKeys, let key = host.keyFile { Text("Klíč \(key.lastPathComponent)").font(.footnote).foregroundStyle(.secondary) }
            }
        }
        .disabled(work != nil)
    }

    @ViewBuilder private func summary(_ result: SSHConfigResult) -> some View {
        Section {
            if result.failures.isEmpty { Label("Hotovo", systemImage: "checkmark.circle").foregroundStyle(.green) }
            LabeledContent("Přidaná připojení", value: result.added, format: .number)
            if includesKeys { LabeledContent("SSH klíče", value: result.keys, format: .number) }
        } footer: {
            Text("Při prvním připojení ověříš otisk každého serveru.")
        }
        if !result.failures.isEmpty {
            Section("Nepodařilo se uložit") { ForEach(result.failures, id: \.self) { Text($0).font(.callout) } }
        }
    }

    private func load() async {
        (config, chosen, existing, problem) = (nil, [], [:], nil)
        let file = file, home = Self.home
        do {
            let read = try await Task.detached { try SSHConfig.read(file, home: home, account: NSUserName()) }.value
            guard !Task.isCancelled else { return }
            existing = app.library.duplicates(of: read.hosts)
            chosen = Set(read.hosts.map(\.id)).subtracting(existing.keys)
            config = read
        } catch {
            if !Task.isCancelled { problem = error.localizedDescription }
        }
    }

    private func save() {
        guard work == nil else { return }
        let selected = hosts.filter { chosen.contains($0.id) }
        work = Task {
            result = await app.add(selected, includesKeys: includesKeys, to: folder)
            work = nil
            onImport(selected.map(\.id).filter { app.profiles[$0] != nil })
        }
    }
}
