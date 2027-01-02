import AppKit
import RemoteKit
import SwiftUI

/// Ikona v liště nabídek: oblíbená připojení a nejčastější akce.
struct MenuBarIcon: Scene {
    /// Volba v Nastavení. Vypne se i vytažením ikony z lišty s klávesou Command.
    static let key = "showsMenuBarIcon"
    static var isShown: Bool { AppDefaults.store.object(forKey: key) as? Bool ?? true }
    static let symbol = "rectangle.connected.to.line.below"

    let app: AppModel
    @AppStorage(key, store: AppDefaults.store) private var isShown = true

    var body: some Scene {
        MenuBarExtra(AppInfo.name, systemImage: Self.symbol, isInserted: $isShown) { MenuBarItems(app: app) }
    }
}

private struct MenuBarItems: View {
    let app: AppModel
    @Environment(\.openWindow) private var openWindow
    @Environment(\.openURL) private var openURL

    var body: some View {
        let favorites = app.tree.favorites
        if !favorites.isEmpty {
            Section("Oblíbené") {
                ForEach(favorites) { profile in
                    Button { open(profile.id) } label: {
                        Image(nsImage: Self.icon(profile))
                        Text(profile.displayName)
                    }
                    // Vlastní ikona o druhu připojení nic neříká.
                    .accessibilityLabel("\(profile.displayName), \(profile.kind.title)")
                }
            }
            Divider()
        }
        Button("Otevřít \(AppInfo.name)") { start { openWindow(id: TabWindowID.main) } }
        Button("Rychlé připojení…") {
            start {
                openWindow(id: TabWindowID.main)
                app.libraryRequest = .quickConnect
            }
        }
        if app.lock.options.isOn {
            Divider()
            Button("Zamknout teď") { app.lock.lock() }.disabled(app.lock.isLocked)
        }
    }

    /// Zamčená aplikace nejdřív chce odemknout. Když to uživatel zruší, nic se neotevře.
    private func start(_ work: @escaping () -> Void) {
        NSApp.activate()
        Task { if await app.lock.unlock() == .verified { work() } }
    }

    private func open(_ id: UUID) {
        start {
            // Mezitím ho mohlo změnit nebo smazat jiné zařízení.
            guard let profile = app.profiles[id] else { return }
            if let link = profile.webLink { return openURL(link.url) }
            guard let session = app.session(for: id) else { return }
            session.connect()
            app.show(.session(id))
        }
    }

    /// Nabídka by jinak symbol vykreslila jednobarevně.
    private static func icon(_ profile: ConnectionProfile) -> NSImage {
        let isDark = NSApp.effectiveAppearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua
        let color = profile.knownColor.map { NSColor(FolderTint($0).value(isDark: isDark)) } ?? .controlAccentColor
        let image = NSImage(systemSymbolName: profile.symbol, accessibilityDescription: nil)?.withSymbolConfiguration(.init(paletteColors: [color]))
        image?.isTemplate = false
        return image ?? NSImage()
    }
}

/// S ikonou v liště aplikace po zavření posledního okna běží dál, bez ní skončí jako dřív.
final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { !MenuBarIcon.isShown }
}
