import RemoteKit
import SwiftUI

struct LibraryView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.verticalSizeClass) private var verticalSizeClass
    @State private var sheet: Sheet?
    @State private var deleted: ConnectionProfile?
    @State private var deletedFolder: ConnectionFolder?
    @State private var picksFile = false
    /// Hláška, která je zrovna vidět.
    @State private var problem: String?
    /// Sbalené složky; platí jen v tomto zařízení.
    @AppStorage("collapsedFolders") private var collapsed = ""
    #if os(macOS)
    @Environment(\.openWindow) private var openWindow
    #endif

    private enum Sheet: Identifiable {
        case profile(ConnectionProfile)
        /// Složka a připojení, které do ní po uložení patří.
        case folder(ConnectionFolder, moving: ConnectionProfile? = nil)
        case exporting
        case importing(OpenedFile)
        case sync

        var id: String {
            switch self {
            case .profile(let profile): profile.id.uuidString
            case .folder(let folder, _): folder.id.uuidString
            case .exporting: "export"
            case .importing(let file): file.id.uuidString
            case .sync: "sync"
            }
        }
    }

    private var isEmpty: Bool { app.profiles.profiles.isEmpty && app.folders.folders.isEmpty }

    var body: some View {
        @Bindable var app = app
        NavigationStack {
            Group {
                if isEmpty { welcome } else { list }
            }
            .navigationTitle("Připojení")
            .toolbar {
                ToolbarItemGroup(placement: .primaryAction) {
                    Menu("Přidat", systemImage: "plus") {
                        Button("Mac", systemImage: "macbook") { sheet = .profile(ConnectionProfile()) }
                        Button("Počítač s Windows", systemImage: "pc") { sheet = .profile(ConnectionProfile(kind: .windows)) }
                        Button("SSH server", systemImage: "terminal") { sheet = .profile(ConnectionProfile(kind: .ssh)) }
                    }
                    Menu("Další možnosti", systemImage: "ellipsis") {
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
                        Button("Importovat…", systemImage: "square.and.arrow.down", action: importFile)
                        Button("Exportovat…", systemImage: "square.and.arrow.up") { sheet = .exporting }.disabled(isEmpty)
                    }
                }
            }
        }
        .sheet(item: $sheet, onDismiss: showWaiting) { sheet in
            switch sheet {
            case .profile(let profile):
                let isNew = app.profiles[profile.id] == nil
                ProfileEditor(profile: profile, isNew: isNew) { if isNew { expandFolders(of: [profile.id]) } }
            case .folder(let folder, let moving):
                FolderEditor(folder: folder, isNew: app.folders[folder.id] == nil) { saved in
                    if let moving { app.move(moving, to: saved.id) }
                }
            case .exporting: ExportView()
            case .importing(let file): ImportView(file: file, onImport: expandFolders)
            case .sync: SyncView()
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
        .confirmationDialog(
            "Smazat připojení \(deleted?.displayName ?? "")?", isPresented: .init(get: { deleted != nil }, set: { if !$0 { deleted = nil } }),
            titleVisibility: .visible, presenting: deleted
        ) { profile in
            Button("Smazat", role: .destructive) { app.delete(profile) }
        } message: { profile in
            Text("Smaže se i uložené heslo." + app.sync.deletionReach(profile: profile.id).note)
        }
        .confirmationDialog(
            "Smazat složku \(deletedFolder?.name ?? "")?", isPresented: .init(get: { deletedFolder != nil }, set: { if !$0 { deletedFolder = nil } }),
            titleVisibility: .visible, presenting: deletedFolder
        ) { folder in
            Button("Smazat složku", role: .destructive) { withAnimation { app.delete(folder) } }
        } message: { folder in
            Text("Připojení z ní zůstanou, jen budou bez složky." + app.sync.deletionReach(folder: folder.id).note)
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

    // MARK: - Prázdný seznam

    private var welcome: some View {
        ScrollView {
            VStack(spacing: 24) {
                HeroPicture().frame(maxWidth: verticalSizeClass == .compact ? 280 : 440)
                VStack(spacing: 8) {
                    Text("Zatím žádné připojení").font(.title2.bold())
                    Text("Přidej Mac se Sdílením obrazovky, počítač s Windows a Vzdálenou plochou nebo SSH server.")
                        .foregroundStyle(.secondary)
                }
                .multilineTextAlignment(.center).frame(maxWidth: 440)
                ButtonColumn(spacing: 10) {
                    addButton("Přidat Mac", .macScreenSharing)
                    addButton("Přidat Windows", .windows)
                    addButton("Přidat SSH server", .ssh)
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

    private func addButton(_ title: String, _ kind: ConnectionProfile.Kind) -> some View {
        Button { sheet = .profile(ConnectionProfile(kind: kind)) } label: { ButtonColumn.title(title) }
    }

    // MARK: - Seznam

    private var list: some View {
        List {
            banner
            if hasNotices { Section { notices } }
            if app.folders.folders.isEmpty {
                Section { rows(app.profiles.profiles) }
            } else {
                ForEach(app.folders.sections(of: app.profiles.profiles)) { section in
                    if let folder = section.folder {
                        let isExpanded = !collapsedFolders.contains(folder.id)
                        Section {
                            if isExpanded {
                                rows(section.profiles)
                                if section.profiles.isEmpty { Text("Prázdná složka").foregroundStyle(.secondary) }
                            }
                        } header: {
                            header(folder, count: section.profiles.count, isExpanded: isExpanded)
                        }
                    } else {
                        Section { rows(section.profiles) } header: { Text("Bez složky").font(.headline).foregroundStyle(Color.primary).textCase(nil).padding(.vertical, 4) }
                    }
                }
            }
        }
        #if os(iOS)
        .listSectionSpacing(.compact)
        #endif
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

    private func rows(_ profiles: [ConnectionProfile]) -> some View {
        ForEach(profiles) { profile in
            Button { open(profile) } label: { ProfileRow(profile: profile, isConnected: app.isConnected(profile.id)) }
                .buttonStyle(.plain)
                .contextMenu {
                    Button("Upravit", systemImage: "pencil") { sheet = .profile(profile) }
                    Menu("Přesunout do složky", systemImage: "folder") { folderChoice(profile) }
                    Divider()
                    Button("Smazat", systemImage: "trash", role: .destructive) { deleted = profile }
                }
                .swipeActions {
                    Button("Smazat", systemImage: "trash", role: .destructive) { deleted = profile }
                    Button("Upravit", systemImage: "pencil") { sheet = .profile(profile) }
                }
        }
    }

    @ViewBuilder private func folderChoice(_ profile: ConnectionProfile) -> some View {
        if !app.folders.folders.isEmpty {
            Picker("Složka", selection: .init(get: { app.folder(of: profile)?.id }, set: { id in withAnimation { app.move(profile, to: id) } })) {
                ForEach(app.folders.folders) { Label($0.name, systemImage: $0.knownIcon.symbol).tag(UUID?.some($0.id)) }
                Text("Bez složky").tag(UUID?.none)
            }
            .pickerStyle(.inline).labelsHidden()
            Divider()
        }
        Button("Nová složka…", systemImage: "folder.badge.plus") { sheet = .folder(ConnectionFolder(name: ""), moving: profile) }
    }

    /// Klepnutí složku sbalí, podržení (na Macu pravé tlačítko) otevře nabídku.
    private func header(_ folder: ConnectionFolder, count: Int, isExpanded: Bool) -> some View {
        let label = HStack(spacing: 10) {
            FolderBadge(folder)
            Text(folder.name).font(.headline).foregroundStyle(Color.primary).lineLimit(2).multilineTextAlignment(.leading)
            Spacer(minLength: 8)
            if !isExpanded, count > 0 { Text(count, format: .number).font(.subheadline).foregroundStyle(.secondary) }
            Image(systemName: "chevron.down").font(.footnote.weight(.semibold)).foregroundStyle(.secondary)
                .rotationEffect(.degrees(isExpanded ? 0 : -90))
        }
        .padding(.vertical, 4)
        .contentShape(.rect)
        let toggle = { withAnimation { self.toggle(folder.id) } }
        return Group {
            #if os(iOS)
            // Obyčejná místní nabídka se na záhlaví oddílu v iOS neotevře.
            Menu { folderActions(folder) } label: { label } primaryAction: { toggle() }
            #else
            Button(action: toggle) { label }.contextMenu { folderActions(folder) }
            #endif
        }
        .buttonStyle(.plain)
        .textCase(nil)
        .accessibilityLabel(folder.name)
        .accessibilityValue(isExpanded ? "Rozbalená složka" : "Sbalená složka, připojení: \(count)")
        .accessibilityAddTraits(.isHeader)
        .accessibilityIdentifier("složka.\(folder.name)")
    }

    @ViewBuilder private func folderActions(_ folder: ConnectionFolder) -> some View {
        Button("Upravit složku", systemImage: "pencil") { sheet = .folder(folder) }
        Button("Smazat složku", systemImage: "trash", role: .destructive) { deletedFolder = folder }
    }

    private var collapsedFolders: Set<UUID> { Set(collapsed.split(separator: " ").compactMap { UUID(uuidString: String($0)) }) }

    private func toggle(_ id: UUID) { collapse(collapsedFolders.symmetricDifference([id])) }

    /// Připojení, které právě přibylo ve sbalené složce, by vypadalo, že se neuložilo.
    private func expandFolders(of profiles: [UUID]) {
        let folders = profiles.compactMap { app.profiles[$0]?.folder }
        withAnimation { collapse(collapsedFolders.subtracting(folders)) }
    }

    /// Smazané složky se tím z uložené volby ztratí.
    private func collapse(_ folders: Set<UUID>) {
        collapsed = folders.filter { app.folders[$0] != nil }.map(\.uuidString).sorted().joined(separator: " ")
    }

    // MARK: - Upozornění

    private var syncProblem: SyncStatus? { app.sync.isEnabled ? SyncStatus(app.sync).flatMap { $0.isProblem ? $0 : nil } : nil }
    private func syncToggle(_ title: String) -> some View {
        Toggle(title, systemImage: "icloud", isOn: .init(get: { app.sync.isEnabled }, set: { _ in sheet = .sync }))
    }

    private var unreadableFiles: [String] { app.folders.unreadableFiles + app.profiles.unreadableFiles }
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

private struct ProfileRow: View {
    let profile: ConnectionProfile
    let isConnected: Bool
    @ScaledMetric(relativeTo: .title2) private var iconWidth = 36

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: profile.kind.symbol).font(.title2).foregroundStyle(.tint).frame(width: iconWidth)
            VStack(alignment: .leading, spacing: 2) {
                Text(profile.displayName).font(.headline)
                Text(detail).font(.subheadline).foregroundStyle(.secondary)
            }
            Spacer()
            if isConnected { Text("Připojeno").font(.footnote).foregroundStyle(.green) }
        }
        .padding(.vertical, 6)
        .contentShape(.rect)
    }

    private var detail: String {
        let server = profile.port == profile.kind.defaultPort ? profile.host : profile.endpoint.description
        var text = profile.username.isEmpty ? server : "\(profile.username) na \(server)"
        if profile.tunnelRoute != nil { text += " přes SSH" }
        return text
    }
}
