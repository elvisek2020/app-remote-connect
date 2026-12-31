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

/// Barva složky podle světlého a tmavého režimu.
struct FolderTint: ShapeStyle {
    let color: ConnectionFolder.Color

    init(_ color: ConnectionFolder.Color) { self.color = color }

    func resolve(in environment: EnvironmentValues) -> SwiftUI.Color {
        let rgb = environment.colorScheme == .dark ? color.rgb.dark : color.rgb.light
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
        }
    }
}
