#if os(macOS)
import AppKit
import RemoteDesktopCore
import RemoteDesktopInteraction
import RemoteKit
import SwiftUI

public struct MacSurface: NSViewRepresentable {
    let session: SessionModel
    let isQuiet: Bool

    /// - Parameter isQuiet: O klávesy nikdo nežádal, plocha je nevezme tomu, kdo zrovna píše nebo vybírá jinde v okně.
    public init(session: SessionModel, isQuiet: Bool = false) { (self.session, self.isQuiet) = (session, isQuiet) }

    /// Plocha, kterou už relace má, jinak nová.
    static func view(of session: SessionModel) -> MacSurfaceView {
        if let view = session.surface as? MacSurfaceView { return view }
        let view = MacSurfaceView(session: session)
        session.surface = view
        return view
    }

    public func makeNSView(context: Context) -> SurfaceContainer { SurfaceContainer(Self.view(of: session), isQuiet: isQuiet) }
    public func updateNSView(_ container: SurfaceContainer, context: Context) {
        // Čtením stavu se SwiftUI přihlásí k jeho změnám.
        let isLive = session.phase == .connected
        (container.surface as? MacSurfaceView)?.isLive = isLive
    }
    public static func dismantleNSView(_ container: SurfaceContainer, coordinator: ()) { container.leave() }
}

/// Obraz vzdáleného Macu a veškerý vstup, který do něj míří. Patří relaci a mezi okny a záložkami se jen stěhuje.
public final class MacSurfaceView: NSView {
    /// Slabě, relace drží zobrazení.
    private weak var session: SessionModel?
    private var keyMonitor: Any?
    private var observers: [any NSObjectProtocol] = []
    private var buttons: PointerButtons = []
    private var tracking: NSTrackingArea?

    var isLive = false {
        didSet {
            guard isLive != oldValue else { return }
            window?.invalidateCursorRects(for: self)
            if isLive { window?.offerFocus(self) } else { buttons = [] }
        }
    }

    private static let hiddenCursor = NSCursor(image: NSImage(size: NSSize(width: 1, height: 1)), hotSpot: .zero)

    init(session: SessionModel) {
        self.session = session
        super.init(frame: .zero)
        session.repeatsHeldKeys = false
        session.systemProvidesMomentum = true
        wantsLayer = true
        layer?.addSublayer(session.renderer.layer)
    }

    @available(*, unavailable) required init?(coder: NSCoder) { fatalError("nepoužívá se") }

    public override var isFlipped: Bool { true }
    public override var acceptsFirstResponder: Bool { true }
    /// První kliknutí do neaktivního okna ho jen aktivuje.
    public override func acceptsFirstMouse(for event: NSEvent?) -> Bool { false }
    /// Klávesy přešly jinam v témže okně, třeba do hledání. Uvolnění toho, co uživatel drží, už sem nepřijde.
    public override func resignFirstResponder() -> Bool {
        guard super.resignFirstResponder() else { return false }
        buttons = []
        session?.releaseInput()
        return true
    }

    // MARK: Okno a rozměry

    public override func viewWillMove(toWindow newWindow: NSWindow?) {
        super.viewWillMove(toWindow: newWindow)
        guard newWindow !== window else { return }
        stopObserving()
        buttons = []
        // Ještě než je vidět jinde: co uživatel drží, už sem uvolnění nepošle.
        if window != nil { session?.setShown(false) }
    }

