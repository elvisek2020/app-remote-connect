import RemoteKit
import SwiftUI

/// Řádek stromu: šipka nebo úchyt, ikona, název a vpravo hvězda a tečka. Ostatní je v popisku a v přehledu.
struct TreeRow: View {
    let title: String, symbol: String
    let tint: AnyShapeStyle
    var level = 1
    /// Nil u toho, co sbalit nejde.
    var isExpanded: Bool?
    var hasGrip = false
    /// Ve výsledcích hledání složka, odkud připojení je.
    var note: String?
    var isFavorite = false
    /// Připojení, jehož stav řádek ukazuje. Ptá se na něj sám, aby se kvůli každé relaci nepřepočítal celý strom.
    var connection: UUID?
    /// Co o řádku řekne popisek a čtečka navíc.
    var value = ""
    let click: () -> Void
    var toggle: () -> Void = {}
    @State private var isHovered = false
    @Environment(AppModel.self) private var app

    private var status: TabStatus? { connection.flatMap(app.status) }

    var body: some View {
        let status = status
        Button(action: click) {
            HStack(spacing: RowMetrics.iconSpacing) {
                // Úchyt jen pod myší, táhnout jde za celý řádek.
                Image(systemName: "line.3.horizontal").font(.system(size: 9, weight: .semibold)).foregroundStyle(.tertiary)
                    .opacity(hasGrip && isHovered ? 1 : 0).frame(width: RowMetrics.gripWidth)
                Image(systemName: symbol).font(.system(size: 13)).foregroundStyle(tint).frame(width: RowMetrics.iconWidth)
                Text(title).lineLimit(1).truncationMode(.tail).layoutPriority(1)
                if let note { Text(note).font(.callout).foregroundStyle(.secondary).lineLimit(1) }
                Spacer(minLength: 2)
                if isFavorite { Image(systemName: "star.fill").font(.system(size: 9)).foregroundStyle(StarTint()) }
                if let status, status != .idle { StatusDot(status: status) }
            }
            .rowFrame(level: level)
        }
        .buttonStyle(.plain)
        .overlay(alignment: .leading) { if let isExpanded { arrow(isExpanded) } }
        .onHover { isHovered = $0 }
        .help([title, value, status?.title].compactMap { $0 }.filter { !$0.isEmpty }.joined(separator: "\n"))
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(title)
        .accessibilityValue(spoken)
        .accessibilityAddTraits(.isButton)
        .accessibilityAction { click() }
    }

    /// Nad řádkem, aby klik na šipku řádek nevybral.
    private func arrow(_ isExpanded: Bool) -> some View {
        Button(action: toggle) {
            Image(systemName: isExpanded ? "chevron.down" : "chevron.right").font(.system(size: 9, weight: .semibold)).foregroundStyle(.secondary)
                .frame(width: RowMetrics.gripWidth + 6, height: RowMetrics.height).contentShape(.rect)
        }
        .buttonStyle(.plain).padding(.leading, RowMetrics.leading(level) - 3)
    }

    private var spoken: String {
        var parts = isExpanded.map { [$0 ? "Rozbaleno" : "Sbaleno"] } ?? []
        parts += [value, status?.title ?? "", isFavorite ? "oblíbené" : "", note.map { "složka \($0)" } ?? "", level > 1 ? "úroveň \(level)" : ""]
        return parts.filter { !$0.isEmpty }.joined(separator: ", ")
    }
}

/// Tečka u otevřeného připojení.
struct StatusDot: View {
    let status: TabStatus

    var body: some View {
        Circle().fill(status.color).frame(width: 7, height: 7).accessibilityLabel(status.title)
    }
}

extension TabStatus {
    var title: String {
        switch self {
        case .idle: "Nepřipojeno"
        case .connecting: "Připojuje se"
        case .connected: "Připojeno"
        case .reconnecting: "Spojení spadlo, obnovuje se"
        case .failed: "Připojení se nepovedlo"
        case .ended: "Odpojeno"
        case .asking: "Čeká na tebe"
        }
    }

    var color: Color {
        switch self {
        case .connected: .green
        case .connecting, .reconnecting, .asking: .orange
        case .failed: .red
        case .idle, .ended: .secondary
        }
    }
}
