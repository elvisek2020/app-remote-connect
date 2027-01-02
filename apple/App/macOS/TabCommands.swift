import AppKit
import RemoteKit
import RemoteSurface
import SwiftUI

/// Kde se otevře nové připojení. Jen v tomto zařízení.
enum OpeningPlace: String, CaseIterable {
    case tab, window

    static let key = "openingPlace"
    static func chosen(_ defaults: UserDefaults) -> SessionTabs.Place { defaults.string(forKey: key).flatMap(Self.init) == .window ? .window : .tab }

    var title: String {
        switch self {
        case .tab: "V záložce"
        case .window: "Ve vlastním okně"
        }
    }
}

/// Zavírání, záložky a strom v nabídkách. Plocha si klávesy bere dřív než nabídka, takže jí je neseberou.
struct TabCommands: Commands {
    let app: AppModel
    @FocusedValue(\.isLibrary) private var isLibrary
    @AppStorage(MainWindowKeys.hidesTree, store: AppDefaults.store) private var hidesTree = false

    private var isMain: Bool { isLibrary == true && !app.lock.isLocked }

    var body: some Commands {
        CommandGroup(replacing: .saveItem) {
            Button(isMain && app.tabs.active != nil ? "Zavřít záložku" : "Zavřít okno") { Self.close(app) }.keyboardShortcut("w")
            if isMain, app.tabs.active != nil { Button("Zavřít okno") { Self.closeWindow(app, NSApp.keyWindow) }.keyboardShortcut("w", modifiers: [.command, .shift]) }
        }
        CommandGroup(after: .sidebar) {
            Button(MainWindowKeys.treeTitle(hidesTree)) { hidesTree.toggle() }
                .keyboardShortcut("s", modifiers: [.control, .command]).disabled(!isMain)
        }
        CommandGroup(before: .windowList) {
            Button("Další záložka") { Self.step(app, forward: true) }.keyboardShortcut(.tab, modifiers: .control).disabled(!canStep)
            Button("Předchozí záložka") { Self.step(app, forward: false) }.keyboardShortcut(.tab, modifiers: [.control, .shift]).disabled(!canStep)
            Button("Přesunout záložku do vlastního okna") { if let tab = app.tabs.active { app.detach(tab) } }.disabled(!isMain || app.tabs.active == nil)
        }
    }

    private var canStep: Bool { isMain && !app.tabs.docked.isEmpty }

    /// Na Přehledu a v ostatních oknech zavře okno. Dialog nad hlavním oknem záložku zavřít nesmí.
    static func close(_ app: AppModel, in window: NSWindow? = NSApp.keyWindow) {
        guard let window else { return }
        if window === app.tabWindows.main, let tab = app.tabs.active { app.requestClose(tab) } else { closeWindow(app, window) }
    }

    private static func closeWindow(_ app: AppModel, _ window: NSWindow?) {
        if window !== app.tabWindows.main || app.allowsClosingMain() { window?.performClose(nil) }
    }

    /// Terminál se na rozdíl od plochy dostane ke klávesám až po nabídce. Kdo píše do něj, tomu Control+Tab patří, dokud je kam ho poslat.
    static func step(_ app: AppModel, forward: Bool, by event: NSEvent? = NSApp.currentEvent, in window: NSWindow? = NSApp.keyWindow) {
        if let event, event.type == .keyDown, case .session(let id) = app.tabs.active, app.sessions[id]?.phase == .connected, let surface = window?.focusedSurface {
            return surface.keyDown(with: event)
        }
        app.selectNextTab(forward: forward)
    }
}
