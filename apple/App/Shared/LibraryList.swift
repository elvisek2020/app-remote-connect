import RemoteKit
import SwiftUI
import UniformTypeIdentifiers

/// Co se s položkou seznamu dá dělat mimo seznam samotný.
struct LibraryActions {
    var open: (ConnectionProfile) -> Void
    /// Totéž ve vlastním okně. Nil, když se víc oken otevřít nedá.
    var openWindow: ((ConnectionProfile) -> Void)?
    /// Soubory na serveru SSH.
    var openFiles: (ConnectionProfile) -> Void
    var edit: (ConnectionProfile) -> Void
    var duplicate: (ConnectionProfile) -> Void
    var delete: (ConnectionProfile) -> Void
    var editFolder: (ConnectionFolder) -> Void
    /// Nová složka: nadřazená složka a připojení, které do ní po uložení patří.
    var addFolder: (UUID?, ConnectionProfile?) -> Void
    var deleteFolder: (ConnectionFolder) -> Void
    /// Nové připojení rovnou ve složce.
    var add: (ConnectionProfile.Kind, UUID) -> Void
    /// Přístupové údaje všem připojením ve složce.
    var setLogin: (ConnectionFolder) -> Void
    /// Adresa z hledání, která v seznamu není.
    var quickConnect: (String) -> Void
}

/// Složky a připojení. Řádky složek jsou obyčejné řádky seznamu, takže jdou vnořit, přetáhnout a mají místní nabídku na všech
/// platformách stejně.
struct LibraryList<Header: View>: View {
    @Environment(AppModel.self) private var app
    @Binding var onlyFavorites: Bool
    /// Co uživatel hledá. Hledá se ve všech připojeních, i s filtrem oblíbených.
    @Binding var query: String
    /// Seznam v okně, kterému patří zkratky.
    var isMain = true
    let actions: LibraryActions
    /// Co je nad složkami.
    @ViewBuilder let header: Header
    /// Sbalené složky; platí jen v tomto zařízení.
    @AppStorage(FolderState.key) private var folderState = FolderState()
    @AppStorage("collapsedFavorites") private var hidesFavorites = false
    @State private var drag = ListDrag()
    /// Vybraný řádek na Macu. Při hledání je i jinde vybraný první výsledek, ten připojí Enter.
    @State private var selected: ListRow?
    @FocusState private var focus: Focus?

    private enum Focus { case list, search }

    private var isSearching: Bool { !query.allSatisfy(\.isWhitespace) }

    var body: some View {
        let tree = app.tree, shown = ShownFolder.list(tree, collapsed: folderState.collapsed), results = isSearching ? tree.search(query) : []
        let _ = connect()
        ScrollViewReader { scroll in
            list(tree, shown, results)
                #if os(macOS)
                .focusable().focusEffectDisabled().focused($focus, equals: .list)
                .onKeyPress(keys: [.upArrow, .downArrow, .leftArrow, .rightArrow, .return, .space, .escape]) { press($0, tree, shown, results, scroll) }
                // Jinak by okno po otevření předalo klávesy poli hledání.
                .onAppear { focus = .list }
                .safeAreaInset(edge: .top, spacing: 0) { searchField(results, scroll) }
                #else
                // Pole, které se ukáže až po stažení seznamu, by nikdo nenašel.
                .searchable(text: $query, placement: .navigationBarDrawer(displayMode: .always), prompt: Self.searchPrompt)
                .searchFocused($focus, equals: .search)
                .autocorrectionDisabled().textInputAutocapitalization(.never)
                .onSubmit(of: .search) { submitSearch(results) }
                #endif
        }
        .onChange(of: query) { if isSearching { selected = nil } }
        #if DEBUG
        .onChange(of: selected) { TestSupport.selectedRow = selected }
        #endif
        .onChange(of: app.libraryRequest, initial: true) {
            guard isMain, app.libraryRequest == .search else { return }
            app.libraryRequest = nil
            focus = .search
        }
    }

    private func list(_ tree: ConnectionTree, _ shown: [ShownFolder], _ results: [ConnectionProfile]) -> some View {
        List {
            if isSearching {
                found(results)
            } else {
                header
                if onlyFavorites {
                    favoritesOnly(tree.favorites)
                } else {
                    favorites(tree)
                    ForEach(shown) { folder in
                        Section { ForEach(folder.rows) { row($0, tree) } }
                    }
                    loose(tree, hasFolders: !shown.isEmpty)
                }
            }
        }
        #if os(iOS)
        .listSectionSpacing(.compact)
        .overlay { LiftedRow(drag: drag) }
        #endif
        #if os(macOS)
        .modifier(ListDropTarget(drag: drag))
        #endif
    }

    /// Tažení počítá vždycky s tím, co je zrovna vidět.
    private func connect() {
        drag.makePlan = { row, height in plan(row, height) }
        drag.perform = perform
        #if DEBUG
        TestSupport.draggedRow = { [drag] in drag.item }
        #if os(macOS)
        TestSupport.rowFrames[ObjectIdentifier(drag)] = { [weak drag] in drag?.frame(of: $0, in: $1) }
        #endif
        #endif
    }

    // MARK: - Oblíbené

    @ViewBuilder private func favorites(_ tree: ConnectionTree) -> some View {
        let favorites = tree.favorites
        if !favorites.isEmpty {
            Section {
                HeaderRow(title: "Oblíbené", count: favorites.count, level: 1, isExpanded: !hidesFavorites) {
                    StarBadge()
                } toggle: { click(.favoritesHeader) }
                    .accessibilityIdentifier("oblíbené")
                    .highlighted(isSelected(.favoritesHeader))
                    .dropRow(.favoritesHeader, drag)
                    .id(ListRow.favoritesHeader)
                if !hidesFavorites {
                    ForEach(favorites.map { Shown(row: .favorite($0.id), profile: $0) }) { item in
                        profile(item.profile, as: item.row, level: 2, tree)
                    }
                }
            }
        }
    }

    private struct Shown: Identifiable {
        let row: ListRow, profile: ConnectionProfile
        var id: ListRow { row }
    }

