import RemoteKit
import SwiftUI

/// Přehled: co je ve složce vybrané ve stromu. Bez výběru ukazuje nejvyšší úroveň.
struct OverviewView: View {
    @Environment(AppModel.self) private var app
    let selection: LibrarySelection
    let actions: LibraryActions
    @AppStorage(FolderState.key) private var folderState = FolderState()
    /// Vybraný řádek tabulky. Strom podle něj výběr nemění, jinak by klik na podsložku rovnou odešel jinam.
    @State private var chosen: ListRow?
    /// Nula, než se tabulka poprvé rozvrhne.
    @State private var width = 0.0

    private var selected: ListRow? {
        get { selection.row }
        nonmutating set { selection.row = newValue }
    }

    private struct Item: Identifiable {
        let row: ListRow
        let name: String, symbol: String, tint: AnyShapeStyle
        var address = "", account = "", kind: String
        var status: TabStatus?
        var id: ListRow { row }
    }

    var body: some View {
        let tree = app.tree, folder = folder(tree), isFavorites = selected == .favoritesHeader, items = isFavorites ? tree.favorites.map(item) : items(in: folder, tree)
        VStack(spacing: 0) {
            header(isFavorites ? [] : folder.map(tree.path) ?? [], isFavorites: isFavorites)
            ScrollViewReader { scroll in
                table(items, tree)
                    .onChange(of: selected, initial: true) {
                        chosen = selected?.profile.map { .profile($0) }
                        if let chosen { scroll.scrollTo(chosen) }
                    }
            }
        }
    }

    /// Složka vybraného řádku. Po smazání zbude nejvyšší úroveň.
    private func folder(_ tree: ConnectionTree) -> UUID? {
        switch selected {
        case .folder(let id), .empty(let id): app.folders[id]?.id
        case .profile(let id), .favorite(let id): app.profiles[id].flatMap(tree.folder)?.id
        case .favoritesHeader, .looseHeader, nil: nil
        }
    }

    private func items(in folder: UUID?, _ tree: ConnectionTree) -> [Item] {
        tree.folders(in: folder).map { inner in
            Item(row: .folder(inner.id), name: inner.name, symbol: inner.knownIcon.symbol, tint: AnyShapeStyle(FolderTint(inner.knownColor)), kind: "Složka (\(tree.count(in: inner.id)))")
        } + tree.profiles(in: folder).map(item)
    }

    private func item(_ profile: ConnectionProfile) -> Item {
        Item(
            row: .profile(profile.id), name: profile.displayName, symbol: profile.symbol, tint: profile.tint, address: profile.address + (profile.sshTunnel == nil ? "" : " přes SSH"),
            account: profile.login.flatMap { app.logins[$0]?.username } ?? profile.username, kind: profile.kind.title, status: app.status(of: profile.id)
        )
    }

    // MARK: - Záhlaví

    private func header(_ path: [ConnectionFolder], isFavorites: Bool) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 6) {
            if path.isEmpty, !isFavorites { Text("Všechna připojení").modifier(HeaderTitle()) } else { step("Připojení", nil) }
            if isFavorites {
                separator
                Text("Oblíbené").modifier(HeaderTitle())
            }
            ForEach(path) { folder in
                separator
                if folder.id == path.last?.id { Text(folder.name).modifier(HeaderTitle()) } else { step(folder.name, folder.id) }
            }
        }
        .lineLimit(1)
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 16).padding(.vertical, 10)
    }

    private var separator: some View { Image(systemName: "chevron.right").font(.caption).foregroundStyle(.tertiary).accessibilityHidden(true) }

    private struct HeaderTitle: ViewModifier {
        func body(content: Content) -> some View { content.font(.title3.weight(.semibold)).layoutPriority(1).accessibilityAddTraits(.isHeader) }
    }

    private func step(_ title: String, _ folder: UUID?) -> some View {
        Button(title) { if let folder { open(folder) } else { selected = nil } }.buttonStyle(.plain).foregroundStyle(.secondary)
    }

    // MARK: - Tabulka

    /// V užším přehledu sloupec chybí, aby zbylo místo na název a stav. Ve Windows mizí ve stejném pořadí.
    private static let widthForState = 460.0, widthForAccount = 640.0, widthForKind = 860.0

    private func table(_ items: [Item], _ tree: ConnectionTree) -> some View {
        Table(items, selection: $chosen) {
            TableColumn("Název") { item in
                HStack(spacing: 6) {
                    Image(systemName: item.symbol).foregroundStyle(item.tint).frame(width: 18).accessibilityHidden(true)
                    Text(item.name).lineLimit(1)
                }
            }
            .width(min: 110, ideal: 150)
            TableColumn("Adresa") { Text($0.address).foregroundStyle(.secondary).lineLimit(1) }.width(min: 60, ideal: 120)
            if width >= Self.widthForAccount { TableColumn("Účet") { Text($0.account).foregroundStyle(.secondary).lineLimit(1) }.width(min: 60, ideal: 110, max: 220) }
            if width >= Self.widthForKind { TableColumn("Druh") { Text($0.kind).foregroundStyle(.secondary).lineLimit(1) }.width(min: 60, ideal: 110, max: 150) }
            if width >= Self.widthForState {
                TableColumn("Stav") { item in
                    if let status = item.status, status != .idle {
                        HStack(spacing: 5) {
                            StatusDot(status: status).accessibilityHidden(true)
                            Text(status.title).foregroundStyle(.secondary).lineLimit(1)
                        }
                    }
                }
                .width(min: 90, ideal: 100, max: 200)
            }
        }
        .onGeometryChange(for: Double.self) { $0.size.width } action: { width = $0 }
        .contextMenu(forSelectionType: ListRow.self) { rows in
            if let row = rows.first { menu(row, tree) }
        } primaryAction: { rows in
            if let row = rows.first { activate(row) }
        }
        .onKeyPress(.return) {
            guard let chosen else { return .ignored }
            activate(chosen)
            return .handled
        }
        .accessibilityLabel("Obsah složky")
        .overlay { if items.isEmpty { Text("Prázdná složka").foregroundStyle(.secondary) } }
    }

    @ViewBuilder private func menu(_ row: ListRow, _ tree: ConnectionTree) -> some View {
        let menus = LibraryMenus(app: app, actions: actions)
        switch row {
        case .folder(let id): if let folder = app.folders[id] { menus.menu(folder, tree) }
        case .profile(let id): if let profile = app.profiles[id] { menus.menu(profile, tree, isByName: selected == .favoritesHeader) }
        default: EmptyView()
        }
    }

    private func activate(_ row: ListRow) {
        switch row {
        case .folder(let id): open(id)
        case .profile(let id): if let profile = app.profiles[id] { actions.open(profile) }
        default: break
        }
    }

    /// Ukáže složku a ve stromu ji odkryje.
    private func open(_ folder: UUID) {
        withAnimation { folderState.expand(app.tree.path(to: folder).dropLast().map(\.id)) }
        selected = .folder(folder)
    }
}
