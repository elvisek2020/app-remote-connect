import RemoteDesktopInteraction
import RemoteKit
import SwiftUI

/// Zkratky, které si jinak nechá systém tohoto zařízení.
struct ShortcutMenu: View {
    let session: SessionModel

    private static let items: [(id: String, title: String)] = [
        ("system.appSwitcher", "Přepnout aplikaci"),
        ("system.spotlight", "Spotlight"),
        ("system.missionControl", "Mission Control"),
        ("windows.close", "Zavřít okno"),
        ("windows.quit", "Ukončit aplikaci"),
        ("system.forceQuit", "Vynutit ukončení"),
        ("system.lockScreen", "Zamknout obrazovku"),
    ]

    var body: some View {
        Menu("Zkratky", systemImage: "command") {
            ForEach(Self.items, id: \.id) { item in
                if let shortcut = ShortcutCatalog.shortcut(withID: item.id) {
                    Button("\(item.title)  \(shortcut.symbols)") { session.send(shortcut) }
                }
            }
        }
    }
}