    @ViewBuilder private func favoritesOnly(_ favorites: [ConnectionProfile]) -> some View {
        Section {
            HStack(spacing: 10) {
                StarBadge()
                Text("Jen oblíbené").font(.headline)
                Spacer(minLength: 8)
                Button("Zobrazit vše") { withAnimation { onlyFavorites = false } }.buttonStyle(.borderless)
            }
            .padding(.vertical, 4)
            if favorites.isEmpty {
                VStack(alignment: .leading, spacing: 4) {
                    Text("Zatím tu nic není")
                    Text("Připojení přidáš mezi oblíbená podržením a volbou Přidat do oblíbených, na Macu pravým tlačítkem.").font(.subheadline).foregroundStyle(.secondary)
                }
                .padding(.vertical, 6)
            }
            flat(favorites) { .favorite($0) }
        }
    }

    /// Výpis bez složek. Je podle názvu, takže se v něm nepřesouvá.
    private func flat(_ profiles: [ConnectionProfile], selected: ListRow? = nil, as row: @escaping (UUID) -> ListRow) -> some View {
        ForEach(profiles.map { Shown(row: row($0.id), profile: $0) }) { item in
            let profile = item.profile
            ProfileButton(profile: profile, isConnected: app.isConnected(profile.id), folder: app.folder(of: profile)?.name) { click(item.row) }
                .directlyOpens { actions.open(profile) }
                .contextMenu { menu(profile, app.tree, isByName: true) }
                .highlighted(selected == item.row || isSelected(item.row))
                .modifier(ProfileSwipes(profile: profile, actions: actions))
        }
    }

    // MARK: - Hledání

    private static var searchPrompt: String { "Hledat název, adresu nebo složku" }

    @ViewBuilder private func found(_ results: [ConnectionProfile]) -> some View {
        if results.isEmpty {
            VStack(alignment: .leading, spacing: 10) {
                Text("Nic se nenašlo").font(.headline)
                if QuickAddress.isLikely(query) {
                    Button("Připojit k \(query.trimmingCharacters(in: .whitespaces))…", systemImage: "bolt") { actions.quickConnect(query) }
                } else {
                    Text("Hledá se v názvu, adrese a složce. Když napíšeš víc slov, musí sedět všechna.").font(.subheadline).foregroundStyle(.secondary)
                }
            }
            .padding(.vertical, 6)
        } else {
            flat(results, selected: current(results)) { .profile($0) }
        }
    }

    /// Dokud uživatel nevybere jiný, je vybraný první výsledek.
    private func current(_ results: [ConnectionProfile]) -> ListRow? {
        results.contains { .profile($0.id) == selected } ? selected : results.first.map { .profile($0.id) }
    }

    private func submitSearch(_ results: [ConnectionProfile]) {
        if let row = current(results) { activate(row) } else if isSearching, QuickAddress.isLikely(query) { actions.quickConnect(query) }
    }

    #if os(macOS)
    private func searchField(_ results: [ConnectionProfile], _ scroll: ScrollViewProxy) -> some View {
        HStack(spacing: 6) {
            Image(systemName: "magnifyingglass").foregroundStyle(.secondary).accessibilityHidden(true)
            TextField("Hledat připojení", text: $query, prompt: Text(Self.searchPrompt)).textFieldStyle(.plain).autocorrectionDisabled()
                .focused($focus, equals: .search)
                .onKeyPress(.downArrow) {
                    if isSearching { move(1, in: results.map { .profile($0.id) }, from: current(results), scroll) } else { focus = .list }
                    return .handled
                }
                .onKeyPress(.upArrow) {
                    guard isSearching else { return .ignored }
                    move(-1, in: results.map { .profile($0.id) }, from: current(results), scroll)
                    return .handled
                }
                .onKeyPress(.escape) {
                    endSearch()
                    return .handled
                }
                .onSubmit { submitSearch(results) }
            if !query.isEmpty {
                Button("Zrušit hledání", systemImage: "xmark.circle.fill", action: endSearch).labelStyle(.iconOnly).buttonStyle(.plain).foregroundStyle(.secondary)
            }
        }
        .padding(.horizontal, 10).padding(.vertical, 6)
        .background(.quaternary.opacity(0.6), in: .rect(cornerRadius: 8))
        .padding(.horizontal, 16).padding(.vertical, 8)
        .background(.bar)
    }

    private func endSearch() {
        query = ""
        focus = .list
    }

    // MARK: - Klávesnice na Macu

    /// Řádky, po kterých chodí šipky, odshora dolů.
    private func rows(_ tree: ConnectionTree, _ shown: [ShownFolder], _ results: [ConnectionProfile]) -> [ListRow] {
        if isSearching { return results.map { .profile($0.id) } }
        let favorites = tree.favorites.map { ListRow.favorite($0.id) }
        if onlyFavorites { return favorites }
        return (favorites.isEmpty ? [] : [.favoritesHeader] + (hidesFavorites ? [] : favorites))
            + shown.flatMap(\.rows).map(\.row).filter { if case .empty = $0 { false } else { true } }
            + tree.profiles(in: nil).map { .profile($0.id) }
    }

    private func move(_ step: Int, in rows: [ListRow], from current: ListRow?, _ scroll: ScrollViewProxy) {
        guard !rows.isEmpty else { return }
        let next = current.flatMap(rows.firstIndex).map { min(max($0 + step, 0), rows.count - 1) } ?? (step > 0 ? 0 : rows.count - 1)
        selected = rows[next]
        scroll.scrollTo(rows[next])
    }

    private func press(_ key: KeyPress, _ tree: ConnectionTree, _ shown: [ShownFolder], _ results: [ConnectionProfile], _ scroll: ScrollViewProxy) -> KeyPress.Result {
        guard key.modifiers.isDisjoint(with: [.command, .control, .option, .shift]) else { return .ignored }
        let rows = rows(tree, shown, results), current = isSearching ? current(results) : selected.flatMap { rows.contains($0) ? $0 : nil }
        /// Rozbalená, nebo sbalená; nil u řádku, který sbalit nejde.
        let isExpanded: Bool? = switch current {
        case .folder(let id): !folderState.collapsed.contains(id)
        case .favoritesHeader: !hidesFavorites
        default: nil
        }
        switch key.key {
        case .upArrow: move(-1, in: rows, from: current, scroll)
        case .downArrow: move(1, in: rows, from: current, scroll)
        case .escape where isSearching: endSearch()
        case .return:
            guard let current else { return .ignored }
            activate(current)
        case .space where isExpanded != nil, .leftArrow where isExpanded == true, .rightArrow where isExpanded == false:
            if let current { activate(current) }
        case .leftArrow:
            // Jako ve stromu: z položky na její složku.
            guard let parent = current.flatMap({ header(above: $0, tree, shown) }) else { return .ignored }
            selected = parent
            scroll.scrollTo(parent)
        default: return .ignored
        }
        return .handled
    }

