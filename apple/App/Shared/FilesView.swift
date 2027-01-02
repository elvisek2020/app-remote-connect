import RemoteKit
import SwiftUI
import UniformTypeIdentifiers

/// Soubory na serveru SSH: procházení, úpravy a přenosy.
struct FilesView: View {
    @Bindable var files: FilesModel
    /// Na iPhonu a iPadu zavře obrazovku. Na Macu k tomu má okno vlastní tlačítko.
    var close: (() -> Void)?
    #if os(macOS)
    /// Ukázal je uživatel, aby v nich vybíral.
    var takesKeys = true
    #endif
    @AppStorage("showsHiddenFiles") private var showsHidden = false
    @State private var picks = false
    @State private var purpose = Purpose.upload
    @State private var naming: Naming?
    @State private var name = ""
    @State private var deletion: FilesModel.Deletion?
    #if os(macOS)
    @FocusState private var hasKeys: Bool
    #endif

    private enum Purpose { case upload, download([RemoteFile]) }
    private enum Naming { case folder, rename(RemoteFile) }

    private var selection: Set<RemoteFile.ID> { files.selection }
    private var shown: [RemoteFile] { showsHidden ? files.files : files.files.filter { !$0.isHidden } }
    private func chosen(_ ids: Set<RemoteFile.ID>) -> [RemoteFile] { shown.filter { ids.contains($0.id) } }

    var body: some View {
        VStack(spacing: 0) {
            list
            TransferList(transfers: files.transfers)
        }
        .navigationTitle(files.folder.map { FileNames.shown(RemotePath.name($0)) } ?? "Soubory")
        #if os(macOS)
        .navigationSubtitle(subtitle)
        #else
        .navigationBarTitleDisplayMode(.inline)
        .navigationSubtitle(subtitle)
        #endif
        .toolbar { toolbar }
        .overlay(alignment: .top) { if files.isWorking { ProgressView().controlSize(.small).padding(8).background(.regularMaterial, in: .circle).padding(.top, 8).accessibilityLabel("Čekám na server") } }
        .fileImporter(isPresented: $picks, allowedContentTypes: picksFolder ? [.folder] : [.item], allowsMultipleSelection: !picksFolder) { picked($0) }
        #if os(macOS)
        .fileDialogDefaultDirectory(picksFolder ? .downloadsDirectory : nil)
        .fileDialogConfirmationLabel(picksFolder ? "Stáhnout sem" : "Nahrát")
        #endif
        .alert(namingTitle, isPresented: .init(get: { naming != nil }, set: { if !$0 { naming = nil } })) {
            TextField("Název", text: $name).plainName()
            Button(isRenaming ? "Přejmenovat" : "Vytvořit", action: confirmName).disabled(FileNames.problem(name) != nil)
            Button("Zrušit", role: .cancel) {}
        }
        .modifier(DeletionAlert(deletion: $deletion) { deletion in
            Task {
                await Self.untilAlertCloses()
                await files.delete(deletion)
            }
        })
        .conflictAlert(files.transfers)
    }

    private var subtitle: String { files.profile.displayName + (files.skipsServerCheck ? " · \(ServerCheckText.state)" : "") }

    // MARK: - Seznam

