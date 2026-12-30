import RemoteKit
import SwiftUI

@main
struct RemoteAppsApp: App {
    @State private var app = AppModel()

    var body: some Scene {
        #if os(macOS)
        Window("Připojení", id: "library") {
            LibraryView().environment(app).frame(minWidth: 420, minHeight: 320)
        }
        .defaultSize(width: 560, height: 480)

        WindowGroup("Relace", id: "session", for: UUID.self) { $id in
            if let id { SessionWindow(id: id).environment(app) }
        }
        .defaultSize(width: 1280, height: 800)
        .restorationBehavior(.disabled)
        .commandsRemoved()
        #else
        WindowGroup {
            LibraryView().environment(app)
        }
        #endif
    }
}
