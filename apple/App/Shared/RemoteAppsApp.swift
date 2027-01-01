import RemoteKit
import SwiftUI

@main
struct RemoteAppsApp: App {
    @State private var app: AppModel
    #if os(macOS)
    @State private var updates: UpdateController
    #else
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
        Window("Připojení", id: "library") {
            LibraryView().environment(app).defaultAppStorage(AppDefaults.store).frame(minWidth: 420, minHeight: 320)
        }
        .defaultSize(width: 560, height: 640)
        .commands {
            CommandGroup(replacing: .appInfo) {
                Button("O aplikaci \(AppInfo.name)") { AboutPanel.show() }
                Button("Zkontrolovat aktualizace…") { updates.check() }.disabled(updates.isBusy)
            }
        }

        WindowGroup("Relace", id: "session", for: UUID.self) { $id in
            if let id { SessionWindow(id: id).environment(app).defaultAppStorage(AppDefaults.store) }
        }
        .defaultSize(width: 1280, height: 800)
        .restorationBehavior(.disabled)
        .commandsRemoved()
        // Soubor s připojeními patří do seznamu.
        .handlesExternalEvents(matching: [])

        Settings { SettingsView(updates: updates) }
        #else
        WindowGroup {
            LibraryView().environment(app).defaultAppStorage(AppDefaults.store)
        }
        .onChange(of: scenePhase, initial: true) { app.sync.setActive(scenePhase == .active) }
        #endif
    }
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