    private func header(above row: ListRow, _ tree: ConnectionTree, _ shown: [ShownFolder]) -> ListRow? {
        if case .favorite = row { return onlyFavorites ? nil : .favoritesHeader }
        return isSearching ? nil : shown.lazy.flatMap(\.rows).first { $0.row == row }?.folder.map { .folder($0) }
    }
    #endif

    // MARK: - Výběr a otevření

    private func isSelected(_ row: ListRow) -> Bool {
        #if os(macOS)
        !isSearching && selected == row
        #else
        false
        #endif
    }

    /// Klepnutí na řádek. Na Macu připojení jen vybere a otevře ho až dvojklik; na dotykové obrazovce výběr nedává smysl.
    private func click(_ row: ListRow) {
        #if os(macOS)
        (selected, focus) = (row, .list)
        // Složku sbalí i jedno klepnutí. Klávesnice a čtečka dvojklik nemají, ty otevřou rovnou.
        let isProfile = switch row {
        case .profile, .favorite: true
        default: false
        }
        if isProfile, let event = NSApp.currentEvent, [.leftMouseDown, .leftMouseUp].contains(event.type), event.clickCount != 2 { return }
        #endif
        activate(row)
    }

    private func activate(_ row: ListRow) {
        switch row {
        case .profile(let id), .favorite(let id): if let profile = app.profiles[id] { actions.open(profile) }
        case .folder(let id): withAnimation { folderState.toggle(id, known: app.folders.folders) }
        case .favoritesHeader: withAnimation { hidesFavorites.toggle() }
        case .empty, .looseHeader: break
        }
    }

    // MARK: - Složky

    @ViewBuilder private func row(_ shownRow: ShownFolder.Row, _ tree: ConnectionTree) -> some View {
        switch shownRow.row {
        case .folder(let id):
            if let folder = app.folders[id] {
                let count = tree.count(in: id), isExpanded = !folderState.collapsed.contains(id)
                HeaderRow(title: folder.name, count: count, level: shownRow.level, isExpanded: isExpanded, hasGrip: true) {
                    FolderBadge(folder)
                } toggle: { click(shownRow.row) }
                    .accessibilityActions { quickActions(folder, tree) }
                    .accessibilityIdentifier("složka.\(folder.name)")
                    .dragRow(id, drag, title: folder.name, symbol: folder.knownIcon.symbol)
                    .contextMenu { menu(folder, tree) }
                    .highlighted(isSelected(shownRow.row))
                    .dropRow(shownRow.row, drag, grip: RowGrip(id: id, title: folder.name, symbol: folder.knownIcon.symbol, level: shownRow.level))
            }
        case .empty:
            EmptyFolderRow(level: shownRow.level).dropRow(shownRow.row, drag)
        case .profile(let id):
            if let profile = app.profiles[id] { self.profile(profile, as: shownRow.row, level: shownRow.level, tree) }
        case .favoritesHeader, .favorite, .looseHeader: EmptyView()
        }
    }

    /// Bez složky. Během tažení se nadpis ukáže, i když tam nic není, aby bylo kam připojení ze složky vyndat.
    @ViewBuilder private func loose(_ tree: ConnectionTree, hasFolders: Bool) -> some View {
        let profiles = tree.profiles(in: nil)
        if !profiles.isEmpty || (drag.isActive && hasFolders) {
            Section {
                if hasFolders {
                    Text("Bez složky").font(.headline).padding(.vertical, 10).padding(.leading, RowMetrics.gripSpace).rowFrame(level: 1)
                        .dropRow(.looseHeader, drag)
                        .accessibilityAddTraits(.isHeader)
                }
                ForEach(profiles.map { Shown(row: .profile($0.id), profile: $0) }) { item in
                    profile(item.profile, as: item.row, level: 1, tree)
                }
            }
        }
    }

    private func profile(_ profile: ConnectionProfile, as row: ListRow, level: Int, _ tree: ConnectionTree) -> some View {
        let isByName = row == .favorite(profile.id)
        return ProfileButton(profile: profile, isConnected: app.isConnected(profile.id), level: level, hasGrip: !isByName) { click(row) }
            .directlyOpens { actions.open(profile) }
            .accessibilityActions { quickActions(profile, tree, isByName: isByName) }
            .dragRow(profile.id, drag, title: profile.displayName, symbol: profile.symbol)
            .contextMenu { menu(profile, tree, isByName: isByName) }
            .highlighted(isSelected(row))
            .dropRow(row, drag, grip: isByName ? nil : RowGrip(id: profile.id, title: profile.displayName, symbol: profile.symbol, level: level))
            .modifier(ProfileSwipes(profile: profile, actions: actions))
    }

    // MARK: - Nabídky

    private var moveTitle: String {
        #if os(macOS)
        "Přesunout do složky"
        #else
        // Nabídka má na iOS pevnou šířku a delší popisek by se zalomil.
        "Přesunout"
        #endif
    }

    /// Ze stejného důvodu kratší i tady.
    private var loginTitle: String {
        #if os(macOS)
        "Nastavit přístupové údaje…"
        #else
        "Přístupové údaje…"
        #endif
    }

    private var unfavoriteTitle: String {
        #if os(macOS)
        "Odebrat z oblíbených"
        #else
        "Odebrat hvězdu"
        #endif
    }