    public override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        guard let window else { return }
        session?.setShown(true)
        // Stěhování uvnitř jednoho okna se předem hlásit nemusí.
        stopObserving()
        let center = NotificationCenter.default
        for (name, active) in [(NSWindow.didBecomeKeyNotification, true), (NSWindow.didResignKeyNotification, false)] {
            observers.append(center.addObserver(forName: name, object: window, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { self?.windowFocusChanged(active) }
            })
        }
        // Monitor vidí klávesy dřív než nabídky, takže Cmd+W zavře okno na vzdáleném Macu, a jako
        // jediný dostane uvolnění klávesy, když je stisknutý Cmd.
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .keyUp, .flagsChanged]) { [weak self] event in
            // Monitor volá AppKit vždy na hlavním vlákně.
            nonisolated(unsafe) let event = event
            let isHandled = MainActor.assumeIsolated { self?.handleKey(event) ?? false }
            return isHandled ? nil : event
        }
        session?.setActive(window.isKeyWindow)
        updateGeometry()
    }

    private func stopObserving() {
        for observer in observers { NotificationCenter.default.removeObserver(observer) }
        observers = []
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        keyMonitor = nil
    }

    private func windowFocusChanged(_ active: Bool) {
        if !active { buttons = [] }
        session?.setActive(active)
    }

    public override func layout() {
        super.layout()
        updateGeometry()
    }

    public override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        updateGeometry()
    }

    private func updateGeometry() {
        // Bez okna a bez rozměru platí, co bylo naposledy.
        guard let session, window != nil, !bounds.isEmpty else { return }
        session.renderer.layer.frame = bounds
        session.setView(size: ViewSize(width: bounds.width, height: bounds.height), scale: Double(window?.backingScaleFactor ?? 2))
    }

    // MARK: Myš

    public override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let tracking { removeTrackingArea(tracking) }
        let area = NSTrackingArea(rect: .zero, options: [.mouseMoved, .mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect], owner: self)
        addTrackingArea(area)
        tracking = area
    }

    /// Kurzor kreslí jádro podle vzdáleného Macu, místní by byl vidět dvakrát.
    public override func resetCursorRects() {
        if isLive { addCursorRect(bounds, cursor: Self.hiddenCursor) }
    }

    private func location(_ event: NSEvent) -> ViewPoint {
        let point = convert(event.locationInWindow, from: nil)
        return ViewPoint(x: point.x, y: point.y)
    }

    private func press(_ button: PointerButtons, _ event: NSEvent) {
        window?.makeFirstResponder(self)
        buttons.insert(button)
        synchronizeModifiers(event)
        session?.pressMissingModifiers(Self.modifiers(event.modifierFlags))
        session?.setPointerButtons(buttons, at: location(event))
    }

    private func release(_ button: PointerButtons, _ event: NSEvent) {
        guard buttons.contains(button) else { return }
        buttons.remove(button)
        session?.setPointerButtons(buttons, at: location(event))
    }

    private static func button(_ event: NSEvent) -> PointerButtons {
        switch event.buttonNumber {
        case 0: .primary
        case 1: .secondary
        case 3: .back
        case 4: .forward
        default: .middle
        }
    }

    public override func mouseMoved(with event: NSEvent) { session?.movePointer(to: location(event)) }
    public override func mouseDragged(with event: NSEvent) { session?.movePointer(to: location(event)) }
    public override func rightMouseDragged(with event: NSEvent) { session?.movePointer(to: location(event)) }
    public override func otherMouseDragged(with event: NSEvent) { session?.movePointer(to: location(event)) }
    public override func mouseExited(with event: NSEvent) { session?.pointerExited() }
    public override func mouseDown(with event: NSEvent) { press(.primary, event) }
    public override func mouseUp(with event: NSEvent) { release(.primary, event) }
    public override func rightMouseDown(with event: NSEvent) { press(.secondary, event) }
    public override func rightMouseUp(with event: NSEvent) { release(.secondary, event) }
    public override func otherMouseDown(with event: NSEvent) { press(Self.button(event), event) }
    public override func otherMouseUp(with event: NSEvent) { release(Self.button(event), event) }

    public override func scrollWheel(with event: NSEvent) {
        let delta = ViewVector(dx: event.scrollingDeltaX, dy: event.scrollingDeltaY)
        // Dojezd posílá systém jako samostatnou řadu událostí; vzdálený Mac ji dostane jako další gesto.
        let phase = event.phase.isEmpty ? event.momentumPhase : event.phase
        guard phase != .mayBegin else { return }
        session?.scroll(by: delta, at: location(event), phase: Self.scrollPhase(phase), isPrecise: event.hasPreciseScrollingDeltas, time: event.timestamp)
    }

    private static func scrollPhase(_ phase: NSEvent.Phase) -> ScrollEvent.Phase {
        if phase.contains(.began) { return .began }
        if phase.contains(.ended) { return .ended }
        if phase.contains(.cancelled) { return .cancelled }
        return phase.isEmpty ? .none : .changed
    }

    public override func magnify(with event: NSEvent) {
        session?.magnify(by: 1 + event.magnification, at: location(event), isFinished: !event.phase.isDisjoint(with: [.ended, .cancelled]))
    }

    // MARK: Klávesnice

    func handleKey(_ event: NSEvent) -> Bool {
        guard let window, event.window === window, window.isKeyWindow, window.firstResponder === self else { return false }
        // Kdo píše, výpadku si hned nevšimne: Cmd+W by místo okna na vzdáleném Macu zavřelo relaci, která se právě obnovuje.
        if case .reconnecting = session?.phase { return true }
        guard isLive else { return false }
        synchronizeModifiers(event)
        guard let key = MacKeyCodes.key(for: event.keyCode) else { return true }
        switch event.type {
        case .flagsChanged:
            guard let isDown = Self.isDown(key, event.modifierFlags) else { return true }
            if isDown { session?.keyDown(key) } else { session?.keyUp(key) }
        case .keyDown:
            session?.pressMissingModifiers(Self.modifiers(event.modifierFlags))
            // Mac si mrtvou klávesu složí sám podle pozice, Windows potřebují vědět, co znamená.
            let accent = session?.profile.kind == .windows ? DeadKey.accent(for: event) : nil
            session?.keyDown(
                key, characters: KeyText.printable(event.characters),
                charactersIgnoringModifiers: accent ?? KeyText.printable(event.charactersIgnoringModifiers), isRepeat: event.isARepeat
            )
        default:
            session?.keyUp(key)
        }
        return true
    }

    private func synchronizeModifiers(_ event: NSEvent) {
        session?.synchronizeModifiers(Self.modifiers(event.modifierFlags), capsLock: event.modifierFlags.contains(.capsLock))
    }

    private static func modifiers(_ flags: NSEvent.ModifierFlags) -> KeyModifiers {
        var modifiers: KeyModifiers = []
        if flags.contains(.shift) { modifiers.formUnion(.shift) }
        if flags.contains(.control) { modifiers.formUnion(.control) }
        if flags.contains(.option) { modifiers.formUnion(.option) }
        if flags.contains(.command) { modifiers.formUnion(.command) }
        return modifiers
    }

    /// Jestli je tahle strana modifikátoru stisknutá, podle bitů z IOLLEvent.h.
    private static func isDown(_ key: KeyCode, _ flags: NSEvent.ModifierFlags) -> Bool? {
        let bit: UInt? = switch key {
        case .leftControl: 0x1
        case .leftShift: 0x2
        case .rightShift: 0x4
        case .leftCommand: 0x8
        case .rightCommand: 0x10
        case .leftOption: 0x20
        case .rightOption: 0x40
        case .rightControl: 0x2000
        default: nil
        }
        return bit.map { flags.rawValue & $0 != 0 }
    }
}
#endif
