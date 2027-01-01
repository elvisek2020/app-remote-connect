import RemoteKit
import RemoteSurface
import SwiftUI
import UIKit

/// Zakrytí aplikace na iPhonu a iPadu: logo, když aplikace není v popředí, a zámek. Každá scéna má vlastní okno nad vším ostatním,
/// protože relace přes celou obrazovku, hesla v dialozích ani klávesnice pod překryv ve SwiftUI nepatří.
final class LockScreen {
    private let lock: AppLock
    private let isConnected: () -> Bool
    private let watch: LockWatch
    private var covers: [ObjectIdentifier: Cover] = [:]

    private struct Cover {
        let window: UIWindow
        /// Scéna zrovna není v popředí.
        var isAway = false
    }

    /// Nejvýš, jak to systém dovolí, tedy i nad hlášeními.
    private static let level = UIWindow.Level(rawValue: 10_000_000)

    init(_ lock: AppLock, isConnected: @escaping () -> Bool) {
        (self.lock, self.isConnected) = (lock, isConnected)
        watch = LockWatch(lock) { nil }
        let center = NotificationCenter.default
        func observe<Object: AnyObject>(_ name: Notification.Name, _ type: Object.Type, _ work: @escaping @MainActor (LockScreen, Object) -> Void) {
            // Bez fronty, tedy hned: systém si aplikaci vyfotí do přepínače, jakmile se oznámení vyřídí.
            center.addObserver(forName: name, object: nil, queue: nil) { [weak self] note in
                nonisolated(unsafe) let object = note.object as? Object
                MainActor.assumeIsolated { if let self, let object { work(self, object) } }
            }
        }
        observe(UIScene.willConnectNotification, UIWindowScene.self) { $0.update($1) }
        observe(UIScene.willDeactivateNotification, UIWindowScene.self) { screen, scene in
            // Dialog Face ID, který vyvolala sama aplikace, scénu taky odsune z popředí.
            if !screen.lock.isVerifying { screen.setAway(true, scene) }
        }
        observe(UIScene.didEnterBackgroundNotification, UIWindowScene.self) { $0.setAway(true, $1) }
        observe(UIScene.didActivateNotification, UIWindowScene.self) { screen, scene in
            screen.setAway(false, scene)
            screen.offerUnlock()
        }
        observe(UIScene.didDisconnectNotification, UIWindowScene.self) { $0.covers[ObjectIdentifier($1)] = nil }
        observe(UIApplication.didEnterBackgroundNotification, UIApplication.self) { screen, _ in screen.lock.setPresent(false) }
        observe(UIApplication.willEnterForegroundNotification, UIApplication.self) { screen, _ in screen.lock.setPresent(true) }
        observe(UIWindow.didBecomeVisibleNotification, UIWindow.self) { $0.appeared($1) }
        observe(UIWindow.didBecomeKeyNotification, UIWindow.self) { $0.becameKey($1) }
        // Klávesnice systému není v žádném okně aplikace, takže psaní do polí se pozná jen podle nich.
        observe(UITextField.textDidChangeNotification, UITextField.self) { screen, _ in screen.lock.noteUse() }
        observe(UITextView.textDidChangeNotification, UITextView.self) { screen, _ in screen.lock.noteUse() }
        LocalInput.happened = { lock.noteUse() }
        watch.update()
    }

    /// Srovná obrazovky se stavem zámku. Volá se hned po jeho změně.
    func update() {
        watch.update()
        for scene in UIApplication.shared.connectedScenes { if let scene = scene as? UIWindowScene { update(scene) } }
        offerUnlock()
    }

    /// Kdo se do zamčené aplikace vrátil, nemusí na nic klepat. Dialog jde ukázat, až když je aplikace v popředí.
    private func offerUnlock() {
        guard lock.isLocked, lock.asksToUnlock, UIApplication.shared.connectedScenes.contains(where: { $0.activationState == .foregroundActive }) else { return }
        Task { await lock.unlock() }
    }

    private func setAway(_ isAway: Bool, _ scene: UIWindowScene) {
        if isAway, covers[ObjectIdentifier(scene)] == nil { covers[ObjectIdentifier(scene)] = makeCover(scene) }
        covers[ObjectIdentifier(scene)]?.isAway = isAway
        update(scene)
    }

    private func update(_ scene: UIWindowScene) {
        let id = ObjectIdentifier(scene)
        if lock.isLocked, covers[id] == nil { covers[id] = makeCover(scene) }
        guard let cover = covers[id] else { return }
        let isNeeded = lock.isLocked || cover.isAway
        if cover.window.isHidden == isNeeded { cover.window.isHidden = !isNeeded }
        for window in scene.windows where window !== cover.window { window.accessibilityElementsHidden = lock.isLocked }
        if isNeeded {
            // Klávesy dostává klíčové okno, i ty z připojené klávesnice. Klávesnici systému zakrýt nejde a v nápovědě by ukazovala,
            // co uživatel píše; takhle zmizí a po návratu se vrátí.
            if !cover.window.isKeyWindow { cover.window.makeKey() }
        } else if cover.window.isKeyWindow {
            scene.windows.first { $0 !== cover.window && !$0.isHidden && $0.windowLevel == .normal }?.makeKey()
        }
    }

    private func makeCover(_ scene: UIWindowScene) -> Cover {
        let window = UIWindow(windowScene: scene), host = UIHostingController(rootView: CoverView(lock: lock, isConnected: isConnected))
        window.windowLevel = Self.level
        // Neprůhledné je hned, i kdyby obsah nestihl vykreslit.
        window.backgroundColor = .systemBackground
        window.rootViewController = host
        host.view.accessibilityViewIsModal = true
        return Cover(window: window)
    }

    // MARK: - Okna, která vzniknou až potom

    private func appeared(_ window: UIWindow) {
        guard let scene = window.windowScene, window !== covers[ObjectIdentifier(scene)]?.window else { return }
        if !(window.gestureRecognizers ?? []).contains(where: { $0 is TouchWatch }) { window.addGestureRecognizer(TouchWatch { [lock] in lock.noteUse() }) }
        if lock.isLocked { update(scene) }
    }

    private func becameKey(_ window: UIWindow) {
        guard let scene = window.windowScene, let cover = covers[ObjectIdentifier(scene)]?.window, !cover.isHidden, window !== cover else { return }
        Task { if !cover.isHidden { cover.makeKey() } }
    }
}

private struct CoverView: View {
    let lock: AppLock
    let isConnected: () -> Bool

    var body: some View {
        ZStack {
            Color(uiColor: .systemBackground).ignoresSafeArea()
            if lock.isLocked {
                // S největším písmem se na ležící iPhone nevejde.
                ScrollView { LockView(lock: lock, isConnected: isConnected).frame(maxWidth: .infinity) }.defaultScrollAnchor(.center).scrollBounceBehavior(.basedOnSize)
            } else {
                AppIcon(size: 96)
            }
        }
        .accessibilityIdentifier(lock.isLocked ? "zámek" : "zakrytí")
    }
}

/// Všimne si dotyku kdekoli v okně a nechá ho být.
private final class TouchWatch: UIGestureRecognizer, UIGestureRecognizerDelegate {
    private let touched: () -> Void

    init(_ touched: @escaping () -> Void) {
        self.touched = touched
        super.init(target: nil, action: nil)
        cancelsTouchesInView = false
        delaysTouchesEnded = false
        delegate = self
    }

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent) {
        touched()
        state = .failed
    }

    func gestureRecognizer(_ recognizer: UIGestureRecognizer, shouldRecognizeSimultaneouslyWith other: UIGestureRecognizer) -> Bool { true }
}