    /// - Parameter isByName: Oblíbené jsou vždycky podle názvu. Změna pořadí by se projevila jen ve složce, kde zrovna vidět není.
    @ViewBuilder private func menu(_ profile: ConnectionProfile, _ tree: ConnectionTree, isByName: Bool) -> some View {
        if profile.kind == .web {
            Button("Otevřít v prohlížeči", systemImage: "safari") { actions.open(profile) }
        } else {
            Button("Připojit", systemImage: "play") { actions.open(profile) }
            if let openWindow = actions.openWindow { Button("Otevřít v novém okně", systemImage: "macwindow.badge.plus") { openWindow(profile) } }
            if profile.kind == .ssh { Button("Soubory…", systemImage: "externaldrive") { actions.openFiles(profile) } }
        }
        Button("Upravit", systemImage: "pencil") { actions.edit(profile) }
        Button("Duplikovat", systemImage: "plus.square.on.square") { actions.duplicate(profile) }
        Button(profile.isFavorite ? unfavoriteTitle : "Přidat do oblíbených", systemImage: profile.isFavorite ? "star.slash" : "star") {
            withAnimation { app.setFavorite(!profile.isFavorite, profile) }
        }
        Divider()
        Menu(moveTitle, systemImage: "folder") {
            if !app.folders.folders.isEmpty {
                Picker("Složka", selection: .init(get: { app.folder(of: profile)?.id }, set: { id in withAnimation { app.move(profile, to: id) } })) {
                    FolderOptions(tree: tree, showsIcons: true)
                    Text("Bez složky").tag(UUID?.none)
                }
                .pickerStyle(.inline).labelsHidden()
                Divider()
            }
            Button("Nová složka…", systemImage: "folder.badge.plus") { actions.addFolder(nil, profile) }
        }
        if !isByName {
            let folder = tree.folder(of: profile)?.id
            Menu("Pořadí", systemImage: "arrow.up.arrow.down") {
                Button("Posunout nahoru", systemImage: "arrow.up") { withAnimation { app.move(profile: profile.id, up: true) } }.disabled(!tree.canMove(profile: profile.id, up: true))
                Button("Posunout dolů", systemImage: "arrow.down") { withAnimation { app.move(profile: profile.id, up: false) } }.disabled(!tree.canMove(profile: profile.id, up: false))
                Button("Seřadit podle názvu", systemImage: "textformat") { withAnimation { app.sortProfiles(in: folder) } }.disabled(!tree.profiles(in: folder).contains { $0.order != nil })
            }
        }
        Divider()
        Button("Smazat", systemImage: "trash", role: .destructive) { actions.delete(profile) }
    }

    @ViewBuilder private func menu(_ folder: ConnectionFolder, _ tree: ConnectionTree) -> some View {
        let parent = tree.parent(of: folder.id)
        Button("Upravit složku", systemImage: "pencil") { actions.editFolder(folder) }
        Button(loginTitle, systemImage: "key") { actions.setLogin(folder) }.disabled(tree.allProfiles(in: folder.id).allSatisfy { $0.kind == .web })
        Divider()
        Menu("Nové připojení", systemImage: "plus") {
            ForEach(ConnectionProfile.Kind.listed, id: \.self) { kind in Button(kind.title, systemImage: kind.symbol) { actions.add(kind, folder.id) } }
        }
        if tree.canAddFolder(to: folder.id) { Button("Nová podsložka…", systemImage: "folder.badge.plus") { actions.addFolder(folder.id, nil) } }
        Divider()
        Menu(moveTitle, systemImage: "folder") {
            Picker("Umístění", selection: .init(get: { parent }, set: { id in withAnimation { app.move(folder: folder.id, to: id) } })) {
                FolderOptions(tree: tree, showsIcons: true) { tree.canMove(folder: folder.id, to: $0.id) }
                Text("Nejvyšší úroveň").tag(UUID?.none)
            }
            .pickerStyle(.inline).labelsHidden()
        }
        Menu("Pořadí", systemImage: "arrow.up.arrow.down") {
            Button("Posunout nahoru", systemImage: "arrow.up") { withAnimation { app.move(folder: folder.id, up: true) } }.disabled(!tree.canMove(folder: folder.id, up: true))
            Button("Posunout dolů", systemImage: "arrow.down") { withAnimation { app.move(folder: folder.id, up: false) } }.disabled(!tree.canMove(folder: folder.id, up: false))
            Button("Seřadit podle názvu", systemImage: "textformat") { withAnimation { app.sortFolders(in: parent) } }.disabled(!tree.folders(in: parent).contains { $0.order != nil })
        }
        Divider()
        Button("Smazat složku", systemImage: "trash", role: .destructive) { actions.deleteFolder(folder) }
    }

    /// Nejčastější akce pro VoiceOver bez otevírání nabídky. Posun nahrazuje tažení.
    @ViewBuilder private func quickActions(_ profile: ConnectionProfile, _ tree: ConnectionTree, isByName: Bool) -> some View {
        if profile.kind == .ssh { Button("Soubory") { actions.openFiles(profile) } }
        Button("Upravit") { actions.edit(profile) }
        if !isByName, tree.canMove(profile: profile.id, up: true) { Button("Posunout nahoru") { app.move(profile: profile.id, up: true) } }
        if !isByName, tree.canMove(profile: profile.id, up: false) { Button("Posunout dolů") { app.move(profile: profile.id, up: false) } }
        Button(profile.isFavorite ? "Odebrat z oblíbených" : "Přidat do oblíbených") { app.setFavorite(!profile.isFavorite, profile) }
    }

    @ViewBuilder private func quickActions(_ folder: ConnectionFolder, _ tree: ConnectionTree) -> some View {
        Button("Upravit složku") { actions.editFolder(folder) }
        if tree.canMove(folder: folder.id, up: true) { Button("Posunout nahoru") { app.move(folder: folder.id, up: true) } }
        if tree.canMove(folder: folder.id, up: false) { Button("Posunout dolů") { app.move(folder: folder.id, up: false) } }
    }

    // MARK: - Přetahování

    private func plan(_ row: ListRow, _ height: Double) -> DropPlan? {
        let tree = app.tree
        // Připojení mohlo během tažení změnit nebo smazat jiné zařízení.
        let item: DraggedItem? = drag.item.flatMap { id in app.profiles[id].map(DraggedItem.profile) ?? app.folders[id].map { .folder($0.id) } }
        return item.flatMap { DropPlan.make($0, over: row, at: height, shown: ShownFolder.list(tree, collapsed: folderState.collapsed), in: tree) }
    }

