import RemoteKit
import SwiftUI
import UniformTypeIdentifiers

/// Import soukromého SSH klíče ze souboru nebo ze schránky.
struct ImportKeyView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let onImport: (SSHKeyInfo) -> Void

    @State private var file: SSHKeyFile?
    @State private var cameFromClipboard = false
    @State private var name = ""
    @State private var passphrase = ""
    @State private var savesPassphrase = true
    @State private var problem: String?
    @State private var showsPicker = false
    @State private var work: Task<Void, Never>?

    var body: some View {
        NavigationStack {
            Form {
                if let file { details(file) } else { source }
                if let problem {
                    Section { Label(problem, systemImage: "exclamationmark.triangle").foregroundStyle(.red) }
                }
            }
            .formStyle(.grouped)
            .navigationTitle("Import SSH klíče")
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Zrušit") {
                        work?.cancel()
                        dismiss()
                    }
                }
                ToolbarItem(placement: .confirmationAction) {
                    if work != nil { ProgressView() } else { Button("Importovat", action: importKey).disabled(!canImport) }
                }
            }
        }
        .interactiveDismissDisabled(work != nil)
        .onDisappear { work?.cancel() }
        .fileImporter(isPresented: $showsPicker, allowedContentTypes: [.item]) { result in
            switch result {
            case .success(let url): read(url)
            case .failure(let error): problem = error.localizedDescription
            }
        }
        #if os(macOS)
        // Klíče bývají ve skryté složce.
        .fileDialogDefaultDirectory(FileManager.default.homeDirectoryForCurrentUser.appending(path: ".ssh"))
        .fileDialogBrowserOptions(.includeHiddenFiles)
        .frame(width: 440, height: 380)
        #endif
    }

    private var source: some View {
        Section {
            Button("Vybrat soubor…", systemImage: "folder") { showsPicker = true }
            LabeledContent("Ze schránky") {
                PasteButton(payloadType: String.self) { texts in
                    let text = texts.first ?? ""
                    Task { @MainActor in load(Data(text.utf8), name: "", fromClipboard: true) }
                }
            }
        } footer: {
            Text("Vyber soukromý klíč, na Macu bývá ve složce ~/.ssh a jmenuje se třeba id_ed25519. Do iPhonu nebo iPadu ho pošli přes AirDrop, ne e-mailem. " + (app.syncsSecrets
                ? "Aplikace ho uloží do Klíčenky tohoto zařízení a přes Klíčenku na iCloudu ho pošle i na tvoje ostatní."
                : "Aplikace ho uloží jen do Klíčenky tohoto zařízení."))
        }
    }

    private func details(_ file: SSHKeyFile) -> some View {
        Section {
            LabeledContent("Název") {
                TextField("Název", text: $name, prompt: Text("Třeba Domácí servery")).labelsHidden().multilineTextAlignment(.trailing)
            }
            if file.isEncrypted {
                SecureField("Heslo ke klíči", text: $passphrase).onSubmit { if canImport { importKey() } }
                Toggle("Uložit heslo do Klíčenky", isOn: $savesPassphrase)
            }
        } footer: {
            VStack(alignment: .leading, spacing: 8) {
                if file.isEncrypted { Text("Klíč je chráněný heslem. Když ho neuložíš, aplikace se zeptá při každém připojení.") }
                if cameFromClipboard { Text("Klíč zůstal ve schránce. Po importu do ní zkopíruj něco jiného.") }
            }
        }
        .disabled(work != nil)
    }

    private var canImport: Bool { file.map { !$0.isEncrypted || !passphrase.isEmpty } ?? false }

    private func read(_ url: URL) {
        let isScoped = url.startAccessingSecurityScopedResource()
        defer { if isScoped { url.stopAccessingSecurityScopedResource() } }
        do {
            // Víc než tohle nemá žádný klíč; omylem vybraný velký soubor se celý nečte.
            let handle = try FileHandle(forReadingFrom: url)
            defer { try? handle.close() }
            load(try handle.read(upToCount: SSHKeyFile.largest + 1) ?? Data(), name: url.lastPathComponent, fromClipboard: false)
        } catch {
            problem = "Soubor nejde přečíst. \(error.localizedDescription)"
        }
    }

    private func load(_ data: Data, name: String, fromClipboard: Bool) {
        do {
            file = try SSHKeyFile(data)
            self.name = name
            cameFromClipboard = fromClipboard
            problem = nil
        } catch {
            problem = error.localizedDescription
        }
    }

    private func importKey() {
        guard let file, work == nil else { return }
        problem = nil
        work = Task {
            defer { work = nil }
            do {
                let key = try await file.unlocked(name: name, passphrase: passphrase, savesPassphrase: savesPassphrase)
                guard !Task.isCancelled else { return }
                try app.importKey(key)
                onImport(key.info)
                dismiss()
            } catch {
                problem = error.localizedDescription
            }
        }
    }
}
