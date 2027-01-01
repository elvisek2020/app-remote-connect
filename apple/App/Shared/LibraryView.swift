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
    /// Hláška, která je zrovna vidět.
    @State private var problem: String?
    @AppStorage(FolderState.key) private var folderState = FolderState()
    /// Jen v tomto zařízení, nepřenáší se to.
    @AppStorage("onlyFavorites") private var onlyFavorites = false
    #if os(macOS)
    @Environment(\.openWindow) private var openWindow
    #endif

    private enum Sheet: Identifiable {
        case profile(ConnectionProfile, ProfileEditor.Purpose)
        /// Složka a připojení, které do ní po uložení patří.
        case folder(ConnectionFolder, moving: ConnectionProfile? = nil)
        case exporting
        case importing(OpenedFile)
        case sync, logins, tunnels, about

        var id: String {
            switch self {
            case .profile(let profile, _): profile.id.uuidString
            case .folder(let folder, _): folder.id.uuidString
            case .exporting: "export"
            case .importing(let file): file.id.uuidString
            case .sync: "sync"
            case .logins: "logins"
            case .tunnels: "tunnels"
            case .about: "about"
            }
        }
    }

    private var isEmpty: Bool { app.profiles.profiles.isEmpty && app.folders.folders.isEmpty }
    private var hasNothingToExport: Bool { isEmpty && app.logins.logins.isEmpty && app.tunnels.tunnels.isEmpty }

    var body: some View {
        @Bindable var app = app
        NavigationStack {
            Group {
                if isEmpty { welcome } else { list }
            }
            .navigationTitle("Připojení")
            .toolbar {
                ToolbarItemGroup(placement: .primaryAction) {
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
            }
        }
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
            case .exporting: ExportView()
            case .importing(let file): ImportView(file: file, onImport: reveal)
            case .sync: SyncView()
            case .logins: LoginsView()
            case .tunnels: TunnelsView()
            case .about:
                #if os(iOS)
                AboutView()
                #endif
            }
        }
        .fileImporter(isPresented: $picksFile, allowedContentTypes: [.remoteAppsExport]) { result in
            switch result {
            case .success(let url): app.open(url)
            case .failure(let error): app.errorMessage = error.localizedDescription
            }
        }
        .onOpenURL { app.open($0) }
        .onChange(of: app.openedFile?.id) { showWaiting() }
        .onChange(of: app.errorMessage, initial: true) { showWaiting() }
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
        .fullScreenCover(item: $app.presented, onDismiss: showWaiting) { presented in
            switch app.sessions[presented.id] {
            // Nová relace se změněnými údaji potřebuje i novou obrazovku.
            case let session as SessionModel:
                SessionScreen(session: session, connect: { connect(presented.id) }, close: { app.closeSession(presented.id) }).id(ObjectIdentifier(session))
            case let session as TerminalModel:
                TerminalScreen(session: session, connect: { connect(presented.id) }, close: { app.closeSession(presented.id) }).id(ObjectIdentifier(session))
            default: Color.black
            }
        }
        #endif
    }

    private var more: some View {
        Group {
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
            Button("Exportovat…", systemImage: "square.and.arrow.up") { sheet = .exporting }.disabled(hasNothingToExport)
            #if os(iOS)
            Divider()
            Button("O aplikaci", systemImage: "info.circle") { sheet = .about }
            #endif
        }
    }

    private func add(_ kind: ConnectionProfile.Kind) { sheet = .profile(ConnectionProfile(kind: kind), .new) }

    private func deletionNote(_ profile: ConnectionProfile) -> String {
        profile.login.flatMap { app.logins[$0] }.map { "Přístupové údaje \($0.name) zůstanou." } ?? "Smaže se i uložené heslo."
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
                    Text("Počítač s Windows, obrazovku Macu, nebo server s terminálem.").foregroundStyle(.secondary)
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
        LibraryList(onlyFavorites: $onlyFavorites, actions: LibraryActions(
            open: open, edit: { sheet = .profile($0, .edit) }, duplicate: { sheet = .profile(app.copy(of: $0), .copy(of: $0.id)) }, delete: { deleted = $0 },
            editFolder: { sheet = .folder($0) }, addFolder: { sheet = .folder(ConnectionFolder(name: "", parent: $0), moving: $1) }, deleteFolder: { deletedFolder = $0 }
        )) {
            banner
            if hasNotices { Section { notices } }
        }
    }

    @ViewBuilder private var banner: some View {
        let banner = HeroBanner().listRowInsets(EdgeInsets()).listRowBackground(Color.clear).listRowSeparator(.hidden)
        #if os(iOS)
        Section { banner }
        #else
        // Oddíl by na Macu nechal nad obrázkem prázdné místo.
        banner
        #endif
    }

    /// Připojení, které právě přibylo ve sbalené složce nebo které skrývá filtr, by vypadalo, že se neuložilo. Import může přinést i jen
    /// složky.
    private func reveal(_ profiles: [UUID]) {
        let tree = app.tree, added = profiles.compactMap { app.profiles[$0] }
        let folders = added.compactMap { tree.folder(of: $0)?.id }.flatMap { tree.path(to: $0).map(\.id) }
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

    private var unreadableFiles: [String] { app.folders.unreadableFiles + app.profiles.unreadableFiles + app.logins.unreadableFiles + app.tunnels.unreadableFiles }
    private var hasNotices: Bool { syncProblem != nil || !unreadableFiles.isEmpty }

    @ViewBuilder private var notices: some View {
        if let syncProblem {
            Button { sheet = .sync } label: { SyncStatusLabel(status: syncProblem).contentShape(.rect) }.buttonStyle(.plain)
        }
        if !unreadableFiles.isEmpty {
            Text("Nešlo načíst: \(unreadableFiles.joined(separator: ", "))").font(.footnote).foregroundStyle(.secondary)
        }
    }

    // MARK: - Akce

    private func importFile() {
        #if DEBUG
        if let file = TestSupport.exchangeFile { return app.open(file) }
        #endif
        picksFile = true
    }

    /// Hláška i otevřený soubor počkají, až se zavře relace nebo rozdělaná úprava. Zavřely by ji i s tím, co v ní je napsané.
    private func showWaiting() {
        guard sheet == nil, app.presented == nil, problem == nil else { return }
        if let message = app.errorMessage {
            app.errorMessage = nil
            problem = message
        } else if let file = app.openedFile {
            app.openedFile = nil
            sheet = .importing(file)
        }
    }

    /// Údaje mohlo mezitím změnit jiné zařízení, pak se připojuje už nová relace.
    private func connect(_ id: UUID) { app.session(for: id)?.connect() }

    private func open(_ profile: ConnectionProfile) {
        guard let session = app.session(for: profile.id) else { return }
        // Připojuje jen klepnutí. Obrazovka to sama dělat nesmí: když připojení změní jiné zařízení, ukáže se znovu.
        session.connect()
        #if os(macOS)
        openWindow(id: "session", value: session.id)
        #else
        app.presented = AppModel.Presented(id: session.id)
        #endif
    }
}