    private func perform(_ step: DropPlan.Step) {
        withAnimation {
            switch step {
            case .placeProfile(let id, let placement): app.move(profile: id, placement)
            case .putProfile(let id, let folder): if let profile = app.profiles[id] { app.move(profile, to: folder) }
            case .placeFolder(let id, let placement): app.move(folder: id, placement)
            case .putFolder(let id, let parent): app.move(folder: id, to: parent)
            case .addFavorite(let id): if let profile = app.profiles[id] { app.setFavorite(true, profile) }
            }
        }
    }
}

/// Sbalené složky v předvolbách. Smazané se z nich při další změně ztratí.
struct FolderState: RawRepresentable {
    static let key = "collapsedFolders"
    private(set) var collapsed: Set<UUID> = []

    init() {}
    init?(rawValue: String) { collapsed = Set(rawValue.split(separator: " ").compactMap { UUID(uuidString: String($0)) }) }
    var rawValue: String { collapsed.map(\.uuidString).sorted().joined(separator: " ") }

    mutating func toggle(_ id: UUID, known: [ConnectionFolder]) { collapsed = collapsed.symmetricDifference([id]).intersection(known.map(\.id)) }
    mutating func expand(_ ids: some Sequence<UUID>) { collapsed.subtract(ids) }
}

// MARK: - Řádky

/// Záhlaví složky nebo Oblíbených. Klepnutí ho sbalí.
private struct HeaderRow<Badge: View>: View {
    let title: String
    let count: Int, level: Int, isExpanded: Bool
    var hasGrip = false
    @ViewBuilder let badge: Badge
    let toggle: () -> Void

    var body: some View {
        Button(action: toggle) {
            HStack(spacing: 10) {
                GripIcon(isShown: hasGrip)
                badge
                Text(title).font(.headline).foregroundStyle(Color.primary).lineLimit(2).multilineTextAlignment(.leading)
                Spacer(minLength: 8)
                Text(count, format: .number).font(.subheadline).foregroundStyle(.secondary)
                Image(systemName: "chevron.down").font(.footnote.weight(.semibold)).foregroundStyle(.secondary)
                    .rotationEffect(.degrees(isExpanded ? 0 : -90))
            }
            .padding(.vertical, 8)
            .rowFrame(level: level)
        }
        .buttonStyle(.plain)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(title)
        .accessibilityValue("\(isExpanded ? "Rozbaleno" : "Sbaleno"), připojení: \(count)" + (level > 1 ? ", úroveň \(level)" : ""))
        .accessibilityAddTraits([.isHeader, .isButton])
        .accessibilityAction { toggle() }
    }
}

private struct StarBadge: View {
    var body: some View {
        Image(systemName: "star.fill").resizable().scaledToFit().frame(width: 17, height: 17).foregroundStyle(StarTint()).frame(width: 30, height: 30)
            .background(StarTint().opacity(0.16), in: .rect(cornerRadius: 8.4)).accessibilityHidden(true)
    }
}

/// Zlatá; na bílém tmavší, aby byla hvězda vidět.
private struct StarTint: ShapeStyle {
    func resolve(in environment: EnvironmentValues) -> Color {
        environment.colorScheme == .dark ? Color(red: 1, green: 0.8, blue: 0.2) : Color(red: 0.88, green: 0.58, blue: 0)
    }
}

private struct EmptyFolderRow: View {
    let level: Int
    @ScaledMetric(relativeTo: .title2) private var iconWidth = RowMetrics.iconWidth

    var body: some View {
        // Začíná tam, kde by začínal název připojení. Jinak by vypadal jako obsah nadřazené složky.
        Text("Prázdná složka").foregroundStyle(.secondary).padding(.vertical, 12).padding(.leading, RowMetrics.gripSpace + iconWidth + RowMetrics.iconSpacing).rowFrame(level: level)
    }
}

private struct ProfileButton: View {
    let profile: ConnectionProfile
    let isConnected: Bool
    var level = 1
    var hasGrip = false
    /// Ve výpisu bez složek, odkud připojení je.
    var folder: String?
    let click: () -> Void
    @ScaledMetric(relativeTo: .title2) private var iconWidth = RowMetrics.iconWidth
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize

    var body: some View {
        Button(action: click) {
            HStack(spacing: RowMetrics.iconSpacing) {
                GripIcon(isShown: hasGrip)
                Image(systemName: profile.symbol).font(.title2).foregroundStyle(profile.tint).frame(width: iconWidth).accessibilityLabel(profile.kind.title)
                VStack(alignment: .leading, spacing: 2) {
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text(profile.displayName).font(.headline)
                        if profile.isFavorite { Image(systemName: "star.fill").font(.caption).foregroundStyle(StarTint()).accessibilityLabel("Oblíbené") }
                    }
                    HStack(alignment: .firstTextBaseline, spacing: 5) {
                        // S vlastní ikonou musí být druh vidět jinde.
                        if profile.knownIcon != nil { Image(systemName: profile.kind.symbol).accessibilityHidden(true) }
                        Text(detail)
                    }
                    .font(.subheadline).foregroundStyle(.secondary)
                    if isConnected, dynamicTypeSize.isAccessibilitySize { connected }
                }
                Spacer(minLength: 8)
                if isConnected, !dynamicTypeSize.isAccessibilitySize { connected }
            }
            .multilineTextAlignment(.leading)
            .padding(.vertical, 9)
            .rowFrame(level: level)
        }
        .buttonStyle(.plain)
    }

    private var connected: some View { Text("Připojeno").font(.footnote).foregroundStyle(.green) }

    private var detail: String {
        var text = profile.username.isEmpty ? profile.address : "\(profile.username) na \(profile.address)"
        if profile.sshTunnel != nil { text += " přes SSH" }
        if let folder { text += ", \(folder)" }
        return text
    }
}

private struct ProfileSwipes: ViewModifier {
    let profile: ConnectionProfile
    let actions: LibraryActions

