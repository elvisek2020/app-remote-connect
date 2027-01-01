import AppKit
import CoreGraphics
import RemoteKit
import SwiftUI

/// Co zámek znamená pro okna na Macu: všechna zprůhlední a místo nich je jedno zamčené. Platí to i pro dialogy, nabídky k oknům
/// a okna, která se otevřou až potom. Zavírat ani schovávat se nesmí, zavřené okno ukončí svou relaci. Ta pod zámkem běží dál.
final class LockScreen {
    private let lock: AppLock
    private let isConnected: () -> Bool
    /// Otevře okno se seznamem. Umí to jen SwiftUI, takže to dosadí až jeho scéna.
    var openLibrary: () -> Void = {}
    private let watch: LockWatch
    private var concealed: [ConcealedWindow] = []
    private var panel: LockPanel?
    /// Okno, do kterého uživatel naposledy psal. Po odemčení se do něj vrátí.
    private weak var lastKey: NSWindow?
    private weak var openMenu: NSMenu?
    private var runLoopObserver: CFRunLoopObserver?
    private var eventMonitor: Any?
    private var hasLaunched = false
    private var isScreenLocked = false

    init(_ lock: AppLock, isConnected: @escaping () -> Bool) {
        (self.lock, self.isConnected) = (lock, isConnected)
        watch = LockWatch(lock) { .seconds(CGEventSource.secondsSinceLastEventType(.hidSystemState, eventType: Self.anyInput)) }
        let center = NotificationCenter.default, system = DistributedNotificationCenter.default(), workspace = NSWorkspace.shared.notificationCenter
        observe(center, NSApplication.willFinishLaunchingNotification) { $0.update() }
        observe(center, NSApplication.didFinishLaunchingNotification) { screen in
            // Až systém otevře okno aplikace. S jiným oknem na obrazovce by ho neotevřel.
            Task {
                screen.hasLaunched = true
                screen.update()
            }
        }
        observe(center, NSApplication.didBecomeActiveNotification) { $0.updatePresence() }
        observe(center, NSApplication.didResignActiveNotification) { $0.updatePresence() }
        // Po zamčení Macu a přepnutí uživatele může aplikace zůstat v popředí.
        observe(system, .init("com.apple.screenIsLocked")) { $0.setScreenLocked(true) }
        observe(system, .init("com.apple.screenIsUnlocked")) { $0.setScreenLocked(false) }
        observe(workspace, NSWorkspace.sessionDidResignActiveNotification) { $0.setScreenLocked(true) }
        observe(workspace, NSWorkspace.sessionDidBecomeActiveNotification) { $0.setScreenLocked(false) }
        center.addObserver(forName: NSWindow.didBecomeKeyNotification, object: nil, queue: nil) { [weak self] note in
            let window = note.object as? NSWindow
            MainActor.assumeIsolated { self?.becameKey(window) }
        }
        center.addObserver(forName: NSMenu.didBeginTrackingNotification, object: nil, queue: nil) { [weak self] note in
            nonisolated(unsafe) let menu = note.object as? NSMenu
            MainActor.assumeIsolated { self?.openMenu = menu }
        }
        watch.update()
    }

    /// Libovolný vstup. CoreGraphics pro něj konstantu ve Swiftu nemá.
    private static let anyInput = CGEventType(rawValue: ~0)!

    private func observe(_ center: NotificationCenter, _ name: Notification.Name, _ work: @escaping @MainActor (LockScreen) -> Void) {
        // Bez fronty: pod modálním oknem otevřeným z úlohy by hlavní fronta stála.
        center.addObserver(forName: name, object: nil, queue: nil) { [weak self] _ in
            MainActor.assumeIsolated { if let self { work(self) } }
        }
    }

    // MARK: - Přítomnost

    private func setScreenLocked(_ isLocked: Bool) {
        isScreenLocked = isLocked
        updatePresence()
    }

    private func updatePresence() {
        lock.setPresent(NSApp.isActive && !isScreenLocked)
        guard lock.isLocked else { return }
        if NSApp.isActive { panel?.makeKeyAndOrderFront(nil) }
        offerUnlock()
    }

