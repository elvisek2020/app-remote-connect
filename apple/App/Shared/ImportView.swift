import RemoteKit
import SwiftUI

/// Otevře soubor s připojeními, ukáže, co v něm je, a po potvrzení to uloží.
struct ImportView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let file: OpenedFile
    /// Dostane připojení, která přibyla.
    var onImport: ([UUID]) -> Void = { _ in }
    @State private var password = ""
    @State private var content: ConnectionImport?
    @State private var preview: ImportPreview?
    @State private var overwrites = false
    @State private var result: ImportResult?
    @State private var problem: String?
    @State private var work: Task<Void, Never>?
    @FocusState private var isPasswordFocused: Bool

    /// Víc názvů než tolik nikdo číst nebude.
    private static let listed = 12

    var body: some View {
        NavigationStack {
            Form {
                if let result { summary(result) } else if let preview { choices(preview) } else { unlock }
                if let problem {
                    Section { Label(problem, systemImage: "exclamationmark.triangle").foregroundStyle(.red) }
                }
            }
            .formStyle(.grouped)
            .navigationTitle("Import připojení")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .toolbar {
                if result == nil {
                    ToolbarItem(placement: .cancellationAction) { Button("Zrušit") { dismiss() } }
                }
                ToolbarItem(placement: .confirmationAction) {
                    if result != nil {
                        Button("Hotovo") { dismiss() }
                    } else if work != nil {
                        ProgressView()
                    } else if let preview {
                        Button("Importovat", action: save).disabled(isEmpty(preview))
                    } else {
                        Button("Otevřít", action: open).disabled(password.isEmpty)
                    }
                }
            }
        }
        .interactiveDismissDisabled(work != nil)
        .onDisappear { work?.cancel() }
        .onChange(of: overwrites) { show() }
        #if os(macOS)
        .frame(width: 440, height: 440)
        #endif
    }

    private var unlock: some View {
        Section {
            LabeledContent("Soubor") { Text(file.name).lineLimit(1).truncationMode(.middle) }
            SecureField("Heslo k souboru", text: $password).focused($isPasswordFocused).onSubmit(open)
        } footer: {
            Text("Heslo zvolené při exportu.")
        }
        .disabled(work != nil)
        .onAppear { isPasswordFocused = true }
    }

    @ViewBuilder private func choices(_ preview: ImportPreview) -> some View {
        if !preview.newProfiles.isEmpty { list("Nová připojení", preview.newProfiles) }
        if !preview.existingProfiles.isEmpty {
            list("Už tu jsou", preview.existingProfiles)
            Section {
                Picker("Co s nimi", selection: $overwrites) {
                    Text("Nechat, jak jsou").tag(false)
                    Text("Přepsat podle souboru").tag(true)
                }
                .pickerStyle(.inline).labelsHidden()
            } footer: {
                Text("Přepsat znamená vzít ze souboru i adresu, účet a složku. Heslo, které v souboru není, zůstane, pokud se nezměnil server nebo účet.")
            }
        }
        Section {
            count("Složky", preview.folderCount)
            count("Hesla", preview.passwordCount)
            count("SSH klíče", preview.keyCount)
            if preview.withoutKeyCount > 0 { count("Bez svého SSH klíče, přihlásí se heslem", preview.withoutKeyCount) }
        } header: {
            Text("Spolu s nimi")
        } footer: {
            if isEmpty(preview) {
                Text(preview.skipped.isEmpty && !preview.existingProfiles.isEmpty ? "Není co importovat, všechno už tu je." : "Není co importovat.")
            }
        }
        if !preview.skipped.isEmpty {
            Section("Neuloží se") {
                ForEach(ImportSkip.allCases.filter { preview.skipped[$0] != nil }, id: \.self) { count($0.text, preview.skipped[$0] ?? 0) }
            }
        }
    }

    private func summary(_ result: ImportResult) -> some View {
        Group {
            Section {
                if result.failures.isEmpty {
                    Label("Import je hotový", systemImage: "checkmark.circle").foregroundStyle(.green)
                }
                count("Přidaná připojení", result.added)
                if result.overwritten > 0 { count("Přepsaná", result.overwritten) }
                if result.kept > 0 { count("Beze změny", result.kept) }
                count("Složky", result.folders)
                count("Hesla", result.passwords)
                count("SSH klíče", result.keys)
                if result.withoutKey > 0 { count("Bez svého SSH klíče, přihlásí se heslem", result.withoutKey) }
            } footer: {
                Text("Při prvním připojení k SSH serveru nebo k Windows ověříš jejich otisk znovu.")
            }
            if !result.failures.isEmpty {
                Section("Nepodařilo se uložit") {
                    ForEach(Array(result.failures.enumerated()), id: \.offset) { Text($0.element).font(.callout) }
                }
            }
        }
    }

    private func list(_ title: String, _ profiles: [ConnectionProfile]) -> some View {
        Section("\(title): \(profiles.count)") {
            ForEach(profiles.prefix(Self.listed)) { profile in
                Label(profile.displayName, systemImage: profile.kind.symbol).lineLimit(1)
            }
            if profiles.count > Self.listed { Text("a další (\(profiles.count - Self.listed))").foregroundStyle(.secondary) }
        }
    }

    private func count(_ title: String, _ number: Int) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Text(title)
            Spacer()
            Text(number, format: .number).foregroundStyle(.secondary)
        }
        .accessibilityElement(children: .combine)
    }

    private func isEmpty(_ preview: ImportPreview) -> Bool {
        preview.newProfiles.isEmpty && !(overwrites && !preview.existingProfiles.isEmpty) && preview.folderCount == 0 && preview.keyCount == 0
    }

    private func open() {
        guard !password.isEmpty, work == nil else { return }
        problem = nil
        work = Task {
            defer { work = nil }
            do {
                let opened = try await ConnectionImport.open(file.data, password: password)
                guard !Task.isCancelled else { return }
                content = opened
                password = ""
                show()
            } catch {
                if !Task.isCancelled { problem = error.localizedDescription }
            }
        }
    }

    private func show() {
        guard let content else { return }
        do {
            preview = try app.preview(content, overwriting: overwrites)
            problem = nil
        } catch {
            problem = error.localizedDescription
        }
    }

    private func save() {
        guard let content else { return }
        result = app.apply(content, overwriting: overwrites)
        onImport(preview?.newProfiles.map(\.id) ?? [])
        problem = nil
        self.content = nil
    }
}

extension ImportSkip {
    fileprivate var text: String {
        switch self {
        case .newerVersion: "Připojení a složky z novější verze aplikace"
        case .unknownKind: "Položky, které tahle verze nezná"
        case .invalid: "Připojení a složky s neplatnými údaji"
        case .unreadableHere: "Připojení a složky, které tu jsou v poškozeném nebo novějším souboru"
        case .key: "SSH klíče, které neprošly kontrolou"
        case .foreignPassword: "Hesla, která patří jinému serveru nebo účtu"
        case .longPassword: "Hesla, která jsou moc dlouhá"
        }
    }
}