    private var list: some View {
        List(selection: $files.selection) {
            if files.isShortened {
                Text("Složka má moc položek, vidět je jen část. Zbytek najdeš v terminálu.").font(.footnote).foregroundStyle(.secondary).selectionDisabled()
            }
            if files.unusableCount > 0 {
                Text("Položky s názvem, se kterým aplikace nepracuje: \(files.unusableCount)").font(.footnote).foregroundStyle(.secondary).selectionDisabled()
            }
            ForEach(shown) { file in
                FileRow(file: file)
                    #if os(macOS)
                    .draggable(containerItemID: file.id)
                    #endif
            }
        }
        #if os(macOS)
        // Kdo soubory otevřel nebo na ně přepnul, chce v nich vybírat.
        .focused($hasKeys).onAppear { if takesKeys { hasKeys = true } }
        .onChange(of: files.wantsKeys, initial: true) {
            guard files.wantsKeys else { return }
            (files.wantsKeys, hasKeys) = (false, true)
        }
        .dragContainer(for: DraggedFile.self, itemID: \.id) { ids in chosen(Set(ids)).filter { $0.kind != .folder }.map { DraggedFile($0, from: files) } }
        .dragContainerSelection(Array(selection))
        .onDrop(of: [.fileURL], isTargeted: nil, perform: drop)
        #else
        .listStyle(.plain)
        .refreshable { await files.refresh() }
        #endif
        .contextMenu(forSelectionType: RemoteFile.ID.self) { ids in
            menu(chosen(ids))
        } primaryAction: { ids in
            if let file = chosen(ids).first, ids.count == 1 { open(file) }
        }
        .overlay {
            if files.phase == .connected, files.folder != nil, shown.isEmpty, !files.isWorking {
                ContentUnavailableView("Složka je prázdná", systemImage: "folder", description: Text(files.files.isEmpty ? Self.emptyAdvice : "Jsou tu jen skryté soubory."))
            }
        }
    }

    private static var emptyAdvice: String {
        #if os(macOS)
        "Soubory sem přetáhni, nebo zvol Nahrát."
        #else
        "Soubory přidáš tlačítkem Nahrát."
        #endif
    }

    /// Složku otevře, soubor nabídne ke stažení. Stažené se samy neotevírají.
    private func open(_ file: RemoteFile) {
        Task { if await !files.visit(file) { download([file]) } }
    }

    @ViewBuilder private func menu(_ chosen: [RemoteFile]) -> some View {
        if chosen.isEmpty {
            Button("Nová složka…", systemImage: "folder.badge.plus", action: askForFolder)
            Button("Nahrát…", systemImage: "square.and.arrow.up", action: upload)
        } else {
            if let file = chosen.first, chosen.count == 1, file.kind != .file { Button("Otevřít", systemImage: "folder") { open(file) } }
            if chosen.contains(where: { $0.kind != .folder }) { Button("Stáhnout…", systemImage: "square.and.arrow.down") { download(chosen) } }
            if let file = chosen.first, chosen.count == 1 {
                Button("Přejmenovat…", systemImage: "pencil") {
                    name = file.name
                    naming = .rename(file)
                }
            }
            Divider()
            Button("Smazat…", systemImage: "trash", role: .destructive) { Task { deletion = await files.deletion(of: chosen) } }
        }
    }

    // MARK: - Lišta

    @ToolbarContentBuilder private var toolbar: some ToolbarContent {
        #if os(iOS)
        if let close { ToolbarItem(placement: .cancellationAction) { Button("Zavřít", systemImage: "xmark", action: close) } }
        ToolbarItemGroup(placement: .bottomBar) {
            navigation
            Spacer()
            if !selection.isEmpty { Menu("Vybrané", systemImage: "ellipsis.circle") { menu(chosen(selection)) } }
            actions
        }
        ToolbarItemGroup(placement: .primaryAction) {
            EditButton()
            Menu("Další možnosti", systemImage: "ellipsis") { more }
        }
        #else
        ToolbarItemGroup(placement: .navigation) { navigation }
        ToolbarItemGroup(placement: .primaryAction) {
            actions
            Button("Stáhnout", systemImage: "square.and.arrow.down") { download(chosen(selection)) }.disabled(!chosen(selection).contains { $0.kind != .folder }).help("Stáhnout vybrané soubory")
            Menu("Další možnosti", systemImage: "ellipsis") { more }
        }
        #endif
    }

