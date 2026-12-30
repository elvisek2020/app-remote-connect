import RemoteDesktopCore
import RemoteDesktopInteraction
import RemoteKit
import SwiftUI

/// Zkratky, které si jinak nechá systém tohoto zařízení.
struct ShortcutMenu: View {
    let session: SessionModel

    private struct Item: Identifiable {
        var title: String
        var keys: String
        var shortcut: Shortcut
        var id: String { shortcut.id }
    }

    private static let mac: [Item] = [
        ("system.appSwitcher", "Přepnout aplikaci"),
        ("system.spotlight", "Spotlight"),
        ("system.missionControl", "Mission Control"),
        ("windows.close", "Zavřít okno"),
        ("windows.quit", "Ukončit aplikaci"),
        ("system.forceQuit", "Vynutit ukončení"),
        ("system.lockScreen", "Zamknout obrazovku"),
    ].compactMap { id, title in
        ShortcutCatalog.shortcut(withID: id).map { Item(title: title, keys: $0.symbols, shortcut: $0) }
    }

    /// Klávesu Windows zastupuje pravý Command.
    private static let windows: [Item] = [
        item("Nabídka Start", "Win", [], .rightCommand),
        item("Přepnout aplikaci", "Alt+Tab", .leftOption, .tab),
        item("Zavřít okno", "Alt+F4", .leftOption, .f4),
        item("Průzkumník", "Win+E", .rightCommand, .e),
        item("Správce úloh", "Ctrl+Shift+Esc", [.leftControl, .leftShift], .escape),
        item("Zabezpečení Windows", "Ctrl+Alt+Delete", [.leftControl, .leftOption], .deleteForward),
        item("Zamknout", "Win+L", .rightCommand, .l),
    ]

    private static func item(_ title: String, _ keys: String, _ modifiers: KeyModifiers, _ key: KeyCode) -> Item {
        Item(title: title, keys: keys, shortcut: Shortcut(id: "windows.\(keys)", title: title, category: .system, modifiers: modifiers, key: key))
    }

    var body: some View {
        Menu("Zkratky", systemImage: "command") {
            ForEach(session.profile.kind == .windows ? Self.windows : Self.mac) { item in
                Button("\(item.title)  \(item.keys)") { session.send(item.shortcut) }
            }
        }
    }
}
