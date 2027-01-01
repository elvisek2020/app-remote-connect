#if os(iOS)
import RemoteDesktopCore
import RemoteDesktopInteraction
import RemoteKit
import SwiftUI
import UIKit

public struct TouchSurface: UIViewRepresentable {
    let session: SessionModel
    let isLive: Bool
    @Binding var isKeyboardShown: Bool
    /// Část obrazovky, kterou nezakrývají lišty ani klávesnice, v souřadnicích okna.
    let visibleArea: CGRect

    public init(session: SessionModel, isLive: Bool, isKeyboardShown: Binding<Bool>, visibleArea: CGRect) {
        self.session = session
        self.isLive = isLive
        _isKeyboardShown = isKeyboardShown
        self.visibleArea = visibleArea
    }

    public func makeUIView(context: Context) -> TouchSurfaceView {
        let view = TouchSurfaceView(session: session)
        view.onKeyboardDismissed = { isKeyboardShown = false }
        return view
    }

    public func updateUIView(_ view: TouchSurfaceView, context: Context) {
        view.visibleArea = visibleArea
        view.update(isLive: isLive, showsKeyboard: isKeyboardShown)
    }

    public static func dismantleUIView(_ view: TouchSurfaceView, coordinator: ()) { view.detach() }
}

/// Obraz vzdáleného Macu a dotyky, myš, trackpad i klávesnice, které do něj míří.
public final class TouchSurfaceView: UIView, UIPointerInteractionDelegate, UIGestureRecognizerDelegate {
    private let session: SessionModel
    private let textInput = SoftwareKeyboardView()
    private var displayLink: CADisplayLink?
    private var touchIDs: [ObjectIdentifier: Int] = [:]
    private var pointerTouch: UITouch?
    private lazy var pointerInteraction = UIPointerInteraction(delegate: self)
    private var isLive = false
    private var showsKeyboard = false
    private let haptics = UIImpactFeedbackGenerator(style: .light)

    var onKeyboardDismissed: (() -> Void)?
    var visibleArea = CGRect.zero { didSet { if visibleArea != oldValue { updateGeometry() } } }