    @ViewBuilder private var navigation: some View {
        let above = files.folder.flatMap(RemotePath.parent)
        Button("O složku výš", systemImage: "chevron.up") { if let above { Task { await files.visit(above) } } }.disabled(above == nil || !isConnected)
        Menu("Cesta", systemImage: "folder") {
            ForEach(files.folder.map(RemotePath.ancestors) ?? [], id: \.self) { path in
                Button(FileNames.shown(path)) { Task { await files.visit(path) } }
            }
            Divider()
            Button("Domovská složka", systemImage: "house") { Task { await files.visitHome() } }
        }
        .disabled(!isConnected)
        .help(files.folder.map(FileNames.shown) ?? "Cesta")
    }

    @ViewBuilder private var actions: some View {
        Button("Nahrát", systemImage: "square.and.arrow.up", action: upload).disabled(!isConnected).help("Nahrát soubory do téhle složky")
    }

    @ViewBuilder private var more: some View {
        Button("Nová složka…", systemImage: "folder.badge.plus", action: askForFolder).disabled(!isConnected)
        Button("Obnovit", systemImage: "arrow.clockwise") { Task { await files.refresh() } }.disabled(!isConnected).keyboardShortcut("r")
        Toggle("Skryté soubory", systemImage: "eye", isOn: $showsHidden).keyboardShortcut(".", modifiers: [.command, .shift])
    }

    private var isConnected: Bool { files.phase == .connected }

    // MARK: - Akce

    private var picksFolder: Bool { if case .download = purpose { true } else { false } }

    private func upload() {
        #if DEBUG
        if let file = TestSupport.exchangeFile { return files.upload([file]) }
        #endif
        (purpose, picks) = (.upload, true)
    }

    private func download(_ chosen: [RemoteFile]) {
        guard !chosen.isEmpty, isConnected else { return }
        #if DEBUG
        if let file = TestSupport.exchangeFile { return files.download(chosen, into: file.deletingLastPathComponent()) }
        #endif
        (purpose, picks) = (.download(chosen), true)
    }

    private func picked(_ result: Result<[URL], any Error>) {
        switch (result, purpose) {
        case (.success(let urls), .upload): files.upload(urls)
        case (.success(let urls), .download(let chosen)): if let folder = urls.first { files.download(chosen, into: folder) }
        case (.failure(let error), _): files.notice = error.localizedDescription
        }
    }

    /// Chyba ukázaná, dokud předchozí okno ještě mizí, by se nemusela objevit.
    private static func untilAlertCloses() async { try? await Task.sleep(for: .milliseconds(400)) }

    private var isRenaming: Bool { if case .rename = naming { true } else { false } }
    private var namingTitle: String { isRenaming ? "Nový název" : "Nová složka" }

    private func askForFolder() {
        name = ""
        naming = .folder
    }

    private func confirmName() {
        guard let naming else { return }
        let name = name
        Task {
            await Self.untilAlertCloses()
            switch naming {
            case .folder: if let path = await files.makeFolder(named: name) { files.selection = [RemoteFile.id(of: path)] }
            case .rename(let file): await files.rename(file, to: name)
            }
        }
    }

    #if os(macOS)
    private func drop(_ providers: [NSItemProvider]) -> Bool {
        guard isConnected else { return false }
        Task { await files.upload(DroppedFiles.urls(providers)) }
        return true
    }
    #endif
}

private struct FileRow: View {
    let file: RemoteFile

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: symbol).foregroundStyle(file.kind == .folder ? AnyShapeStyle(.tint) : AnyShapeStyle(.secondary)).frame(width: 24)
            VStack(alignment: .leading, spacing: 2) {
                Text(file.shownName).lineLimit(1).truncationMode(.middle)
                if !details.isEmpty { Text(details).font(.caption).foregroundStyle(.secondary).lineLimit(1) }
            }
            Spacer(minLength: 0)
        }
        .padding(.vertical, 2)
        .opacity(file.isHidden ? 0.6 : 1)
        .contentShape(.rect)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("\(file.shownName), \(kind)")
        .accessibilityValue(details)
    }

    private var symbol: String {
        switch file.kind {
        case .folder: "folder.fill"
        case .file: "doc"
        case .link: "arrow.up.right.square"
        case .other: "gearshape"
        }
    }

    private var kind: String {
        switch file.kind {
        case .folder: "složka"
        case .file: "soubor"
        case .link: "odkaz"
        case .other: "zvláštní soubor"
        }
    }

    private var details: String {
        [file.size.map(ByteText.size), file.modified?.formatted(date: .abbreviated, time: .shortened)].compactMap(\.self).joined(separator: " · ")
    }
}

