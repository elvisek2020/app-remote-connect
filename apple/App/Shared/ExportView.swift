import RemoteKit
import SwiftUI

/// Uloží všechna připojení a složky do souboru zašifrovaného heslem.
struct ExportView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var includesSecrets = true
    @State private var password = ""
    @State private var repeated = ""
    @State private var document: ExportDocument?
    @State private var showsSaver = false
    /// Po uložení: co se do souboru nedostalo.
    @State private var missing: [String] = []
    @State private var isSaved = false
    @State private var problem: String?
    @State private var work: Task<Void, Never>?
    @FocusState private var focus: Field?

    private enum Field { case password, repeated }

    var body: some View {
        NavigationStack {
            Form {
                if isSaved { result } else { form }
                if let problem {
                    Section { Label(problem, systemImage: "exclamationmark.triangle").foregroundStyle(.red) }
                }
            }
            .formStyle(.grouped)
            .navigationTitle("Export připojení")
            #if os(iOS)
            .navigationBarTitleDisplayMode(.inline)
            #endif
            .toolbar {
                if !isSaved {
                    ToolbarItem(placement: .cancellationAction) { Button("Zrušit") { dismiss() } }
                }
                ToolbarItem(placement: .confirmationAction) {
                    if isSaved {
                        Button("Hotovo") { dismiss() }
                    } else if work != nil {
                        ProgressView()
                    } else {
                        Button("Exportovat", action: export).disabled(!canExport)
                    }
                }
            }
        }
        .interactiveDismissDisabled(work != nil)
        .onDisappear { work?.cancel() }
        .fileExporter(isPresented: $showsSaver, document: document, contentTypes: [.remoteAppsExport], defaultFilename: fileName) { result in
            document = nil
            switch result {
            case .success: finish()
            case .failure(let error): problem = "Soubor se nepodařilo uložit. \(error.localizedDescription)"
            }
        } onCancellation: {
            document = nil
        }
        #if os(macOS)
        .frame(width: 440, height: 380)
        #endif
    }

    @ViewBuilder private var form: some View {
        Section {
            Toggle("Včetně hesel a SSH klíčů", isOn: $includesSecrets)
        } footer: {
            Text("Všechna připojení a složky se uloží do jednoho zašifrovaného souboru. Otevře ho aplikace pro iPhone, iPad, Mac i Windows. Klíč zařízení a schválené servery se nepřenášejí.")
        }
        .disabled(work != nil)
        Section {
            SecureField("Heslo k souboru", text: $password).focused($focus, equals: .password).onSubmit { focus = .repeated }
            SecureField("Heslo znovu", text: $repeated).focused($focus, equals: .repeated).onSubmit { if canExport { export() } }
        } footer: {
            VStack(alignment: .leading, spacing: 8) {
                if let hint { Text(hint).foregroundStyle(.red) } else if password.isEmpty { Text("Aspoň \(ArchiveFile.shortestPassword) znaků.") }
                Text("Bez hesla soubor nikdo neotevře, ani ty. " + (includesSecrets
                    ? "Kdo má soubor i heslo k němu, dostane se do tvých počítačů."
                    : "Kdo má soubor i heslo k němu, uvidí adresy počítačů a jména účtů."))
            }
        }
        .disabled(work != nil)
    }

    private var result: some View {
        Section {
            Label("Připojení jsou uložená", systemImage: "checkmark.circle").foregroundStyle(.green)
            ForEach(missing, id: \.self) { Text($0).font(.callout) }
        } footer: {
            Text("Tohle v souboru chybí.")
        }
    }

    /// Připomínka až ve chvíli, kdy je co vytknout.
    private var hint: String? {
        if !password.isEmpty, !ArchiveFile.isLongEnough(password), focus != .password { return "Heslo musí mít aspoň \(ArchiveFile.shortestPassword) znaků." }
        if !repeated.isEmpty, !password.hasPrefix(repeated) { return "Hesla nejsou stejná." }
        return nil
    }

    private var canExport: Bool { ArchiveFile.isLongEnough(password) && password == repeated }

    private var fileName: String { "RemoteApps \(Date.now.formatted(.iso8601.year().month().day()))" }

    private func export() {
        guard canExport, work == nil else { return }
        problem = nil
        focus = nil
        work = Task {
            defer { work = nil }
            do {
                // Hesla se z Klíčenky čtou až po ověření.
                if includesSecrets { guard try await OwnerCheck.confirm() else { return } }
                let content = try app.makeExport(includesSecrets: includesSecrets)
                let data = try await content.encrypted(password: password)
                guard !Task.isCancelled else { return }
                missing = content.missing
                #if DEBUG
                if let file = TestSupport.exchangeFile {
                    try data.write(to: file)
                    return finish()
                }
                #endif
                document = ExportDocument(data: data)
                showsSaver = true
            } catch {
                if !Task.isCancelled { problem = error.localizedDescription }
            }
        }
    }

    private func finish() {
        (password, repeated) = ("", "")
        if missing.isEmpty { dismiss() } else { isSaved = true }
    }
}
