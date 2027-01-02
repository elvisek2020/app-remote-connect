import RemoteKit
import SwiftUI

/// Řada záložek hlavního okna. První je vždycky Přehled, ostatní se posouvají, když se nevejdou.
struct TabStrip: View {
    @Environment(AppModel.self) private var app
    /// Středy záložek v řadě, podle nich se přeskládají při tažení.
    @State private var centers: [SessionTab: Double] = [:]
    @State private var overflows = false
    private static let row = "řada záložek"

    var body: some View {
        HStack(spacing: 4) {
            TabLabel(title: "Přehled", symbol: "square.grid.2x2", tint: AnyShapeStyle(.secondary), isActive: app.tabs.active == nil) { app.select(nil) }
            ScrollViewReader { scroll in
                ScrollView(.horizontal) {
                    HStack(spacing: 4) { ForEach(app.tabs.docked) { item($0) } }.coordinateSpace(.named(Self.row)).frame(height: Self.height)
                }
                .scrollIndicators(.never)
                .onScrollGeometryChange(for: Bool.self) { $0.contentSize.width > $0.containerSize.width + 1 } action: { overflows = $1 }
                .onChange(of: app.tabs.active, initial: true) { _, tab in if let tab { withAnimation { scroll.scrollTo(tab) } } }
            }
            if overflows { TabMenu() }
        }
        .padding(.horizontal, 8)
        .background(.bar)
        .overlay(alignment: .bottom) { Divider() }
        .accessibilityElement(children: .contain).accessibilityLabel("Záložky").accessibilityAddTraits(.isTabBar)
    }

    static let height: CGFloat = 32

    private func item(_ tab: SessionTab) -> some View {
        let profile = app.profile(of: tab), title = tab.title(profile)
        return TabLabel(
            title: title, symbol: tab.symbol(profile), tint: profile?.tint ?? AnyShapeStyle(.tint), status: app.status(of: tab), isActive: app.tabs.active == tab, close: { app.requestClose(tab) }
        ) { app.choose(tab) }
            .onGeometryChange(for: Double.self) { $0.frame(in: .named(Self.row)).midX } action: { centers[tab] = $0 }
            .simultaneousGesture(DragGesture(minimumDistance: 6, coordinateSpace: .named(Self.row)).onChanged { value in
                withAnimation(.snappy(duration: 0.2)) { app.drag(tab, to: value.location.x, centers: centers) }
            })
            #if DEBUG
            .onGeometryChange(for: CGRect.self) { $0.frame(in: .global) } action: { TestSupport.tabFrames[tab] = $0 }
            #endif
            .contextMenu { menu(tab) }
            .accessibilityActions { menu(tab) }
            .id(tab)
    }

    @ViewBuilder private func menu(_ tab: SessionTab) -> some View {
        Button(PlaceButton.detach.0, systemImage: PlaceButton.detach.1) { app.detach(tab) }
        if app.tabs.docked.count > 1 {
            Divider()
            Button("Posunout vlevo", systemImage: "arrow.left") { step(tab, by: -1) }.disabled(app.tabs.docked.first == tab)
            Button("Posunout vpravo", systemImage: "arrow.right") { step(tab, by: 1) }.disabled(app.tabs.docked.last == tab)
        }
        Divider()
        Button("Zavřít záložku", systemImage: "xmark") { app.requestClose(tab) }
    }

    private func step(_ tab: SessionTab, by offset: Int) {
        let row = app.tabs.docked
        guard let index = row.firstIndex(of: tab) else { return }
        // Vpravo: před toho, kdo je až za sousedem.
        let next = offset < 0 ? index - 1 : index + 2
        app.move(tab, before: row.indices.contains(next) ? row[next] : nil)
    }
}

/// Všechny záložky pod sebou, když se do řady nevejdou nebo když řada není vidět.
struct TabMenu: View {
    @Environment(AppModel.self) private var app

    var body: some View {
        Menu("Všechny záložky", systemImage: "chevron.down") {
            Picker("Záložka", selection: .init(get: { app.tabs.active }, set: { app.choose($0) })) {
                Label("Přehled", systemImage: "square.grid.2x2").tag(SessionTab?.none)
                ForEach(app.tabs.docked) { tab in
                    let profile = app.profile(of: tab)
                    Label(tab.title(profile), systemImage: tab.symbol(profile)).tag(SessionTab?.some(tab))
                }
            }
            .pickerStyle(.inline).labelsHidden()
        }
        .labelStyle(.iconOnly).menuStyle(.button).buttonStyle(.accessoryBar).menuIndicator(.hidden).fixedSize().help("Všechny záložky")
    }
}

extension SessionTab {
    func title(_ profile: ConnectionProfile?) -> String {
        let name = profile?.displayName ?? "Připojení"
        return if case .session = self { name } else { "Soubory: \(name)" }
    }

    func symbol(_ profile: ConnectionProfile?) -> String { if case .session = self { profile?.symbol ?? "display" } else { "externaldrive" } }
}

private struct TabLabel: View {
    let title: String, symbol: String
    let tint: AnyShapeStyle
    var status: TabStatus?
    let isActive: Bool
    /// Nil u Přehledu, ten zavřít nejde.
    var close: (() -> Void)?
    let select: () -> Void
    @State private var isHovered = false

    /// Navázané spojení je běžný stav a nic neukazuje.
    private var problem: TabStatus? { status.flatMap { $0 == .connected || $0 == .idle ? nil : $0 } }

    var body: some View {
        Button(action: select) {
            HStack(spacing: 5) {
                Image(systemName: symbol).font(.system(size: 12)).foregroundStyle(tint)
                Text(title).lineLimit(1).truncationMode(.tail).foregroundStyle(isActive && status != .ended ? .primary : .secondary)
                if let problem { mark(problem) }
            }
            .font(.system(size: 12))
            .padding(.leading, 8).padding(.trailing, close == nil ? 8 : Self.closeSpace)
            .frame(height: 24).frame(maxWidth: 190).fixedSize(horizontal: true, vertical: false)
            .background { RoundedRectangle(cornerRadius: 6).fill(.primary.opacity(isActive ? 0.12 : isHovered ? 0.05 : 0)) }
            .contentShape(.rect)
        }
        .buttonStyle(.plain)
        .help([title, status?.title].compactMap { $0 }.joined(separator: "\n"))
        .accessibilityLabel(title)
        .accessibilityValue(status?.title ?? "")
        .accessibilityAddTraits(isActive ? .isSelected : [])
        .overlay(alignment: .trailing) { if let close { cross(close) } }
        .onHover { isHovered = $0 }
    }

    private static let closeSpace: CGFloat = 24

    /// Nad záložkou, aby ji klik na křížek nevybral. Čtečka má zavření mezi akcemi záložky.
    private func cross(_ close: @escaping () -> Void) -> some View {
        Button(action: close) {
            Image(systemName: "xmark").font(.system(size: 8, weight: .bold)).foregroundStyle(.secondary).frame(width: 16, height: 16).contentShape(.rect)
        }
        .buttonStyle(.plain).padding(.trailing, 4).opacity(isActive || isHovered ? 1 : 0).help("Zavřít záložku").accessibilityHidden(true)
    }

    @ViewBuilder private func mark(_ status: TabStatus) -> some View {
        switch status {
        case .connecting, .reconnecting: ProgressView().controlSize(.mini)
        case .asking: Image(systemName: "questionmark.circle.fill").foregroundStyle(.orange)
        case .failed: Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
        case .ended: Circle().strokeBorder(.secondary, lineWidth: 1.5).frame(width: 8, height: 8)
        case .idle, .connected: EmptyView()
        }
    }
}
