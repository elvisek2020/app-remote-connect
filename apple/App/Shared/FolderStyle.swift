import RemoteKit
import SwiftUI

extension ConnectionFolder.Icon {
    var symbol: String {
        switch self {
        case .folder: "folder.fill"
        case .home: "house.fill"
        case .work: "briefcase.fill"
        case .server: "server.rack"
        case .desktop: "desktopcomputer"
        case .laptop: "laptopcomputer"
        case .phone: "iphone"
        case .tv: "tv"
        case .cloud: "cloud.fill"
        case .globe: "globe"
        case .network: "network"
        case .terminal: "terminal.fill"
        case .code: "chevron.left.forwardslash.chevron.right"
        case .storage: "externaldrive.fill"
        case .camera: "camera.fill"
        case .lightbulb: "lightbulb.fill"
        case .wrench: "wrench.adjustable.fill"
        case .gear: "gearshape.fill"
        case .lock: "lock.fill"
        case .key: "key.fill"
        case .star: "star.fill"
        case .heart: "heart.fill"
        case .people: "person.2.fill"
        case .game: "gamecontroller.fill"
        }
    }

    /// Pro VoiceOver a nápovědu.
    var title: String {
        switch self {
        case .folder: "Složka"
        case .home: "Dům"
        case .work: "Práce"
        case .server: "Server"
        case .desktop: "Stolní počítač"
        case .laptop: "Notebook"
        case .phone: "Telefon"
        case .tv: "Televize"
        case .cloud: "Mrak"
        case .globe: "Zeměkoule"
        case .network: "Síť"
        case .terminal: "Terminál"
        case .code: "Kód"
        case .storage: "Disk"
        case .camera: "Kamera"
        case .lightbulb: "Žárovka"
        case .wrench: "Klíč na matice"
        case .gear: "Ozubené kolo"
        case .lock: "Zámek"
        case .key: "Klíč"
        case .star: "Hvězda"
        case .heart: "Srdce"
        case .people: "Lidé"
        case .game: "Hry"
        }
    }
}

extension ConnectionFolder.Color {
    var title: String {
        switch self {
        case .blue: "Modrá"
        case .teal: "Tyrkysová"
        case .green: "Zelená"
        case .yellow: "Žlutá"
        case .orange: "Oranžová"
        case .red: "Červená"
        case .pink: "Růžová"
        case .purple: "Fialová"
        case .brown: "Hnědá"
        case .gray: "Šedá"
        }
    }
}

/// Barva složky nebo připojení podle světlého a tmavého režimu.
struct FolderTint: ShapeStyle {
    let color: ConnectionFolder.Color

    init(_ color: ConnectionFolder.Color) { self.color = color }

    func resolve(in environment: EnvironmentValues) -> SwiftUI.Color { value(isDark: environment.colorScheme == .dark) }

    func value(isDark: Bool) -> SwiftUI.Color {
        let rgb = isDark ? color.rgb.dark : color.rgb.light
        func part(_ shift: UInt32) -> Double { Double(rgb >> shift & 0xFF) / 255 }
        return SwiftUI.Color(red: part(16), green: part(8), blue: part(0))
    }
}

/// Ikona složky v její barvě.
struct FolderBadge: View {
    let icon: ConnectionFolder.Icon
    let color: ConnectionFolder.Color
    var size: CGFloat = 30

    init(_ folder: ConnectionFolder, size: CGFloat = 30) {
        icon = folder.knownIcon
        color = folder.knownColor
        self.size = size
    }

    var body: some View {
        Image(systemName: icon.symbol).resizable().scaledToFit().fontWeight(.medium)
            .frame(width: size * 0.58, height: size * 0.58)
            .foregroundStyle(FolderTint(color))
            .frame(width: size, height: size)
            .background(FolderTint(color).opacity(0.16), in: .rect(cornerRadius: size * 0.28))
            .accessibilityHidden(true)
    }
}

extension ConnectionProfile.Kind {
    var symbol: String {
        switch self {
        case .windows: "pc"
        case .ssh: "terminal"
        case .macScreenSharing: "macbook"
        case .web: "globe"
        }
    }
}