enum ByteText {
    static func size(_ bytes: UInt64) -> String { Int64(clamping: bytes).formatted(.byteCount(style: .file)) }
}

// MARK: - Otázky

private struct DeletionAlert: ViewModifier {
    @Binding var deletion: FilesModel.Deletion?
    let delete: (FilesModel.Deletion) -> Void

    func body(content: Content) -> some View {
        content.alert(title, isPresented: .init(get: { deletion != nil }, set: { if !$0 { deletion = nil } }), presenting: deletion) { deletion in
            Button(deletion.hasContents ? "Smazat i s obsahem" : "Smazat", role: .destructive) { delete(deletion) }
            Button("Zrušit", role: .cancel) {}
        } message: { deletion in
            Text((deletion.hasContents ? "Složka není prázdná, smaže se i všechno v ní. " : "") + "Ze serveru to zmizí hned a vrátit to nejde.")
        }
    }

    private var title: String {
        guard let files = deletion?.files else { return "" }
        return files.count == 1 ? "Smazat \(files[0].shownName)?" : "Smazat \(counted(files.count, "položku", "položky", "položek"))?"
    }
}

extension View {
    /// Otázka, co se souborem, který už v cíli je.
    func conflictAlert(_ transfers: Transfers) -> some View { modifier(ConflictAlert(transfers: transfers)) }

    fileprivate func plainName() -> some View {
        #if os(iOS)
        autocorrectionDisabled().textInputAutocapitalization(.never)
        #else
        autocorrectionDisabled()
        #endif
    }
}

private struct ConflictAlert: ViewModifier {
    let transfers: Transfers

    func body(content: Content) -> some View {
        // Odpoví vždycky některé tlačítko. Zavření okna by otázku zrušilo i těsně po odpovědi, kdy už je připravená další.
        content.alert(transfers.conflict.map { "„\($0.name)“ už tu je" } ?? "", isPresented: .constant(transfers.conflict != nil), presenting: transfers.conflict) { conflict in
            if conflict.canReplace { Button("Přepsat", role: .destructive) { transfers.answer(.replace) } }
            Button("Nechat obojí") { transfers.answer(.keepBoth) }
            if conflict.hasMore {
                if conflict.canReplace { Button("Přepsat všechny stejné", role: .destructive) { transfers.answer(.replace, forAll: true) } }
                Button("U všech nechat obojí") { transfers.answer(.keepBoth, forAll: true) }
                Button("Všechny stejné přeskočit") { transfers.answer(.skip, forAll: true) }
            }
            Button("Přeskočit", role: .cancel) { transfers.answer(.skip) }
        } message: { conflict in
            Text(conflict.canReplace ? "Přepsaný soubor už vrátit nepůjde. Když necháš obojí, dostane nový v názvu číslo." : "Přepsat to nejde, je to složka nebo se to právě přenáší. Nový soubor může dostat v názvu číslo.")
        }
    }
}

// MARK: - Přenosy

/// Přehled přenosů pod seznamem. Bez přenosů není vidět.
struct TransferList: View {
    let transfers: Transfers