    /// Kdo se do zamčené aplikace vrátil, nemusí na nic klikat.
    private func offerUnlock() {
        if lock.isLocked, lock.asksToUnlock, hasLaunched, NSApp.isActive, !isScreenLocked { Task { await lock.unlock() } }
    }

    // MARK: - Okna

    /// Srovná okna se stavem zámku. Volá se hned po jeho změně.
    func update() {
        watch.update()
        if lock.isLocked { cover() } else { uncover() }
    }

    private func cover() {
        if runLoopObserver == nil {
            lastKey = NSApp.keyWindow
            openMenu?.cancelTracking()
            // Modální hlášení drží hlavní frontu, takže by se pod ním nedalo ani odemknout. Kdo ho ukázal, ukáže ho po odemčení znovu.
            if NSApp.modalWindow != nil { NSApp.abortModal() }
            // Běží v každé otočce smyčky ještě před překreslením, takže ani nové okno nestihne nic ukázat.
            let observer = CFRunLoopObserverCreateWithHandler(nil, CFRunLoopActivity.beforeWaiting.rawValue, true, 0) { [weak self] _, _ in
                MainActor.assumeIsolated { self?.conceal() }
            }
            CFRunLoopAddObserver(CFRunLoopGetMain(), observer, .commonModes)
            runLoopObserver = observer
            eventMonitor = NSEvent.addLocalMonitorForEvents(matching: .any) { [weak self] event in
                nonisolated(unsafe) let event = event
                return MainActor.assumeIsolated { self?.allows(event) ?? true } ? event : nil
            }
        }
        conceal()
        // Dřív okna ještě nejsou a systém by po zamčeném otevřel další.
        guard hasLaunched, panel == nil else { return }
        let panel = LockPanel(contentViewController: NSHostingController(rootView: LockView(lock: lock, isConnected: isConnected, quit: { [weak self] in self?.quit() })))
        panel.place(over: lastKey ?? concealed.lazy.compactMap(\.window).first { $0.isVisible && !$0.isMiniaturized })
        self.panel = panel
        // V cizí aplikaci se nesmí vnutit dopředu.
        if NSApp.isActive { panel.makeKeyAndOrderFront(nil) } else { panel.orderFront(nil) }
        offerUnlock()
    }

    private func uncover() {
        guard let observer = runLoopObserver else { return }
        CFRunLoopRemoveObserver(CFRunLoopGetMain(), observer, .commonModes)
        runLoopObserver = nil
        if let eventMonitor { NSEvent.removeMonitor(eventMonitor) }
        eventMonitor = nil
        for window in concealed { window.restore() }
        concealed = []
        let covering = panel
        panel = nil
        if hasOwnWindow {
            covering?.orderOut(nil)
            if NSApp.isActive, let window = lastKey ?? NSApp.orderedWindows.first, window.isVisible { window.makeKeyAndOrderFront(nil) }
        } else {
            // Zamčené okno nesmí zmizet jako poslední, systém by aplikaci mohl ukončit. Komu nabídka v liště mezitím nic neotevře,
            // tomu patří seznam.
            Task {
                try? await Task.sleep(for: .milliseconds(300))
                if !hasOwnWindow { openLibrary() }
                covering?.orderOut(nil)
            }
        }
        lastKey = nil
    }

    private var hasOwnWindow: Bool { NSApp.windows.contains { ($0.isVisible || $0.isMiniaturized) && !($0 is LockPanel) && !Self.belongsToMenuBar($0) } }

    private func conceal() {
        concealed.removeAll { $0.window == nil }
        for window in NSApp.windows where window !== panel && !Self.belongsToMenuBar(window) {
            if let known = concealed.first(where: { $0.window === window }) { known.conceal() } else { concealed.append(ConcealedWindow(window)) }
        }
    }

    /// Ikona v liště a rozbalené nabídky. Nabídky u oken se při zamčení zavřely a nové pod zámkem nejde otevřít.
    private static func belongsToMenuBar(_ window: NSWindow) -> Bool { window.level == .statusBar || window.level.rawValue >= NSWindow.Level.popUpMenu.rawValue }

