import RemoteKit
import SwiftUI

@main
struct RemoteAppsApp: App {
    @State private var app: AppModel
    #if os(macOS)
    @NSApplicationDelegateAdaptor private var delegate: AppDelegate
    @State private var updates: UpdateController
    #else
    @UIApplicationDelegateAdaptor private var delegate: AppDelegate
    @Environment(\.scenePhase) private var scenePhase
    #endif

    init() {
        #if DEBUG && os(macOS)
        UpdateSelfTest.protectRealData()
        #endif
        let app = AppModel()
        _app = State(initialValue: app)
        #if os(macOS)
        _updates = State(initialValue: UpdateController(app: app))
        #if DEBUG
        ScreenSelfTest.start(app)
        #endif
        #endif
    }

    var body: some Scene {
        #if os(macOS)
        Window("Připojení", id: TabWindowID.main) {
            LibraryView().environment(app).defaultAppStorage(AppDefaults.store)
        }
        .defaultSize(width: 1280, height: 800)
        .commands {
            CommandGroup(replacing: .appInfo) {
                Button("O aplikaci \(AppInfo.name)") { AboutPanel.show() }.disabled(app.lock.isLocked)
                Button("Zkontrolovat aktualizace…") { updates.check() }.disabled(updates.isBusy || app.lock.isLocked)
            }
            CommandGroup(after: .appSettings) { LockCommand(lock: app.lock) }
            LibraryCommands(app: app)
            TabCommands(app: app)
        }

        WindowGroup("Relace", id: TabWindowID.sessions, for: TabWindowID.self) { $id in
            if let id { TabWindow(id: id).environment(app).defaultAppStorage(AppDefaults.store) }
        }
        .defaultSize(width: 1280, height: 800)
        .restorationBehavior(.disabled)
        .commandsRemoved()
        // Soubor s připojeními patří do seznamu.
        .handlesExternalEvents(matching: [])

        WindowGroup("Soubory", id: TabWindowID.files, for: TabWindowID.self) { $id in
            if let id { TabWindow(id: id).environment(app).defaultAppStorage(AppDefaults.store) }
        }
        .defaultSize(width: 620, height: 640)
        .restorationBehavior(.disabled)
        .commandsRemoved()
        .handlesExternalEvents(matching: [])

        Settings { SettingsView(updates: updates).environment(app).defaultAppStorage(AppDefaults.store) }

        MenuBarIcon(app: app)
        #else
        WindowGroup {
            LibraryWindow().environment(app).defaultAppStorage(AppDefaults.store)
        }
        .commands { LibraryCommands(app: app) }

        // Jen na iPadu a jen s volbou Víc oken.
        WindowGroup("Relace", id: AppWindows.sessionGroup, for: UUID.self) { $id in
            if let id { SessionWindow(session: id).environment(app).defaultAppStorage(AppDefaults.store) }
        }
        // Soubor s připojeními patří do seznamu.
        .handlesExternalEvents(matching: [])
        .onChange(of: scenePhase, initial: true) { app.sync.setActive(scenePhase == .active) }
        #endif
    }
}

/// Zkratky seznamu. Otevřená plocha si klávesy bere dřív než nabídka, takže jí je neseberou.
private struct LibraryCommands: Commands {
    let app: AppModel
    #if os(macOS)
    @Environment(\.openWindow) private var openWindow
    @FocusedValue(\.isLibrary) private var isLibrary
    #else
    @FocusedValue(\.library) private var library
    #endif

    var body: some Commands {
        #if os(macOS)
        let _ = app.lockScreen?.openLibrary = { openWindow(id: TabWindowID.main) }
        let _ = app.tabWindows.openWindow = openWindow
        #else
        // Píše se do jiného okna, nebo do relace přes celou obrazovku: zkratky má dostat ona. Čte se to tady, o změně uvnitř
        // skupiny se nabídka nedozví.
        let target = library.flatMap { app.windows.presented[$0] == nil ? $0 : nil }
        #endif
        let isLocked = app.lock.isLocked
        CommandGroup(after: .newItem) {
            #if os(macOS)
            Button("Rychlé připojení…") {
                openWindow(id: TabWindowID.main)
                app.libraryRequest = .quickConnect
            }
            .keyboardShortcut("k").disabled(isLocked)
            // V okně terminálu by seznam nikdo nehledal.
            Button("Hledat připojení") { app.libraryRequest = .search }.keyboardShortcut("f").disabled(isLibrary != true || isLocked)
            #else
            if let target, !isLocked {
                Button("Rychlé připojení…") { ask(.quickConnect, target) }.keyboardShortcut("k")
                Button("Hledat připojení") { ask(.search, target) }.keyboardShortcut("f")
                LockCommand(lock: app.lock)
            }
            #endif
        }
    }

    #if os(iOS)
    private func ask(_ request: AppModel.LibraryRequest, _ library: AppWindows.ID) {
        app.windows.use(library)
        app.libraryRequest = request
    }
    #endif
}

/// Bez zapnutého zámku by nebylo jak odemknout.
private struct LockCommand: View {
    let lock: AppLock

    var body: some View {
        Button("Zamknout teď") { lock.lock() }.keyboardShortcut("l", modifiers: [.control, .command]).disabled(!lock.options.isOn || lock.isLocked)
    }
}

extension FocusedValues {
    #if os(macOS)
    /// V popředí je okno se seznamem.
    @Entry var isLibrary: Bool?
    #else
    /// Okno se seznamem, do kterého se právě píše. Mezi okny vedle sebe systém aktivaci scény nehlásí, takže ji nejde použít.
    @Entry var library: AppWindows.ID?
    #endif
}

/// Volby obrazovek. Zkoušení a testy s oddělenými daty nesmí měnit ty skutečné.
enum AppDefaults {
    static let store: UserDefaults = {
        #if DEBUG
        if let defaults = TestSupport.defaults { return defaults }
        #endif
        return .standard
    }()
}