    func body(content: Content) -> some View {
        content.swipeActions {
            Button("Smazat", systemImage: "trash", role: .destructive) { actions.delete(profile) }
            Button("Upravit", systemImage: "pencil") { actions.edit(profile) }
        }
    }
}

/// Úchyt na začátku řádku, aby bylo vidět, že jde přetáhnout. Kde se pořadí měnit nedá, zůstane po něm jen místo.
private struct GripIcon: View {
    let isShown: Bool

    var body: some View {
        Image(systemName: "line.3.horizontal").font(.system(size: 12, weight: .semibold)).foregroundStyle(.tertiary)
            .frame(width: RowMetrics.gripWidth, height: 30).contentShape(.rect)
            .opacity(isShown ? 1 : 0)
            #if os(macOS)
            .pointerStyle(isShown ? .grabIdle : nil)
            #endif
            .accessibilityHidden(true)
    }
}

extension View {
    /// Čtečka na Macu řádek rovnou otevře, dvojklik nemá.
    fileprivate func directlyOpens(_ open: @escaping () -> Void) -> some View {
        #if os(macOS)
        accessibilityAction { open() }
        #else
        self
        #endif
    }

    /// Řádek od kraje ke kraji, vybraný s podkladem.
    fileprivate func highlighted(_ isSelected: Bool) -> some View {
        background { if isSelected { RoundedRectangle(cornerRadius: 9).fill(.tint.opacity(0.18)).padding(.horizontal, 4).padding(.vertical, 1) } }
            .listRowInsets(EdgeInsets())
            .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    /// Obsah řádku i s okraji, aby se dalo klepnout a pustit kamkoli do něj. Hlubší úroveň je víc vpravo.
    fileprivate func rowFrame(level: Int) -> some View {
        frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
            .padding(.leading, RowMetrics.leading(level)).padding(.trailing, 16)
            .contentShape(.rect)
    }
}

private enum RowMetrics {
    static let iconWidth: CGFloat = 34, iconSpacing: CGFloat = 10, gripWidth: CGFloat = 16
    /// Kolik zabere úchyt i s mezerou za ním.
    static let gripSpace = gripWidth + iconSpacing
    static func leading(_ level: Int) -> CGFloat { 10 + CGFloat(level - 1) * 20 }
}

// MARK: - Tažení

/// Řádek, který má úchyt, a co se z něj ukáže pod prstem.
private struct RowGrip: Equatable {
    let id: UUID
    let title: String, symbol: String
    let level: Int

    /// Kde úchyt v řádku je. O kousek víc, než je vidět, aby se do něj dalo trefit.
    func contains(_ x: CGFloat, in row: CGRect) -> Bool { (row.minX + RowMetrics.leading(level) - 10...row.minX + RowMetrics.leading(level) + RowMetrics.gripSpace).contains(x) }
}

/// Co se zrovna táhne a kam by to spadlo.
@Observable
private final class ListDrag {
    /// Id taženého připojení nebo složky.
    @ObservationIgnored var item: UUID?
    private(set) var plan: DropPlan?
    /// Něco se táhne nad seznamem.
    private(set) var isActive = false
    /// Co na iPhonu a iPadu visí pod prstem při tažení za úchyt a kde v okně prst je. Řádek tažený po podržení ukazuje systém.
    private(set) var lifted: (grip: RowGrip, point: CGPoint)?
    /// Značky v pozadí řádků. Na místo se ptáme až při tažení: řádky posouvá systém a o každém posunu se SwiftUI nedozví.
    @ObservationIgnored let markers = NSHashTable<RowMarker.Marker>.weakObjects()
    @ObservationIgnored var makePlan: (ListRow, Double) -> DropPlan? = { _, _ in nil }
    @ObservationIgnored var perform: (DropPlan.Step) -> Void = { _ in }
    #if os(iOS)
    /// Seznam svého příjemce nedrží.
    @ObservationIgnored private(set) lazy var receiver = CollectionDrop(self)

    func grip(at point: CGPoint) -> RowGrip? {
        markers.allObjects.lazy.compactMap { marker in
            marker.grip.flatMap { grip in marker.frameInWindow.flatMap { $0.contains(point) && grip.contains(point.x, in: $0) ? grip : nil } }
        }.first
    }

    func carry(_ grip: RowGrip, to point: CGPoint) {
        item = grip.id
        lifted = (grip, point)
        _ = hover(at: point.y)
    }

    /// - Parameter y: Nil, když systém tažení přerušil.
    func putDown(at y: CGFloat?) {
        lifted = nil
        if let y { _ = drop(at: y) } else {
            leave()
            item = nil
        }
    }
    #endif

    /// Mezi oddíly je mezera; co se do ní pustí, patří k nejbližšímu řádku. Pod posledním řádkem už nic není, tam patří všechno k němu.
    private static let reach = 24.0

    /// Řádek v dané výšce okna a jak vysoko v něm to je, od 0 do 1.
    private func row(at y: CGFloat) -> (row: ListRow, height: Double)? {
        func distance(_ frame: CGRect) -> CGFloat { max(frame.minY - y, y - frame.maxY, 0) }
        let rows = markers.allObjects.compactMap { marker in marker.frameInWindow.map { (marker.row, $0) } }
        guard let (row, frame) = rows.min(by: { distance($0.1) < distance($1.1) }), frame.height > 0,
              distance(frame) <= Self.reach || rows.allSatisfy({ $0.1.maxY <= frame.maxY }) && y > frame.maxY else { return nil }
        return (row, min(max((y - frame.minY) / frame.height, 0), 1))
    }

    #if DEBUG && os(macOS)
    func frame(of row: ListRow, in window: NSWindow) -> CGRect? { markers.allObjects.first { $0.row == row && $0.window === window }?.frameInWindow }
    #endif

    /// - Returns: Jestli sem položku pustit jde.
    func hover(at y: CGFloat) -> Bool {
        let plan = row(at: y).flatMap { makePlan($0.row, $0.height) }
        if self.plan != plan { self.plan = plan }
        if !isActive { withAnimation { isActive = true } }
        return plan != nil
    }

    func leave() {
        plan = nil
        withAnimation { isActive = false }
    }