    private func becameKey(_ window: NSWindow?) {
        guard let window, let panel, lock.isLocked, window !== panel, !Self.belongsToMenuBar(window) else { return }
        // Otevřelo se až pod zámkem, třeba ze souboru, takže po odemčení patří dopředu.
        lastKey = window
        Task { if self.panel === panel, NSApp.isActive { panel.makeKeyAndOrderFront(nil) } }
    }

    /// Ze zkratek projde jen ukončení a skrytí aplikace. Událost pro schované okno propadne i tehdy, když na něj zapomene systém.
    private func allows(_ event: NSEvent) -> Bool {
        if let window = event.window, concealed.contains(where: { $0.window === window }) { return [.appKitDefined, .systemDefined, .applicationDefined].contains(event.type) }
        guard event.type == .keyDown, event.modifierFlags.contains(.command) else { return true }
        return ["q", "h"].contains(event.charactersIgnoringModifiers?.lowercased())
    }

    private func quit() {
        // Otevřený dialog by ukončení zablokoval a není na něj vidět.
        for window in NSApp.windows { window.preventsApplicationTerminationWhenModal = false }
        NSApp.terminate(nil)
    }
}

/// Okno schované pod zámkem a co z něj po odemčení vrátit.
private final class ConcealedWindow {
    private(set) weak var window: NSWindow?
    private let isShown: Bool, ignoresMouseEvents: Bool, isExcludedFromWindowsMenu: Bool

    init(_ window: NSWindow) {
        self.window = window
        // Dialog může být uprostřed animace, takže průhlednost nemusí být celé číslo.
        (isShown, ignoresMouseEvents, isExcludedFromWindowsMenu) = (window.alphaValue > 0, window.ignoresMouseEvents, window.isExcludedFromWindowsMenu)
        conceal()
    }

    func conceal() {
        guard let window else { return }
        if window.alphaValue != 0 { window.alphaValue = 0 }
        // Kliknutí patří tomu, co je pod průhledným oknem vidět.
        if !window.ignoresMouseEvents { window.ignoresMouseEvents = true }
        // Názvy oken jsou názvy připojení a nabídka Okno i Dock je vypisují.
        if !window.isExcludedFromWindowsMenu { window.isExcludedFromWindowsMenu = true }
        window.setAccessibilityHidden(true)
        // Okno v Docku má svůj poslední obraz.
        if window.isMiniaturized { window.miniwindowImage = NSApp.applicationIconImage }
    }

    func restore() {
        guard let window else { return }
        if isShown { window.alphaValue = 1 }
        window.ignoresMouseEvents = ignoresMouseEvents
        window.isExcludedFromWindowsMenu = isExcludedFromWindowsMenu
        window.setAccessibilityHidden(false)
        window.miniwindowImage = nil
    }
}

/// Jediné okno zamčené aplikace.
final class LockPanel: NSPanel {
    convenience init(contentViewController: NSViewController) {
        self.init(contentRect: .zero, styleMask: [.titled, .fullSizeContentView], backing: .buffered, defer: false)
        self.contentViewController = contentViewController
        title = AppInfo.name
        titleVisibility = .hidden
        titlebarAppearsTransparent = true
        isMovableByWindowBackground = true
        isReleasedWhenClosed = false
        hidesOnDeactivate = false
        // Otevřený výběr souboru nebo hlášení by jinak odemčení nepustily.
        worksWhenModal = true
        // Vidět musí být i nad relací přes celou obrazovku.
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        setContentSize(contentViewController.view.fittingSize)
    }

    override var canBecomeKey: Bool { true }

    /// Na místo okna, které zakrývá.
    func place(over window: NSWindow?) {
        center()
        guard let area = window?.frame, NSScreen.screens.contains(where: { $0.visibleFrame.contains(NSPoint(x: area.midX, y: area.midY)) }) else { return }
        setFrameOrigin(NSPoint(x: area.midX - frame.width / 2, y: area.midY - frame.height / 2))
    }
}
