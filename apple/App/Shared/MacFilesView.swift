import RemoteKit
import SwiftUI
import UniformTypeIdentifiers

/// Soubory přes Sdílení obrazovky: poslat na Mac a stáhnout podle cesty. Procházet je takhle nejde.
struct MacFilesView: View {
    let session: SessionModel
    /// Na iPhonu a iPadu zavře obrazovku.
    var close: (() -> Void)?
    @State private var picks = false
    @State private var picksFolder = false

    private var files: MacFiles { session.macFiles }
    private var canTransfer: Bool { session.phase == .connected && files.obstacle == nil }

    var body: some View {
        @Bindable var files = files
        let folder = files.folder, path = files.path
        VStack(spacing: 0) {
            Form {
                if let obstacle = files.obstacle { Text(obstacle).foregroundStyle(.secondary) }
                Section {
                    LabeledField("Složka na Macu", text: $files.folder, prompt: MacFiles.standardFolder).plainInput()
                    Button("Vybrat soubory…", systemImage: "square.and.arrow.up") { (picksFolder, picks) = (false, true) }
                        .disabled(!canTransfer || MacFiles.problem(folder: folder) != nil)
                } header: {
                    Text("Nahrát na Mac")
                } footer: {
                    Text(MacFiles.problem(folder: folder) ?? Self.uploadAdvice)
                }
                Section {
                    LabeledField("Cesta k souboru", text: $files.path, prompt: "/Users/jana/Documents/zprava.pdf").plainInput()
                    Button("Stáhnout…", systemImage: "square.and.arrow.down") { (picksFolder, picks) = (true, true) }
                        .disabled(!canTransfer || MacFiles.problem(file: path) != nil)
                } header: {
                    Text("Stáhnout z Macu")
                } footer: {
                    Text("Sdílení obrazovky neumí složky vypsat, takže cestu musíš znát. Ve Finderu ji zkopíruješ klávesami ⌥⌘C. Stáhnout jde i celá složka.")
                }
            }
            .formStyle(.grouped)
            TransferList(transfers: files.transfers)
        }
        .navigationTitle("Soubory")
        .navigationSubtitle(session.profile.displayName)
        #if os(iOS)
        .navigationBarTitleDisplayMode(.inline)
        .toolbar { if let close { ToolbarItem(placement: .cancellationAction) { Button("Zavřít", systemImage: "xmark", action: close) } } }
        #else
        .onDrop(of: [.fileURL], isTargeted: nil) { providers in
            guard canTransfer, MacFiles.problem(folder: folder) == nil else { return false }
            Task { await files.send(DroppedFiles.urls(providers), to: folder) }
            return true
        }
        #endif
        .fileImporter(isPresented: $picks, allowedContentTypes: picksFolder ? [.folder] : [.item, .folder], allowsMultipleSelection: !picksFolder) { result in
            switch result {
            case .success(let urls): if picksFolder { if let place = urls.first { files.fetch(path, into: place) } } else { files.send(urls, to: folder) }
            case .failure(let error): files.notice = error.localizedDescription
            }
        }
        .conflictAlert(files.transfers)
        .problemAlert(.init(get: { files.notice }, set: { files.notice = $0 }))
    }

    private static var uploadAdvice: String {
        let text = "Složku, která na Macu není, Mac vytvoří. Soubor se stejným názvem nepřepíše, nový přejmenuje. Po přerušeném nahrání může na Macu zůstat neúplná kopie."
        #if os(macOS)
        return text + " Soubory sem můžeš i přetáhnout."
        #else
        return text
        #endif
    }
}

/// Zvláštní věci, které umí jen Mac, do nabídky jeho relace. Co zrovna nejde, je šedé i s důvodem.
struct MacMenuItems: View {
    let session: SessionModel
    let openFiles: () -> Void
    /// Zakrytí se nejdřív vysvětlí.
    let askForCurtain: () -> Void

    var body: some View {
        Button(action: openFiles) {
            Label("Soubory…", systemImage: "externaldrive")
            if let obstacle = session.macFiles.obstacle { Text(obstacle) }
        }
        .disabled(session.macFiles.obstacle != nil)
        switch session.curtain {
        case .raised: Button("Zrušit zakrytí obrazovky Macu", systemImage: "eye") { session.setCurtained(false) }
        case .lowered: Button("Zakrýt obrazovku Macu…", systemImage: "eye.slash", action: askForCurtain)
        case .unavailable(let reason):
            Button {} label: {
                Label("Zakrýt obrazovku Macu", systemImage: "eye.slash")
                Text(reason)
            }
            .disabled(true)
        }
        Toggle(isOn: .init(get: { session.usesSmallerPicture }, set: { session.setSmallerPicture($0) })) {
            Label("Menší obraz z Macu (zkušební)", systemImage: "arrow.down.right.and.arrow.up.left.square")
            Text(session.canUseSmallerPicture ? "Méně dat, ale méně ostrý text." : "Jde to jen v režimu obrazu Standardní.")
        }
        .disabled(!session.canUseSmallerPicture)
    }
}

extension View {
    /// Vysvětlení, než se obrazovka Macu zakryje.
    func curtainAlert(_ session: SessionModel?, isPresented: Binding<Bool>) -> some View {
        alert("Zakrýt obrazovku Macu?", isPresented: isPresented) {
            Button("Zakrýt") { session?.setCurtained(true) }
            Button("Zrušit", role: .cancel) {}
        } message: {
            Text("Na monitoru Macu se ukáže zamčená obrazovka, takže nikdo u něj neuvidí, co děláš. Zruší se sama, když se odpojíš. Mac pak může zůstat zamčený a odemkne se heslem.")
        }
    }
}