    func drop(at y: CGFloat) -> Bool {
        let plan = row(at: y).flatMap { makePlan($0.row, $0.height) }
        leave()
        item = nil
        if let plan { perform(plan.step) }
        return plan != nil
    }
}

extension UTType {
    /// Druh, který zná jen tahle aplikace. Co řádek je, řekne název u taženého obsahu, a ten mimo aplikaci vidět není.
    fileprivate static let libraryRow = UTType.remoteAppsExport
}

#if os(macOS)
private struct ListDropTarget: ViewModifier {
    let drag: ListDrag
    @State private var top = 0.0

    func body(content: Content) -> some View {
        content
            .onDrop(of: [.libraryRow], delegate: Delegate(drag: drag, top: top))
            .onGeometryChange(for: CGFloat.self) { $0.frame(in: .global).minY } action: { top = $0 }
    }

    private struct Delegate: DropDelegate {
        let drag: ListDrag
        let top: CGFloat

        /// Soubor s připojeními z Finderu má stejný druh, ale řádek seznamu to není.
        func validateDrop(info: DropInfo) -> Bool { drag.item != nil && !info.hasItemsConforming(to: [.fileURL]) }
        func dropUpdated(info: DropInfo) -> DropProposal? { DropProposal(operation: drag.hover(at: info.location.y + top) ? .move : .forbidden) }
        func dropExited(info: DropInfo) { drag.leave() }
        func performDrop(info: DropInfo) -> Bool { drag.drop(at: info.location.y + top) }
    }
}
#else
/// Řádek ani celý seznam ve SwiftUI na iOS puštění nepřijmou, spolkne ho `UICollectionView` pod nimi. Ptá se proto přímo ona,
/// připojí ji značka v řádku. Posouvání u kraje obrazovky si tím řeší sama.
///
/// Tažení za úchyt začíná hned, bez podržení, a to systém neumí. Gesto pro něj má celý seznam, ne řádek: ten může během tažení
/// odjet z obrazovky.
private final class CollectionDrop: NSObject, UICollectionViewDropDelegate, UIGestureRecognizerDelegate {
    private unowned let drag: ListDrag
    private let pan = UIPanGestureRecognizer()
    /// Prst na úchytu a co za něj drží.
    private weak var finger: UITouch?
    private var grip: RowGrip?
    /// Co se opravdu táhne.
    private var dragged: RowGrip?
    private var scrolling: CADisplayLink?

