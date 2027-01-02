import RemoteKit
import SwiftUI

struct LibraryView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.verticalSizeClass) private var verticalSizeClass
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    @State private var sheet: Sheet?
    @State private var deleted: ConnectionProfile?
    @State private var deletedFolder: ConnectionFolder?
    @State private var picksFile = false
    @State private var query: String
    /// Rychlé připojení, které se otevře, až se zavře jeho okno. Dřív by ho systém neukázal.
    @State private var quickProfile: ConnectionProfile?
    /// Hláška, která je zrovna vidět.
    @State private var problem: String?
    @AppStorage(FolderState.key) private var folderState = FolderState()
    /// Jen v tomto zařízení, nepřenáší se to.
    @AppStorage("onlyFavorites") private var onlyFavorites = false
    /// Vybraný řádek stromu na Macu. Přehled ukazuje jeho složku.
    @State private var selection = LibrarySelection()
    @Environment(\.openURL) private var openURL
    #if os(iOS)
    @Environment(\.openWindow) private var openWindow
    @Environment(\.supportsMultipleWindows) private var supportsMultipleWindows
    @AppStorage(AppWindows.allowsMoreKey) private var allowsMoreWindows = false
    #else
    @AppStorage(MainWindowKeys.hidesTree) private var hidesTree = false
    #endif

    /// Označení okna na iPhonu a iPadu. Nil, dokud se neví, a vždycky na Macu.
    private let window: String?

    /// - Parameter query: Co je v hledání na začátku.
    init(query: String = "", window: String? = nil) {
        _query = State(initialValue: query)
        self.window = window
    }

    private enum Sheet: Identifiable {
        case profile(ConnectionProfile, ProfileEditor.Purpose)
        /// Složka a připojení, které do ní po uložení patří.
        case folder(ConnectionFolder, moving: ConnectionProfile? = nil)
        case folderLogin(ConnectionFolder)
        /// Adresa z hledání, nebo prázdná.
        case quickConnect(String)
        /// Soubory na serveru, jen na iPhonu a iPadu. Na Macu mají okno.
        case files(UUID)
        case exporting
        case importing(OpenedFile)
        case sync, logins, tunnels, settings, about, sshConfig

        var id: String {
            switch self {
            case .profile(let profile, _): profile.id.uuidString
            case .folder(let folder, _): folder.id.uuidString
            case .folderLogin(let folder): "login \(folder.id)"
            case .quickConnect: "quick"
            case .files(let id): "files \(id)"
            case .exporting: "export"
            case .importing(let file): file.id.uuidString
            case .sync: "sync"
            case .logins: "logins"
            case .tunnels: "tunnels"
            case .settings: "settings"
            case .about: "about"
            case .sshConfig: "ssh"
            }
        }
    }

    private var isEmpty: Bool { app.profiles.profiles.isEmpty && app.folders.folders.isEmpty }
    private var hasNothingToExport: Bool { isEmpty && app.logins.logins.isEmpty && app.tunnels.tunnels.isEmpty }

    var body: some View {
        screen
        .sheet(item: $sheet, onDismiss: showWaiting) { sheet in
            switch sheet {
            case .profile(let profile, let purpose):
                ProfileEditor(profile: profile, purpose: purpose) { if purpose != .edit { reveal([profile.id]) } }
            case .folder(let folder, let moving):
                let isNew = app.folders[folder.id] == nil
                FolderEditor(folder: folder, isNew: isNew) { saved in
                    if isNew { withAnimation { onlyFavorites = false } }
                    if let moving { app.move(moving, to: saved.id) }
                    if let parent = app.tree.parent(of: saved.id) { withAnimation { folderState.expand(app.tree.path(to: parent).map(\.id)) } }
                }
            case .folderLogin(let folder): FolderLoginView(folder: folder)
            case .quickConnect(let address): QuickConnectView(address: address) { quickProfile = $0 }
            case .files(let id):
                #if os(iOS)
                FilesScreen(id: id)
                #endif
            case .exporting: ExportView()
            case .importing(let file): ImportView(file: file, onImport: reveal)
            case .sync: SyncView()
            case .logins: LoginsView()
            case .tunnels: TunnelsView()
            case .settings:
                #if os(iOS)
                SettingsView()
                #endif
            case .about:
                #if os(iOS)
                AboutView()
                #endif
            case .sshConfig:
                #if os(macOS)
                SSHConfigView(onImport: reveal)
                #endif
            }
        }
        .fileImporter(isPresented: $picksFile, allowedContentTypes: [.remoteAppsExport]) { result in
            switch result {
            case .success(let url): app.open(url)
            case .failure(let error): app.errorMessage = error.localizedDescription
            }
        }
        #if os(macOS)
        .focusedSceneValue(\.isLibrary, true)
        // Na iPadu ho přijme i okno navíc, ve kterém seznam není.
        .onOpenURL { app.open($0) }
        #endif
        .onChange(of: Waiting(file: app.openedFile?.id, error: app.errorMessage, isMain: isMain, isLocked: app.lock.isLocked), initial: true) { showWaiting() }
        .onChange(of: app.libraryRequest, initial: true) { answerRequest() }
        .alert(
            "Smazat připojení \(deleted?.displayName ?? "")?", isPresented: .init(get: { deleted != nil }, set: { if !$0 { deleted = nil } }),
            presenting: deleted
        ) { profile in
            Button("Smazat", role: .destructive) { app.delete(profile) }
            Button("Zrušit", role: .cancel) {}
        } message: { profile in
            Text(deletionNote(profile) + app.sync.deletionReach(profile: profile.id).note)
        }
        .alert(
            "Smazat složku \(deletedFolder?.name ?? "")?", isPresented: .init(get: { deletedFolder != nil }, set: { if !$0 { deletedFolder = nil } }),
            presenting: deletedFolder
        ) { folder in
            Button("Smazat složku", role: .destructive) { withAnimation { app.delete(folder) } }
            Button("Zrušit", role: .cancel) {}
        } message: { folder in
            Text(deletionNote(folder) + app.sync.deletionReach(folder: folder.id).note)
        }
        .alert("Něco se nepovedlo", isPresented: .init(get: { problem != nil }, set: { if !$0 { problem = nil } })) {
            Button("OK") {}
        } message: {
            Text(problem ?? "")
        }
        .onChange(of: problem) { showWaiting() }
        #if os(iOS)
        .focusedSceneValue(\.library, window)
        .fullScreenCover(item: presented, onDismiss: showWaiting) { presented in
            SessionScreens(id: presented.id) { app.closeSession(presented.id) }
        }
        #endif
    }

    @ViewBuilder private var screen: some View {
        #if os(macOS)
        MainWindow { list } tools: { tools } overview: {
            if isEmpty { welcome } else {
                VStack(spacing: 0) {
                    if hidesTree, hasNotices {
                        VStack(alignment: .leading, spacing: 8) { notices }.frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 16).padding(.top, 10)
                    }
                    OverviewView(selection: selection, actions: actions)
                }
            }
        }
        #else
        NavigationStack {
            Group {
                if isEmpty { welcome } else { list }
            }
            .navigationTitle("Připojení")
            .toolbar { ToolbarItemGroup(placement: .primaryAction) { tools } }
        }
        #endif
    }

    @ViewBuilder private var tools: some View {
        if !app.profiles.profiles.isEmpty {
            Toggle("Jen oblíbené", systemImage: onlyFavorites ? "star.fill" : "star", isOn: $onlyFavorites.animation()).help("Zobrazit jen oblíbená připojení")
        }
        Menu("Přidat", systemImage: "plus") {
            ForEach(ConnectionProfile.Kind.listed, id: \.self) { kind in
                Button(kind.title, systemImage: kind.symbol) { add(kind) }
            }
        }
        Menu("Další možnosti", systemImage: "ellipsis") { more }
    }

    private var more: some View {
        Group {
            Button("Rychlé připojení…", systemImage: "bolt") { sheet = .quickConnect("") }
            Button("Nová složka…", systemImage: "folder.badge.plus") { sheet = .folder(ConnectionFolder(name: "")) }
            // Zapíná se až v okně, kde je napsané, co se kam pošle.
            #if os(macOS)
            Divider()
            syncToggle("Synchronizovat přes iCloud")
            Divider()
            #else
            // Nabídka má na iOS pevnou šířku a celý popisek by se v položce zalomil. Jako nadpis se vejde.
            Section("Synchronizace přes iCloud") { syncToggle(app.sync.isEnabled ? "Zapnuto" : "Zapnout…") }
            #endif
            Button("SSH tunely…", systemImage: "point.topleft.down.to.point.bottomright.curvepath") { sheet = .tunnels }
            Button("Přístupové údaje…", systemImage: "key") { sheet = .logins }
            Divider()
            Button("Importovat…", systemImage: "square.and.arrow.down", action: importFile)
            #if os(macOS)
            Button("Importovat z ~/.ssh/config…", systemImage: "terminal") { sheet = .sshConfig }
            #endif
            Button("Exportovat…", systemImage: "square.and.arrow.up") { sheet = .exporting }.disabled(hasNothingToExport)
            #if os(iOS)
            Divider()
            if app.lock.options.isOn { Button("Zamknout teď", systemImage: "lock") { app.lock.lock() } }
            Button("Nastavení…", systemImage: "gearshape") { sheet = .settings }
            Button("O aplikaci", systemImage: "info.circle") { sheet = .about }
            #endif
        }
    }

    private func add(_ kind: ConnectionProfile.Kind, in folder: UUID? = nil) { sheet = .profile(app.newProfile(kind, in: folder), .new) }

    private func deletionNote(_ profile: ConnectionProfile) -> String {
        if profile.kind == .web { return "Smaže se jen odkaz." }
        return profile.login.flatMap { app.logins[$0] }.map { "Přístupové údaje \($0.name) zůstanou." } ?? "Smaže se i uložené heslo."
    }

    private func deletionNote(_ folder: ConnectionFolder) -> String {
        guard let parent = app.tree.parent(of: folder.id).flatMap({ app.folders[$0] }) else {
            return app.tree.folders(in: folder.id).isEmpty ? "Připojení z ní zůstanou, jen budou bez složky." : "Podsložky a připojení z ní zůstanou, jen budou mimo ni."
        }
        return "Co v ní je, přejde do složky \(parent.name)."
    }

    // MARK: - Prázdný seznam

    private var welcome: some View {
        ScrollView {
            VStack(spacing: 24) {
                HeroPicture().frame(maxWidth: verticalSizeClass == .compact ? 280 : 440)
                VStack(spacing: 8) {
                    Text("Přidej první připojení").font(.title2.bold())
                    Text("Počítač s Windows, obrazovku Macu, server s terminálem, nebo webovou stránku.").foregroundStyle(.secondary)
                }
                .multilineTextAlignment(.center).frame(maxWidth: 440)
                ButtonColumn(spacing: 10) {
                    ForEach(ConnectionProfile.Kind.listed, id: \.self) { kind in
                        Button { add(kind) } label: {
                            // Největší písmo potřebuje celou šířku tlačítka na text.
                            if dynamicTypeSize.isAccessibilitySize { ButtonColumn.title(kind.title) } else { ButtonColumn.title(kind.title, symbol: kind.symbol) }
                        }
                    }
                }
                .buttonStyle(.borderedProminent).controlSize(.large)
                .frame(maxWidth: 320)
                VStack(spacing: 14) {
                    Button("Importovat ze souboru…", systemImage: "square.and.arrow.down", action: importFile)
                    if !app.sync.isEnabled {
                        Button("Synchronizovat přes iCloud", systemImage: "icloud") { sheet = .sync }
                    }
                }
                .buttonStyle(.borderless).font(.subheadline)
                notices
            }
            .padding(.horizontal, 24).padding(.vertical, 16)
            .frame(maxWidth: .infinity)
        }
        .scrollBounceBehavior(.basedOnSize)
        #if os(iOS)
        .navigationBarTitleDisplayMode(.inline)
        #endif
    }

    // MARK: - Seznam

    private var list: some View {
        LibraryList(onlyFavorites: $onlyFavorites, query: $query, selection: selection, isMain: isMain, actions: actions) {
            #if os(iOS)
            Section { HeroBanner().listRowInsets(EdgeInsets()).listRowBackground(Color.clear).listRowSeparator(.hidden) }
            #endif
            if showsNoticesInList { Section { notices } }
        }
    }

    private var actions: LibraryActions {
        var actions = LibraryActions(
            open: open, openWindow: windowOpener, openFiles: openFiles, edit: { sheet = .profile($0, .edit) }, duplicate: { sheet = .profile(app.copy(of: $0), .copy(of: $0.id)) }, delete: { deleted = $0 },
            editFolder: { sheet = .folder($0) }, addFolder: { sheet = .folder(ConnectionFolder(name: "", parent: $0), moving: $1) }, deleteFolder: { deletedFolder = $0 },
            add: { add($0, in: $1) }, setLogin: { sheet = .folderLogin($0) }, quickConnect: quickConnect
        )
        #if os(macOS)
        actions.show = { show($0, takesKeys: $1) }
        #endif
        return actions
    }

    #if os(macOS)
    private func show(_ row: ListRow, takesKeys: Bool) -> Bool {
        if let id = row.profile, app.selectTab(of: id, takesKeys: takesKeys) { return true }
        app.select(nil)
        return false
    }
    #endif

    /// Připojení, které právě přibylo ve sbalené složce nebo které skrývá filtr, by vypadalo, že se neuložilo. Import může přinést i jen
    /// složky.
    private func reveal(_ profiles: [UUID]) {
        let tree = app.tree, added = profiles.compactMap { app.profiles[$0] }
        let folders = added.compactMap { tree.folder(of: $0)?.id }.flatMap { tree.path(to: $0).map(\.id) }
        query = ""
        withAnimation {
            folderState.expand(folders)
            if added.isEmpty || !added.allSatisfy(\.isFavorite) { onlyFavorites = false }
        }
    }

    // MARK: - Upozornění

    private var syncProblem: SyncStatus? { app.sync.isEnabled ? SyncStatus(app.sync).flatMap { $0.isProblem ? $0 : nil } : nil }
    private func syncToggle(_ title: String) -> some View {
        Toggle(title, systemImage: "icloud", isOn: .init(get: { app.sync.isEnabled }, set: { _ in sheet = .sync }))
    }

    private var damagedFiles: [String] { app.folders.damagedFiles + app.profiles.damagedFiles + app.logins.damagedFiles + app.tunnels.damagedFiles }
    private var signatureWarning: String? { AppInfo.signature?.warningText() }
    /// Na Macu je vedle prázdného seznamu úvodní stránka, a ta je ukazuje taky.
    private var showsNoticesInList: Bool {
        #if os(macOS)
        hasNotices && !isEmpty
        #else
        hasNotices
        #endif
    }
    private var hasNotices: Bool { syncProblem != nil || signatureWarning != nil || app.sync.newerItemsText != nil || !damagedFiles.isEmpty }

    @ViewBuilder private var notices: some View {
        if let syncProblem {
            Button { sheet = .sync } label: { SyncStatusLabel(status: syncProblem).contentShape(.rect) }.buttonStyle(.plain)
        }
        if let signatureWarning {
            Label { Text(signatureWarning).font(.callout) } icon: { Image(systemName: "calendar.badge.exclamationmark").foregroundStyle(.orange) }
        }
        if let newer = app.sync.newerItemsText { NewerItemsLabel(text: newer) }
        if !damagedFiles.isEmpty {
            Text("Nešlo načíst: \(damagedFiles.joined(separator: ", "))").font(.footnote).foregroundStyle(.secondary)
                #if DEBUG
                .onAppear { TestSupport.shownWarnings += 1 }.onDisappear { TestSupport.shownWarnings -= 1 }
                #endif
        }
    }

    // MARK: - Akce

    private func importFile() {
        #if DEBUG
        if let file = TestSupport.exchangeFile { return app.open(file) }
        #endif
        #if os(iOS)
        // Náhled ukáže hlavní okno, ať je to tohle.
        if let window { app.windows.use(window) }
        #endif
        picksFile = true
    }

    private struct Waiting: Equatable {
        var file: UUID?, error: String?, isMain: Bool, isLocked: Bool
    }

    /// Hláška i otevřený soubor počkají, až se zavře relace nebo rozdělaná úprava. Zavřely by ji i s tím, co v ní je napsané.
    private func showWaiting() {
        guard sheet == nil, !isCovered, problem == nil, !app.lock.isLocked else { return }
        // Rychlé připojení patří oknu, ve kterém ho uživatel zadal.
        if let quickProfile {
            self.quickProfile = nil
            show(app.temporarySession(for: quickProfile))
            if isCovered { return }
        }
        // Zbytek by víc oken ukázalo každé zvlášť.
        guard isMain else { return }
        if let message = app.errorMessage {
            app.errorMessage = nil
            problem = message
        } else if let file = app.openedFile {
            app.openedFile = nil
            sheet = .importing(file)
        }
    }

    /// Hledání si vyřídí seznam, ostatní patří sem. Rozdělané okno má přednost a žádost zanikne.
    private func answerRequest() {
        guard isMain else { return }
        switch app.libraryRequest {
        case .quickConnect:
            app.libraryRequest = nil
            if sheet == nil, !isCovered, problem == nil { sheet = .quickConnect("") }
        case .search: if isEmpty { app.libraryRequest = nil }
        case nil: break
        }
    }

    private func open(_ profile: ConnectionProfile) {
        #if DEBUG
        if let open = TestSupport.open { return open(profile) }
        #endif
        if let link = profile.webLink { openURL(link.url) } else if let session = app.session(for: profile.id) { show(session) }
    }

    private func openFiles(_ profile: ConnectionProfile) {
        guard let files = app.files(for: profile.id) else { return }
        files.connect()
        #if os(macOS)
        app.show(.files(profile.id))
        #else
        sheet = .files(profile.id)
        #endif
    }

    /// Adresa z hledání. Když je z ní jasné všechno, rovnou se připojí, jinak se zbytek doplní v okně.
    private func quickConnect(_ text: String) {
        if case .address(let address) = QuickAddress.read(text), let kind = address.kind, address.profile(kind).isComplete {
            show(app.temporarySession(for: address.profile(kind)))
        } else {
            sheet = .quickConnect(text)
        }
    }

    private func show(_ session: any RemoteConnection) {
        // Připojuje jen klepnutí. Obrazovka to sama dělat nesmí: když připojení změní jiné zařízení, ukáže se znovu.
        session.connect()
        #if os(macOS)
        app.show(.session(session.id))
        #else
        if let window { app.windows.present(session.id, over: window) }
        #endif
    }

    // MARK: - Okna

    #if os(iOS)
    private struct Presented: Identifiable { let id: UUID }

    /// Relace přes celou obrazovku.
    private var presented: Binding<Presented?> {
        .init(get: { window.flatMap { app.windows.presented[$0] }.map(Presented.init) }, set: { if $0 == nil, let window { app.windows.hide(window) } })
    }

    private var isCovered: Bool { presented.wrappedValue != nil }
    /// Soubor, chybu i zkratky vyřizuje na iPadu jen jedno okno.
    private var isMain: Bool { window != nil && app.windows.mainLibrary == window }

    /// Otevření relace ve vlastním okně, když to iPad umí a uživatel si o víc oken řekl.
    private var windowOpener: ((ConnectionProfile) -> Void)? {
        guard supportsMultipleWindows, allowsMoreWindows else { return nil }
        return { profile in
            guard let session = app.session(for: profile.id) else { return }
            session.connect()
            if !app.windows.bringForward(session.id) { openWindow(id: AppWindows.sessionGroup, value: session.id) }
        }
    }
    #else
    private var isCovered: Bool { false }
    private var isMain: Bool { true }
    private var windowOpener: ((ConnectionProfile) -> Void)? { nil }
    #endif
}
