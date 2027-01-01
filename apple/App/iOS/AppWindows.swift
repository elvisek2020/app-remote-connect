import RemoteKit
import SwiftUI
import UIKit

/// Okna aplikace a co se v nich ukazuje. iPhone má vždycky jedno, iPad jich může mít víc. Každá relace je vidět nejvýš v jednom:
/// nad seznamem přes celou obrazovku, nebo ve vlastním okně.
@Observable
final class AppWindows {
    /// Volba v Nastavení. Platí jen v tomto zařízení.
    static let allowsMoreKey = "allowsMoreWindows"
    /// Označení okna s relací ve scénách aplikace.
    static let sessionGroup = "session"

    /// Stálé označení okna. Vydrží, i když systém okno na pozadí uklidí z paměti a pak obnoví.
    typealias ID = String

    /// Okna se seznamem, jak se objevila.
    private(set) var libraries: [ID] = []
    /// Relace přes celou obrazovku nad seznamem.
    private(set) var presented: [ID: UUID] = [:]
    /// Relace, které patří vlastní okno. Dokud je relace přes seznam, okno na ni jen odkazuje.
    private(set) var separate: [ID: UUID] = [:]
    /// Okno, které uživatel naposledy použil.
    private(set) var front: ID?

    /// Okno s relací je zavřené, má skončit i ona.
    @ObservationIgnored var onClose: ((UUID) -> Void)?

    init() {
        let center = NotificationCenter.default
        func observe(_ name: Notification.Name, _ work: @escaping @MainActor (AppWindows, UIScene) -> Void) {
            center.addObserver(forName: name, object: nil, queue: nil) { [weak self] note in
                let scene = note.object as? UIScene
                MainActor.assumeIsolated { if let self, let scene { work(self, scene) } }
            }
        }
        observe(UIScene.didActivateNotification) { $0.front = $1.session.persistentIdentifier }
        observe(UIScene.didDisconnectNotification) { $0.disconnected(Self.id(of: $1)) }
        AppDelegate.discarded = { [weak self] in self?.discard($0) }
    }

    static func id(of scene: UIScene) -> ID { scene.session.persistentIdentifier }

    // MARK: - Evidence

    func addLibrary(_ scene: UIScene) {
        let id = Self.id(of: scene)
        if !libraries.contains(id) { libraries.append(id) }
        if scene.activationState == .foregroundActive { front = id }
    }

    func add(_ scene: UIScene, showing session: UUID) {
        let id = Self.id(of: scene)
        separate[id] = session
    }

    /// Systém okno na pozadí uklidil z paměti, nebo ho uživatel zavřel. Jestli se vrátí, se pozná až potom.
    private func disconnected(_ id: ID) {
        libraries.removeAll { $0 == id }
        if front == id { front = nil }
    }

    /// Okno uživatel zavřel, jeho relace má skončit s ním.
    private func discard(_ id: ID) {
        // Okno, které na relaci jen odkazovalo, ji nekončí.
        let own = separate[id].flatMap { isElsewhere($0, than: id) ? nil : $0 }
        let shown = [presented.removeValue(forKey: id), own]
        separate[id] = nil
        for session in shown { if let session { onClose?(session) } }
    }

    // MARK: - Relace

    /// Okno, které ukazuje soubor, chybu a odpovídá na zkratky. Ostatní o nich nevědí.
    var mainLibrary: ID? {
        let allowsMore = AppDefaults.store.bool(forKey: Self.allowsMoreKey)
        return front.flatMap { allowsMore && libraries.contains($0) ? $0 : nil } ?? libraries.first
    }
    /// Uživatel píše do tohohle seznamu.
    func use(_ library: ID) { front = library }
    /// Relace přes hlavní okno se seznamem.
    var covering: UUID? { mainLibrary.flatMap { presented[$0] } }

    /// Seznam, který uživatel otevřel navíc, ačkoli víc oken nemá zapnutých.
    func isExtra(_ id: ID) -> Bool { presented[id] == nil && libraries.first != id }

    private func window(of session: UUID) -> ID? { presented.first { $0.value == session }?.key ?? separate.first { $0.value == session }?.key }

    /// Relaci už ukazuje jiné okno. Systém po novém spuštění vrací stará okna až postupně a uživatel ji mezitím mohl otevřít znovu.
    func isElsewhere(_ session: UUID, than id: ID) -> Bool { window(of: session).map { $0 != id } ?? false }

    /// Ukáže relaci přes seznam. Když už je vidět v jiném okně, přenese dopředu to.
    func present(_ session: UUID, over library: ID) {
        if !bringForward(session, except: library) { presented[library] = session }
    }

    /// - Returns: False, když relace v žádném jiném okně není.
    func bringForward(_ session: UUID, except own: ID? = nil) -> Bool {
        guard let id = window(of: session), id != own else { return false }
        if activate(id) { return true }
        (presented[id], separate[id]) = (nil, nil)
        return false
    }

    @discardableResult
    private func activate(_ id: ID) -> Bool {
        guard let session = Self.session(id) else { return false }
        UIApplication.shared.activateSceneSession(for: UISceneSessionActivationRequest(session: session))
        return true
    }

    private static func session(_ id: ID) -> UISceneSession? { UIApplication.shared.openSessions.first { $0.persistentIdentifier == id } }

    /// Soubor otevřený v okně, které ho neukáže.
    func showMainLibrary(from id: ID?) { if let mainLibrary, mainLibrary != id { activate(mainLibrary) } }

    func hide(_ id: ID) { presented[id] = nil }

    /// Relace skončila. Okno, které patřilo jen jí, se zavře samo.
    func closed(_ session: UUID) { presented = presented.filter { $0.value != session } }