extension ConnectionProfile {
    /// Vlastní ikona, nebo ikona druhu.
    @MainActor var symbol: String { knownIcon?.symbol ?? kind.symbol }
    /// Vlastní barva, nebo barva aplikace.
    @MainActor var tint: AnyShapeStyle { knownColor.map { AnyShapeStyle(FolderTint($0)) } ?? AnyShapeStyle(.tint) }
}

/// Výběr barvy a ikony, dva oddíly do formuláře. Jména jsou, jak jsou v souboru, takže to z novější verze zůstane, dokud
/// uživatel nevybere jiné.
struct StyleSections: View {
    @Binding var icon: String?
    @Binding var color: String?
    /// Druh připojení, které může mít vzhled podle něj. Složka ho nemá.
    var kind: ConnectionProfile.Kind?

    private static let byKind = "Podle druhu"
    private var tint: AnyShapeStyle { color.flatMap(ConnectionFolder.Color.init).map { AnyShapeStyle(FolderTint($0)) } ?? AnyShapeStyle(.tint) }
    private var isNewer: Bool { icon.map { ConnectionFolder.Icon(rawValue: $0) == nil } ?? false || color.map { ConnectionFolder.Color(rawValue: $0) == nil } ?? false }

    var body: some View {
        Section {
            grid {
                if kind != nil {
                    cell(Self.byKind, isSelected: color == nil) { color = nil } label: {
                        // Prstenec, aby se nepletl s modrou.
                        Circle().strokeBorder(.tint, lineWidth: 5).frame(width: 30, height: 30).overlay { if color == nil { checkmark(.tint) } }
                    }
                }
                ForEach(ConnectionFolder.Color.allCases, id: \.self) { item in
                    cell(item.title, isSelected: color == item.rawValue) { color = item.rawValue } label: {
                        Circle().fill(FolderTint(item)).frame(width: 30, height: 30).overlay { if color == item.rawValue { checkmark(.background) } }
                    }
                }
            }
        } header: {
            Text("Barva")
        }
        Section {
            grid {
                if let kind { symbol(kind.symbol, Self.byKind, nil) }
                ForEach(ConnectionFolder.Icon.allCases, id: \.self) { symbol($0.symbol, $0.title, $0.rawValue) }
            }
        } header: {
            Text("Ikona")
        } footer: {
            if isNewer { Text("Ikona nebo barva je z novější verze aplikace. Když nevybereš jinou, zůstane.") }
        }
    }

    private func checkmark(_ style: some ShapeStyle) -> some View { Image(systemName: "checkmark").font(.footnote.bold()).foregroundStyle(style) }

    private func symbol(_ name: String, _ title: String, _ value: String?) -> some View {
        let isSelected = icon == value
        return cell(title, isSelected: isSelected) { icon = value } label: {
            Image(systemName: name).font(.title3)
                .foregroundStyle(isSelected ? tint : AnyShapeStyle(.secondary))
                .frame(width: 44, height: 40)
                .background { if isSelected { RoundedRectangle(cornerRadius: 10).fill(tint.opacity(0.16)) } }
        }
    }

    private func cell(_ title: String, isSelected: Bool, select: @escaping () -> Void, @ViewBuilder label: () -> some View) -> some View {
        Button(action: select) { label().frame(minWidth: 44, minHeight: 44).contentShape(.rect) }
            .buttonStyle(.plain)
            .help(title)
            .accessibilityLabel(title)
            .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    private func grid(@ViewBuilder _ items: () -> some View) -> some View {
        LazyVGrid(columns: [GridItem(.adaptive(minimum: 44), spacing: 6)], spacing: 6, content: items).padding(.vertical, 4)
    }
}

/// Ikona a barva připojení. Uloží se až s celým připojením.
struct ProfileStyleEditor: View {
    @Environment(\.dismiss) private var dismiss
    @Binding var profile: ConnectionProfile

    var body: some View {
        FormSheet(title: "Ikona a barva", subtitle: (profile.kind.title, profile.kind.symbol), confirm: .init(title: "Hotovo") { dismiss() }) {
            StyleSections(
                icon: .init(get: { profile.icon }, set: { profile.knownIcon = $0.flatMap(ConnectionFolder.Icon.init) }),
                color: .init(get: { profile.color }, set: { profile.knownColor = $0.flatMap(ConnectionFolder.Color.init) }), kind: profile.kind
            )
        }
    }
}