    var body: some View {
        if !transfers.items.isEmpty {
            VStack(spacing: 0) {
                Divider()
                HStack {
                    Text("Přenosy").font(.headline)
                    Spacer()
                    if transfers.items.contains(where: { !$0.isActive }) { Button("Uklidit") { transfers.clear() } }
                    if transfers.isActive { Button("Zrušit vše", role: .destructive) { transfers.cancelAll() } }
                }
                .buttonStyle(.borderless)
                .padding(.horizontal, 16).padding(.vertical, 8)
                // Nejnovější dole, běžící je vždycky vidět.
                ScrollViewReader { scroll in
                    ScrollView {
                        LazyVStack(spacing: 0) {
                            ForEach(transfers.items) { TransferRow(transfers: transfers, item: $0).id($0.id) }
                        }
                    }
                    .frame(maxHeight: min(transfers.items.reduce(0) { $0 + ($1.warning == nil ? 46 : 92) }, 160))
                    .onChange(of: transfers.items.first { $0.state == .running }?.id) { _, id in if let id { withAnimation { scroll.scrollTo(id) } } }
                }
                #if os(iOS)
                if transfers.isActive {
                    Text("Nech aplikaci otevřenou, dokud se přenos nedokončí.").font(.footnote).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 16).padding(.vertical, 8)
                }
                #endif
            }
            .background(.bar)
        }
    }
}

private struct TransferRow: View {
    let transfers: Transfers
    let item: Transfers.Item

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: item.direction == .upload ? "arrow.up.circle" : "arrow.down.circle").foregroundStyle(.secondary)
                .accessibilityLabel(item.direction == .upload ? "Nahrávání" : "Stahování")
            VStack(alignment: .leading, spacing: 3) {
                Text(item.name).lineLimit(1).truncationMode(.middle).font(.callout)
                if item.state == .running { ProgressView(value: item.fraction).controlSize(.small) }
                Text(status).font(.caption).foregroundStyle(isFailed ? AnyShapeStyle(.red) : AnyShapeStyle(.secondary)).lineLimit(4)
            }
            Spacer(minLength: 0)
            switch item.state {
            case .waiting, .running: Button("Zrušit", systemImage: "xmark.circle") { transfers.cancel(item.id) }.disabled(item.isCanceling)
            case .failed, .canceled: if item.canRetry { Button("Zkusit znovu", systemImage: "arrow.clockwise") { transfers.retry(item.id) } }
            case .finished: Image(systemName: "checkmark").foregroundStyle(.green).accessibilityHidden(true)
            }
        }
        .labelStyle(.iconOnly).buttonStyle(.borderless)
        .padding(.horizontal, 16).padding(.vertical, 5)
    }

    private var isFailed: Bool { if case .failed = item.state { true } else { false } }

    private var status: String {
        guard let warning = item.warning, item.state != .running else { return progress }
        return progress + (progress.hasSuffix(".") ? " " : ". ") + warning
    }

    private var progress: String {
        switch item.state {
        case .waiting: "Čeká"
        case .running where item.isCanceling: "Ruší se"
        case .running: ByteText.size(item.done) + (item.total.map { " z \(ByteText.size($0))" } ?? "")
        case .finished: item.savedName.map { "Hotovo, uloženo jako \($0)" } ?? "Hotovo"
        case .canceled: "Zrušeno"
        case .failed(let reason): reason
        }
    }
}

// MARK: - Přetahování na Macu

#if os(macOS)
/// Soubor ze serveru tažený z okna ven. Stáhne se, až když ho uživatel někam pustí.
private struct DraggedFile: Transferable {
    let id: RemoteFile.ID
    let name: String
    let fetch: @Sendable () async throws -> URL

    init(_ file: RemoteFile, from files: FilesModel) {
        (id, name) = (file.id, file.shownName)
        fetch = { try await files.copyForDrag(file) }
    }

    static var transferRepresentation: some TransferRepresentation {
        FileRepresentation(exportedContentType: .data) { SentTransferredFile(try await $0.fetch()) }.suggestedFileName { $0.name }
    }
}

/// Soubory puštěné z Finderu.
enum DroppedFiles {
    static func urls(_ providers: [NSItemProvider]) async -> [URL] {
        var urls: [URL] = []
        for provider in providers {
            let url = await withCheckedContinuation { continuation in _ = provider.loadObject(ofClass: URL.self) { url, _ in continuation.resume(returning: url) } }
            if let url, url.isFileURL { urls.append(url) }
        }
        return urls
    }
}
#endif