    /// Zavře okno a ukáže seznam. Jinak by po okně přes celou obrazovku zůstala plocha iPadu.
    func close(_ id: ID) {
        guard let closed = Self.session(id) else { return }
        // V opačném pořadí by systém žádost o zavření zahodil.
        UIApplication.shared.requestSceneSessionDestruction(closed, options: nil)
        if let library = libraries.first(where: { $0 != id }) { activate(library) }
    }
}

/// O zavřeném okně ví jen delegát aplikace.
final class AppDelegate: NSObject, UIApplicationDelegate {
    fileprivate static var discarded: (AppWindows.ID) -> Void = { _ in }

    func application(_ application: UIApplication, didDiscardSceneSessions sceneSessions: Set<UISceneSession>) {
        for session in sceneSessions { Self.discarded(session.persistentIdentifier) }
    }
}

// MARK: - Obrazovky oken

/// Okno se seznamem.
struct LibraryWindow: View {
    @Environment(AppModel.self) private var app
    @AppStorage(AppWindows.allowsMoreKey) private var allowsMore = false
    @State private var id: AppWindows.ID?

    var body: some View {
        Group {
            if let id, !allowsMore, app.windows.isExtra(id) {
                ClosedWindow(title: "Víc oken je vypnuto", text: AppWindows.advice) { app.windows.close(id) }
            } else if id != nil || app.windows.libraries.isEmpty {
                LibraryView(window: id)
            } else {
                // Než je jasné, které okno to je. Seznam by v okně navíc jen problikl.
                Color.clear
            }
        }
        .onOpenURL {
            app.open($0)
            app.windows.showMainLibrary(from: id)
        }
        .background {
            SceneReader { scene in
                app.windows.addLibrary(scene)
                id = AppWindows.id(of: scene)
            }
        }
    }
}

extension AppWindows {
    fileprivate static let advice = "Zapneš je v původním okně: Další možnosti › Nastavení… › Víc oken."
}

/// Okno jedné relace na iPadu.
struct SessionWindow: View {
    @Environment(AppModel.self) private var app
    @AppStorage(AppWindows.allowsMoreKey) private var allowsMore = false
    let session: UUID
    @State private var id: AppWindows.ID?

    var body: some View {
        Group {
            if app.sessions[session] != nil, id.map({ app.windows.isElsewhere(session, than: $0) }) ?? true {
                // Dvě okna by se přetahovala o jeden obraz. Než je jasné, které okno to je, neukáže se nic.
                if id == nil { Color.clear } else {
                    ClosedWindow(
                        title: "Připojení je v jiném okně", text: app.profiles[session]?.displayName ?? "", action: "Přejít k němu",
                        perform: { _ = app.windows.bringForward(session, except: id) }, close: close
                    )
                }
            } else if app.sessions[session] != nil {
                SessionScreens(id: session) { app.closeSession(session) }
            } else if allowsMore {
                // Systém okna po novém spuštění vrátí, relace už ale neběží. Připojit se smí, až když o to uživatel stojí.
                ClosedWindow(title: "Připojení skončilo", text: app.profiles[session]?.displayName ?? "V seznamu už není.", perform: canConnect ? { app.session(for: session)?.connect() } : nil, close: close)
            } else {
                ClosedWindow(title: "Víc oken je vypnuto", text: AppWindows.advice, close: close)
            }
        }
        .background {
            SceneReader { scene in
                app.windows.add(scene, showing: session)
                id = AppWindows.id(of: scene)
            }
        }
        .onChange(of: app.sessions[session] == nil) { _, isClosed in if isClosed { close() } }
    }

    private var canConnect: Bool { app.profiles[session].map { $0.kind != .web } ?? false }
    private func close() { if let id { app.windows.close(id) } }
}

/// Obrazovka relace podle jejího druhu.
struct SessionScreens: View {
    @Environment(AppModel.self) private var app
    let id: UUID
    let close: () -> Void

    var body: some View {
        // Údaje mohlo mezitím změnit jiné zařízení, pak se připojuje už nová relace a ta potřebuje i novou obrazovku.
        switch app.sessions[id] {
        case let session as SessionModel: SessionScreen(session: session, connect: connect, close: close).id(ObjectIdentifier(session))
        case let session as TerminalModel: TerminalScreen(session: session, connect: connect, close: close).id(ObjectIdentifier(session))
        default: Color.black
        }
    }

    private func connect() { app.session(for: id)?.connect() }
}

/// Okno, ve kterém není co ukázat.
private struct ClosedWindow: View {
    let title: String
    let text: String
    var action = "Připojit"
    var perform: (() -> Void)?
    let close: () -> Void

    var body: some View {
        ContentUnavailableView {
            Label(title, systemImage: "macwindow.on.rectangle")
        } description: {
            Text(text)
        } actions: {
            if let perform { Button(action, action: perform).buttonStyle(.borderedProminent) }
            Button("Zavřít okno", action: close)
        }
    }
}

/// Řekne, ve které scéně pohled je. SwiftUI to neprozradí.
private struct SceneReader: UIViewRepresentable {
    let found: (UIScene) -> Void

    func makeUIView(context: Context) -> Reader { Reader(found) }
    func updateUIView(_ view: Reader, context: Context) {}

    final class Reader: UIView {
        private let found: (UIScene) -> Void

        init(_ found: @escaping (UIScene) -> Void) {
            self.found = found
            super.init(frame: .zero)
            isUserInteractionEnabled = false
        }

        @available(*, unavailable) required init?(coder: NSCoder) { fatalError("nepoužívá se") }

        override func didMoveToWindow() {
            super.didMoveToWindow()
            guard let scene = window?.windowScene else { return }
            // Až po dokončení aktualizace SwiftUI, jinak by měnila stav uprostřed ní.
            Task { found(scene) }
        }
    }
}