    init(session: SessionModel) {
        self.session = session
        super.init(frame: .zero)
        isMultipleTouchEnabled = true
        isAccessibilityElement = true
        accessibilityLabel = "Obrazovka vzdáleného počítače"
        accessibilityTraits = .allowsDirectInteraction
        layer.addSublayer(session.renderer.layer)

        textInput.owner = self
        addSubview(textInput)
        addInteraction(pointerInteraction)
        addGestureRecognizer(UIHoverGestureRecognizer(target: self, action: #selector(hover)))
        let scroll = UIPanGestureRecognizer(target: self, action: #selector(scroll))
        scroll.allowedScrollTypesMask = .all
        scroll.allowedTouchTypes = []
        scroll.delegate = self
        addGestureRecognizer(scroll)

        session.onFeedback = { [weak self] _ in self?.haptics.impactOccurred() }
        let link = CADisplayLink(target: DisplayLinkTarget(self), selector: #selector(DisplayLinkTarget.tick))
        link.isPaused = true
        link.add(to: .main, forMode: .common)
        displayLink = link

        let center = NotificationCenter.default
        center.addObserver(self, selector: #selector(sceneDidEnterBackground(_:)), name: UIScene.didEnterBackgroundNotification, object: nil)
        center.addObserver(self, selector: #selector(sceneWillEnterForeground(_:)), name: UIScene.willEnterForegroundNotification, object: nil)
        center.addObserver(self, selector: #selector(sceneDidActivate(_:)), name: UIScene.didActivateNotification, object: nil)
        center.addObserver(self, selector: #selector(sceneWillDeactivate(_:)), name: UIScene.willDeactivateNotification, object: nil)
    }

    @available(*, unavailable) required init?(coder: NSCoder) { fatalError("nepoužívá se") }

    func detach() {
        displayLink?.invalidate()
        displayLink = nil
        session.onFeedback = nil
        NotificationCenter.default.removeObserver(self)
        session.setActive(false)
    }

    /// Okno na pozadí může systém uvolnit a po návratu postavit znovu. Přechod do popředí pak proběhl dřív, než nová plocha
    /// vznikla, a relace by zůstala uspaná.
    public override func didMoveToWindow() {
        super.didMoveToWindow()
        // Až po dokončení aktualizace SwiftUI, jinak by měnila stav uprostřed ní.
        Task { [weak self] in
            guard let self, let state = self.window?.windowScene?.activationState, state == .foregroundActive || state == .foregroundInactive else { return }
            self.session.enterForeground()
        }
    }

    // MARK: Rozměry

    public override func layoutSubviews() {
        super.layoutSubviews()
        updateGeometry()
    }

    public override func safeAreaInsetsDidChange() {
        super.safeAreaInsetsDidChange()
        updateGeometry()
    }

    private func updateGeometry() {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        session.renderer.layer.frame = bounds
        CATransaction.commit()
        guard !bounds.isEmpty else { return }
        let safe = window?.safeAreaInsets ?? safeAreaInsets
        var obstruction = ViewInsets.zero
        if showsKeyboard, !visibleArea.isEmpty {
            // Obraz se kvůli klávesnici posune, vzdálené rozlišení se nemění.
            let bottom = convert(CGPoint(x: 0, y: visibleArea.maxY), from: nil).y
            obstruction.bottom = max(0, bounds.maxY - bottom)
        }
        session.setView(
            size: ViewSize(width: bounds.width, height: bounds.height),
            scale: traitCollection.displayScale,
            safeArea: ViewInsets(top: safe.top, left: safe.left, bottom: safe.bottom, right: safe.right),
            obstruction: obstruction
        )
    }

    // MARK: Fokus

    public override var canBecomeFirstResponder: Bool { true }

    func update(isLive: Bool, showsKeyboard: Bool) {
        let changed = isLive != self.isLive || showsKeyboard != self.showsKeyboard
        self.isLive = isLive
        self.showsKeyboard = showsKeyboard
        guard changed else { return }
        pointerInteraction.invalidate()
        if isLive { session.setActive(true) }
        // Až po dokončení aktualizace SwiftUI, jinak by změna fokusu měnila stav uprostřed ní.
        Task { [weak self] in
            guard let self, self.window != nil else { return }
            if isLive, showsKeyboard {
                self.textInput.becomeFirstResponder()
            } else if isLive {
                self.becomeFirstResponder()
            } else {
                _ = self.textInput.resignFirstResponder()
                _ = self.resignFirstResponder()
            }
            self.updateGeometry()
        }
    }

    fileprivate func softwareKeyboardDismissed() {
        if showsKeyboard { onKeyboardDismissed?() }
    }

    /// Na iPadu může mít aplikace víc oken a každé má vlastní scénu. Odložené okno nesmí uspat relace v ostatních.
    private func isOwnScene(_ notification: Notification) -> Bool { notification.object as? UIScene === window?.windowScene && window != nil }

    @objc private func sceneDidEnterBackground(_ notification: Notification) {
        guard isOwnScene(notification) else { return }
        // Kreslení se zastaví hned tady; na rozloučení se serverem si aplikace vyžádá chvíli navíc.
        var identifier = UIBackgroundTaskIdentifier.invalid
        let end = {
            guard identifier != .invalid else { return }
            UIApplication.shared.endBackgroundTask(identifier)
            identifier = .invalid
        }
        identifier = UIApplication.shared.beginBackgroundTask { end() }
        let suspension = session.enterBackground()
        Task {
            await suspension.value
            end()
        }
    }

    @objc private func sceneWillEnterForeground(_ notification: Notification) { if isOwnScene(notification) { session.enterForeground() } }
    @objc private func sceneDidActivate(_ notification: Notification) { if isLive, isOwnScene(notification) { session.setActive(true) } }
    @objc private func sceneWillDeactivate(_ notification: Notification) { if isOwnScene(notification) { session.setActive(false) } }

    // MARK: Dotyky

    public override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent?) { handle(touches, event, .began) }
    public override func touchesMoved(_ touches: Set<UITouch>, with event: UIEvent?) { handle(touches, event, .moved) }
    public override func touchesEnded(_ touches: Set<UITouch>, with event: UIEvent?) { handle(touches, event, .ended) }
    public override func touchesCancelled(_ touches: Set<UITouch>, with event: UIEvent?) { handle(touches, event, .cancelled) }

    private func handle(_ touches: Set<UITouch>, _ event: UIEvent?, _ phase: TouchSample.Phase) {
        var samples: [TouchSample] = []
        for touch in touches {
            if touch.type == .indirectPointer || touch.type == .pencil {
                handlePointer(touch, event, phase)
                continue
            }
            let key = ObjectIdentifier(touch)
            if phase == .began { touchIDs[key] = (0...).first { !touchIDs.values.contains($0) } }
            guard let id = touchIDs[key] else { continue }
            if phase == .ended || phase == .cancelled { touchIDs[key] = nil }
            samples.append(TouchSample(id: id, phase: phase, location: point(touch.location(in: self)), timestamp: touch.timestamp))
        }
        if !samples.isEmpty { session.handleTouches(samples) }
        updateTimer()
    }

    private func handlePointer(_ touch: UITouch, _ event: UIEvent?, _ phase: TouchSample.Phase) {
        let location = point(touch.location(in: self))
        switch phase {
        case .began, .moved:
            guard phase == .began || pointerTouch === touch else { return }
            pointerTouch = touch
            session.setPointerButtons(touch.type == .pencil ? .primary : Self.buttons(event?.buttonMask ?? .primary), at: location)
        case .ended, .cancelled:
            guard pointerTouch === touch else { return }
            pointerTouch = nil
            session.setPointerButtons([], at: location)
        }
    }

    private static func buttons(_ mask: UIEvent.ButtonMask) -> PointerButtons {
        var buttons: PointerButtons = []
        if mask.contains(.primary) { buttons.insert(.primary) }
        if mask.contains(.secondary) { buttons.insert(.secondary) }
        if mask.contains(.button(3)) { buttons.insert(.middle) }
        return buttons
    }

    private func point(_ point: CGPoint) -> ViewPoint { ViewPoint(x: point.x, y: point.y) }

    fileprivate func tick() {
        session.advanceGestures(to: CACurrentMediaTime())
        updateTimer()
    }

    private func updateTimer() { displayLink?.isPaused = session.gestureDeadline == nil }

    // MARK: Myš a trackpad

    @objc private func hover(_ recognizer: UIHoverGestureRecognizer) {
        switch recognizer.state {
        case .began, .changed:
            LocalInput.happened()
            session.movePointer(to: point(recognizer.location(in: self)))
        default: session.pointerExited()
        }
    }

    @objc private func scroll(_ recognizer: UIPanGestureRecognizer) {
        LocalInput.happened()
        let phase: ScrollEvent.Phase = switch recognizer.state {
        case .began: .began
        case .changed: .changed
        case .ended: .ended
        default: .cancelled
        }
        let translation = recognizer.translation(in: self)
        recognizer.setTranslation(.zero, in: self)
        let velocity = recognizer.velocity(in: self)
        session.scroll(
            by: ViewVector(dx: translation.x, dy: translation.y), at: point(recognizer.location(in: self)), phase: phase, isPrecise: true,
            velocity: ViewVector(dx: velocity.x, dy: velocity.y), time: CACurrentMediaTime()
        )
        updateTimer()
    }

    /// Kurzor kreslí jádro podle vzdáleného Macu.
    public func pointerInteraction(_ interaction: UIPointerInteraction, styleFor region: UIPointerRegion) -> UIPointerStyle? {
        isLive ? .hidden() : nil
    }

    // MARK: Hardwarová klávesnice

    public override func pressesBegan(_ presses: Set<UIPress>, with event: UIPressesEvent?) {
        if !press(presses, isDown: true) { super.pressesBegan(presses, with: event) }
    }

    public override func pressesEnded(_ presses: Set<UIPress>, with event: UIPressesEvent?) {
        if !press(presses, isDown: false) { super.pressesEnded(presses, with: event) }
    }

    public override func pressesCancelled(_ presses: Set<UIPress>, with event: UIPressesEvent?) {
        if !press(presses, isDown: false) { super.pressesCancelled(presses, with: event) }
    }

    fileprivate func press(_ presses: Set<UIPress>, isDown: Bool) -> Bool {
        let keys = presses.compactMap(\.key)
        guard isLive, !keys.isEmpty else { return false }
        LocalInput.happened()
        for key in keys {
            // Kódy kláves UIKit jsou přímo kódy USB HID.
            let code = KeyCode(rawValue: UInt16(key.keyCode.rawValue))
            if code.modifier == nil { session.synchronizeModifiers(Self.modifiers(key.modifierFlags), capsLock: key.modifierFlags.contains(.alphaShift)) }
            guard code != .capsLock else { continue }
            if isDown {
                if code.modifier == nil { session.pressMissingModifiers(Self.modifiers(key.modifierFlags)) }
                let language = (textInputMode ?? UITextInputMode.activeInputModes.first)?.primaryLanguage
                if session.profile.kind == .windows, let accent = DeadKey.accent(for: key, language: language) {
                    session.keyDown(code, charactersIgnoringModifiers: accent)
                } else {
                    session.keyDown(code, characters: KeyText.printable(key.characters), charactersIgnoringModifiers: KeyText.printable(key.charactersIgnoringModifiers))
                }
            } else {
                session.keyUp(code)
            }
        }
        return true
    }

    private static func modifiers(_ flags: UIKeyModifierFlags) -> KeyModifiers {
        var modifiers: KeyModifiers = []
        if flags.contains(.shift) { modifiers.formUnion(.shift) }
        if flags.contains(.control) { modifiers.formUnion(.control) }
        if flags.contains(.alternate) { modifiers.formUnion(.option) }
        if flags.contains(.command) { modifiers.formUnion(.command) }
        return modifiers
    }

    // MARK: Softwarová klávesnice

    fileprivate func insert(_ text: String) {
        LocalInput.happened()
        session.insertText(text)
    }

    fileprivate func deleteBackward() {
        LocalInput.happened()
        session.deleteBackward()
    }
}

/// Drží softwarovou klávesnici otevřenou a předává, co se na ní napíše.
private final class SoftwareKeyboardView: UIView, UIKeyInput {
    weak var owner: TouchSurfaceView?

    var autocorrectionType = UITextAutocorrectionType.no
    var autocapitalizationType = UITextAutocapitalizationType.none
    var spellCheckingType = UITextSpellCheckingType.no
    var smartQuotesType = UITextSmartQuotesType.no
    var smartDashesType = UITextSmartDashesType.no
    var smartInsertDeleteType = UITextSmartInsertDeleteType.no
    var inlinePredictionType = UITextInlinePredictionType.no
    var keyboardAppearance = UIKeyboardAppearance.dark

    override var canBecomeFirstResponder: Bool { true }
    /// Vždy pravda, jinak klávesnice nepošle mazání.
    var hasText: Bool { true }
    func insertText(_ text: String) { owner?.insert(text) }
    func deleteBackward() { owner?.deleteBackward() }

    override func resignFirstResponder() -> Bool {
        let resigned = super.resignFirstResponder()
        if resigned { owner?.softwareKeyboardDismissed() }
        return resigned
    }

    override func pressesBegan(_ presses: Set<UIPress>, with event: UIPressesEvent?) {
        if owner?.press(presses, isDown: true) != true { super.pressesBegan(presses, with: event) }
    }

    override func pressesEnded(_ presses: Set<UIPress>, with event: UIPressesEvent?) {
        if owner?.press(presses, isDown: false) != true { super.pressesEnded(presses, with: event) }
    }

    override func pressesCancelled(_ presses: Set<UIPress>, with event: UIPressesEvent?) {
        if owner?.press(presses, isDown: false) != true { super.pressesCancelled(presses, with: event) }
    }
}

/// `CADisplayLink` svůj cíl drží; přes prostředníka se plocha může uvolnit.
private final class DisplayLinkTarget {
    weak var view: TouchSurfaceView?
    init(_ view: TouchSurfaceView) { self.view = view }
    @objc func tick() { view?.tick() }
}
#endif