    init(_ drag: ListDrag) {
        self.drag = drag
        super.init()
        pan.addTarget(self, action: #selector(panned))
        pan.maximumNumberOfTouches = 1
        pan.delegate = self
    }

    func connect(to list: UICollectionView) {
        if list.dropDelegate !== self { list.dropDelegate = self }
        if pan.view !== list { list.addGestureRecognizer(pan) }
    }

    // MARK: Tažení za úchyt

    func gestureRecognizer(_ recognizer: UIGestureRecognizer, shouldReceive touch: UITouch) -> Bool {
        // Systém se ptá i na další prst, když už první táhne. Ten nesmí taženou položku vyměnit ani pustit.
        if pan.state != .possible || finger.map({ $0 !== touch && $0.phase != .ended && $0.phase != .cancelled }) == true { return false }
        guard let grip = drag.grip(at: touch.location(in: nil)) else { return false }
        (finger, self.grip) = (touch, grip)
        return true
    }

    /// Posouvání seznamu i akce po přejetí počkají, jestli to není tažení.
    func gestureRecognizer(_ recognizer: UIGestureRecognizer, shouldBeRequiredToFailBy other: UIGestureRecognizer) -> Bool { other is UIPanGestureRecognizer }

    @objc private func panned() {
        let point = pan.location(in: nil)
        switch pan.state {
        case .began:
            guard let grip else { return }
            dragged = grip
            UIImpactFeedbackGenerator(style: .medium).impactOccurred()
            drag.carry(grip, to: point)
            scrolling = CADisplayLink(target: self, selector: #selector(scroll))
            scrolling?.add(to: .main, forMode: .common)
        case .changed: if let dragged { drag.carry(dragged, to: point) }
        case .ended, .cancelled, .failed:
            scrolling?.invalidate()
            scrolling = nil
            guard dragged != nil else { return }
            dragged = nil
            drag.putDown(at: pan.state == .ended ? point.y : nil)
        default: break
        }
    }

    /// U kraje se seznam posouvá sám, tím rychleji, čím blíž u něj prst je.
    @objc private func scroll(_ link: CADisplayLink) {
        guard let dragged, let list = pan.view as? UICollectionView else { return }
        let insets = list.adjustedContentInset, visible = list.bounds.inset(by: insets), y = pan.location(in: list).y, edge = 70.0
        let depth = y < visible.minY + edge ? y - visible.minY - edge : max(y - visible.maxY + edge, 0)
        guard depth != 0 else { return }
        let top = -insets.top, bottom = max(top, list.contentSize.height + insets.bottom - list.bounds.height)
        let offset = min(max(list.contentOffset.y + min(max(depth / edge, -1), 1) * 700 * (link.targetTimestamp - link.timestamp), top), bottom)
        guard offset != list.contentOffset.y else { return }
        list.contentOffset.y = offset
        drag.carry(dragged, to: pan.location(in: nil))
    }

    // MARK: Tažení od systému

    private func height(_ session: any UIDropSession, _ list: UICollectionView) -> CGFloat { list.convert(session.location(in: list), to: nil).y }

    /// Seznam se během tažení ptá na obsah i jiných řádků, takže rozhoduje, co se opravdu táhne.
    private func recognize(_ session: any UIDropSession) -> Bool {
        guard let provider = session.localDragSession?.items.first?.itemProvider, provider.hasItemConformingToTypeIdentifier(UTType.libraryRow.identifier),
              let id = provider.suggestedName.flatMap(UUID.init) else { return false }
        drag.item = id
        return true
    }

    func collectionView(_ list: UICollectionView, canHandle session: any UIDropSession) -> Bool { recognize(session) }

    func collectionView(_ list: UICollectionView, dropSessionDidUpdate session: any UIDropSession, withDestinationIndexPath path: IndexPath?) -> UICollectionViewDropProposal {
        UICollectionViewDropProposal(operation: recognize(session) && drag.hover(at: height(session, list)) ? .move : .cancel, intent: .unspecified)
    }

    func collectionView(_ list: UICollectionView, dropSessionDidExit session: any UIDropSession) { drag.leave() }
    func collectionView(_ list: UICollectionView, dropSessionDidEnd session: any UIDropSession) { drag.leave() }

    func collectionView(_ list: UICollectionView, performDropWith coordinator: any UICollectionViewDropCoordinator) {
        if recognize(coordinator.session) { _ = drag.drop(at: height(coordinator.session, list)) }
    }
}
#endif

/// Neviditelný pohled v pozadí řádku, který ví, kde v okně řádek zrovna je.
private struct RowMarker {
    let row: ListRow
    let drag: ListDrag
    let grip: RowGrip?

    #if os(macOS)
    typealias PlatformView = NSView
    #else
    typealias PlatformView = UIView
    #endif

    final class Marker: PlatformView {
        var row: ListRow
        var grip: RowGrip?
        private let drag: ListDrag

        init(_ row: ListRow, _ drag: ListDrag) {
            (self.row, self.drag) = (row, drag)
            super.init(frame: .zero)
            drag.markers.add(self)
            #if os(iOS)
            isUserInteractionEnabled = false
            #endif
        }

        @available(*, unavailable) required init?(coder: NSCoder) { nil }

        /// Počátek je vlevo nahoře. Nil, když řádek není vidět.
        var frameInWindow: CGRect? {
            guard let window else { return nil }
            #if os(iOS)
            // Řádky sbalené složky zůstávají skryté na svém starém místě, přes ty, které jsou vidět.
            guard !sequence(first: self as UIView, next: \.superview).contains(where: \.isHidden) else { return nil }
            #endif
            let frame = convert(bounds, to: nil)
            #if os(macOS)
            guard let content = window.contentView else { return nil }
            return CGRect(x: frame.minX, y: content.bounds.height - frame.maxY, width: frame.width, height: frame.height)
            #else
            return window.bounds.intersects(frame) ? frame : nil
            #endif
        }

        #if os(macOS)
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        #else
        override func didMoveToWindow() {
            super.didMoveToWindow()
            connect()
        }

        func connect() {
            guard window != nil, let list = sequence(first: self as UIView, next: \.superview).first(where: { $0 is UICollectionView }) as? UICollectionView else { return }
            drag.receiver.connect(to: list)
        }
        #endif
    }
}

#if os(macOS)
extension RowMarker: NSViewRepresentable {
    func makeNSView(context: Context) -> Marker { Marker(row, drag) }
    func updateNSView(_ view: Marker, context: Context) { (view.row, view.grip) = (row, grip) }
}
#else
extension RowMarker: UIViewRepresentable {
    func makeUIView(context: Context) -> Marker { Marker(row, drag) }
    func updateUIView(_ view: Marker, context: Context) {
        (view.row, view.grip) = (row, grip)
        view.connect()
    }
}
#endif

/// Označí řádek a ukáže na něm, kam by tažená položka spadla.
private struct DropRow: ViewModifier {
    let row: ListRow
    let drag: ListDrag
    let grip: RowGrip?

    func body(content: Content) -> some View {
        content
            .background { RowMarker(row: row, drag: drag, grip: grip) }
            .background { if drag.plan?.mark == .inside(row) { RoundedRectangle(cornerRadius: 10).fill(.tint.opacity(0.22)).strokeBorder(.tint, lineWidth: 2).padding(3) } }
            .overlay(alignment: .top) { if drag.plan?.mark == .above(row) { line } }
            .overlay(alignment: .bottom) { if drag.plan?.mark == .below(row) { line } }
            .listRowInsets(EdgeInsets())
    }

    /// Začíná na odsazení toho místa, kam položka spadne. Pod posledním řádkem rozbalené složky je podle toho vidět, jestli skončí
    /// v ní, nebo za ní.
    private var line: some View {
        Capsule().fill(.tint).frame(height: 4).padding(.leading, RowMetrics.leading(drag.plan?.level ?? 1)).padding(.trailing, 12).allowsHitTesting(false)
    }
}

extension View {
    /// - Parameter grip: Jen řádek, kterému jde měnit pořadí.
    fileprivate func dropRow(_ row: ListRow, _ drag: ListDrag, grip: RowGrip? = nil) -> some View { modifier(DropRow(row: row, drag: drag, grip: grip)) }

    /// - Parameters title, symbol: Co se táhne pod prstem. Celý řádek by zakryl čáru, která ukazuje, kam položka spadne.
    fileprivate func dragRow(_ id: UUID, _ drag: ListDrag, title: String, symbol: String) -> some View {
        onDrag {
            drag.item = id
            let provider = NSItemProvider()
            provider.suggestedName = id.uuidString
            // Obsah nikdo nečte, stačí vědět, že se něco táhne.
            provider.registerDataRepresentation(forTypeIdentifier: UTType.libraryRow.identifier, visibility: .ownProcess) { completion in
                completion(Data(), nil)
                return nil
            }
            return provider
        } preview: {
            DraggedLabel(title: title, symbol: symbol).contentShape(.dragPreview, .capsule)
        }
    }
}

private struct DraggedLabel: View {
    let title: String, symbol: String

    var body: some View {
        Label(title, systemImage: symbol).font(.callout.weight(.medium)).lineLimit(1).padding(.horizontal, 14).padding(.vertical, 9).background(.background, in: .capsule)
    }
}

#if os(iOS)
/// Co visí pod prstem při tažení za úchyt. Je kousek nad ním, aby bylo vidět.
private struct LiftedRow: View {
    let drag: ListDrag

    var body: some View {
        GeometryReader { area in
            if let (grip, point) = drag.lifted {
                let origin = area.frame(in: .global).origin
                DraggedLabel(title: grip.title, symbol: grip.symbol).shadow(radius: 6, y: 2)
                    .offset(x: point.x - origin.x + 8, y: point.y - origin.y - 48)
            }
        }
        .allowsHitTesting(false).accessibilityHidden(true)
    }
}
#endif
