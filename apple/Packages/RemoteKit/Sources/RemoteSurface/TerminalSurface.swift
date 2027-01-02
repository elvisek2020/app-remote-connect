import Observation
import RemoteDesktopInteraction
import RemoteKit
import SwiftTerm
import SwiftUI

/// Terminál jedné relace SSH.
public struct TerminalSurface {
    let session: TerminalModel
    let fontSize: Double
    /// Program na serveru chce něco dát do zdejší schránky (OSC 52). Číst ji nesmí.
    let copy: (String) -> Void
    #if os(iOS)
    var keyboard: TerminalKeyboard?
    #else
    private var isQuiet = false
    #endif

    public init(session: TerminalModel, fontSize: Double, copy: @escaping (String) -> Void) {
        self.session = session
        self.fontSize = fontSize
        self.copy = copy
    }

    #if os(macOS)
    /// - Parameter isQuiet: Totéž co u `MacSurface`.
    public init(session: TerminalModel, fontSize: Double, isQuiet: Bool, copy: @escaping (String) -> Void) {
        self.init(session: session, fontSize: fontSize, copy: copy)
        self.isQuiet = isQuiet
    }
    #endif

    #if os(iOS)
    public init(session: TerminalModel, fontSize: Double, keyboard: TerminalKeyboard, copy: @escaping (String) -> Void) {
        self.init(session: session, fontSize: fontSize, copy: copy)
        self.keyboard = keyboard
    }
    #endif

    #if os(iOS)
    public func makeCoordinator() -> TerminalCoordinator { TerminalCoordinator(session: session, copy: copy) }
    #endif

    private func make(_ coordinator: TerminalCoordinator) -> TerminalView {
        let frame = CGRect(x: 0, y: 0, width: 640, height: 400)
        #if os(macOS)
        let view = TerminalView(frame: frame)
        #else
        let view = KeyboardTerminalView(frame: frame)
        #endif
        view.terminalDelegate = coordinator
        view.nativeBackgroundColor = .black
        view.nativeForegroundColor = .init(white: 0.9, alpha: 1)
        // Option skládá znaky podle klávesnice (na české Option+2 = @); se šipkami a mazáním zůstává Meta.
        view.optionAsMetaKey = false
        #if os(macOS)
        view.optionAsMetaKeyForFunctionalKeys = true
        #else
        view.keyboardAppearance = .dark
        // Lišta SwiftTermu leží přes poslední řádky textu. Klávesy má na starosti obrazovka kolem.
        view.inputAccessoryView = nil
        keyboard?.attach(view)
        view.onForeground = { [weak session] in session?.enterForeground() }
        #endif
        update(view, coordinator)
        session.attach { [weak view] data in view?.feed(byteArray: ArraySlice(data)) }
        return view
    }

    private func update(_ view: TerminalView, _ coordinator: TerminalCoordinator) {
        if view.font.pointSize != fontSize { view.font = .monospacedSystemFont(ofSize: fontSize, weight: .regular) }
        if session.isInputBlocked { return leaveKeyboard(view, coordinator) }
        // Čtením stavu se SwiftUI přihlásí k jeho změnám. Klávesnici si terminál vezme jednou po
        // připojení; kdo ji pak schová, tomu ji další překreslení nevrátí.
        switch session.phase {
        case .connected:
            guard coordinator.wantsFocus else { return }
            Task { [weak view, weak coordinator] in
                guard let view, let coordinator, coordinator.wantsFocus, let window = view.window else { return }
                #if os(macOS)
                // Kdo mezitím začal psát jinam, tomu terminál klávesy nevezme ani později.
                window.offerFocus(view)
                coordinator.wantsFocus = false
                #else
                if window.isKeyWindow, view.isFirstResponder || view.becomeFirstResponder() { coordinator.wantsFocus = false }
                #endif
            }
        case .idle, .ended, .failed:
            coordinator.wantsFocus = true
            #if os(iOS)
            // Klávesnice by na ležícím iPhonu zakryla tlačítka se stavem relace.
            Task { [weak view] in if let view, view.isFirstResponder { _ = view.resignFirstResponder() } }
            #endif
        default: break
        }
    }

    /// Zamčené aplikaci terminál klávesnici pustí. Kdo do něj psal, tomu se po odemčení vrátí.
    private func leaveKeyboard(_ view: TerminalView, _ coordinator: TerminalCoordinator) {
        Task { [weak view, weak coordinator] in
            guard let view, let coordinator else { return }
            #if os(macOS)
            guard let window = view.window, window.firstResponder === view else { return }
            coordinator.wantsFocus = true
            window.makeFirstResponder(nil)
            #else
            guard view.isFirstResponder else { return }
            coordinator.wantsFocus = true
            _ = view.resignFirstResponder()
            #endif
        }
    }
}

#if os(macOS)
extension TerminalSurface: NSViewRepresentable {
    /// Terminál, který už relace má, jinak nový.
    private var retained: RetainedTerminal {
        if let retained = session.surface as? RetainedTerminal { return retained }
        let coordinator = TerminalCoordinator(session: session, copy: copy), retained = RetainedTerminal(make(coordinator), coordinator)
        session.surface = retained
        return retained
    }

    public func makeNSView(context: Context) -> SurfaceContainer {
        let retained = retained
        return SurfaceContainer(retained.view, isQuiet: isQuiet) { [weak session, weak coordinator = retained.coordinator] in
            // Zamčený si je vezme po odemčení.
            guard session?.isInputBlocked == false else {
                coordinator?.wantsFocus = true
                return false
            }
            return true
        }
    }

    public func updateNSView(_ container: SurfaceContainer, context: Context) { update(retained.view, retained.coordinator) }
    public static func dismantleNSView(_ container: SurfaceContainer, coordinator: ()) { container.leave() }
}

/// Terminál i s obsahem. Patří relaci a mezi okny a záložkami se jen stěhuje. Bez okna výstup dál přijímá, ale nekreslí.
private final class RetainedTerminal {
    let view: TerminalView, coordinator: TerminalCoordinator

    init(_ view: TerminalView, _ coordinator: TerminalCoordinator) { (self.view, self.coordinator) = (view, coordinator) }

    isolated deinit { coordinator.detach(view) }
}

extension RemoteConnection {
    /// Dá klávesy ploše nebo terminálu, pokud je zrovna vidět. Zamčená aplikace je nedá nikomu.
    public func takeFocus() {
        let view = (self as? SessionModel)?.surface as? NSView ?? ((self as? TerminalModel)?.surface as? RetainedTerminal)?.view
        if !isInputBlocked, let view { view.window?.makeFirstResponder(view) }
    }
}
#else
extension TerminalSurface: UIViewRepresentable {
    public func makeUIView(context: Context) -> TerminalView { make(context.coordinator) }
    public func updateUIView(_ view: TerminalView, context: Context) { update(view, context.coordinator) }
    public static func dismantleUIView(_ view: TerminalView, coordinator: TerminalCoordinator) { coordinator.detach(view) }
}
#endif

/// Klávesa z lišty nad klávesnicí terminálu.
public enum TerminalKey: Hashable, Sendable {
    case escape, tab, left, up, down, right
    /// F1 až F12.
    case function(Int)
    /// Znak, který se na softwarové klávesnici špatně hledá.
    case text(String)

    /// Šipka s klávesou Control, jak ji posílá xterm.
    var controlSequence: [UInt8]? {
        let letter: Character? = switch self {
        case .up: "A"
        case .down: "B"
        case .right: "C"
        case .left: "D"
        default: nil
        }
        return letter.map { Array("\u{1B}[1;5\($0)".utf8) }
    }
}

#if os(iOS)
/// Softwarová klávesnice terminálu a klávesy, které jí chybí.
@Observable
public final class TerminalKeyboard {
    @ObservationIgnored private weak var view: KeyboardTerminalView?
    /// Píše se do terminálu, ať na obrazovce, nebo na hardwarové klávesnici.
    public private(set) var isActive = false
    private var latch = ModifierLatch()
    /// Dotyk vybírá text, i když si program na serveru řekl o myš.
    public var selectsByTouch = false {
        didSet { view?.allowMouseReporting = !selectsByTouch }
    }

    public init() {}

    public var control: ModifierLatch.State { latch.state(of: .control) }

    func attach(_ view: KeyboardTerminalView) {
        self.view = view
        view.keyboard = self
        view.allowMouseReporting = !selectsByTouch
    }

    public func hide() { _ = view?.resignFirstResponder() }

    public func show() { _ = view?.becomeFirstResponder() }

    public func tapControl() {
        latch.tap(.control)
        view?.controlModifier = latch.isActive(.control)
    }

    /// - Parameter isRepeat: Klávesa je pořád držená, takže Control pro další klávesu platí dál, dokud ji uživatel nepustí
    ///   (`releaseHeldKey`).
    public func tap(_ key: TerminalKey, isRepeat: Bool = false) {
        guard let view else { return }
        // Znak projde stejnou cestou jako z klávesnice, i s Control.
        if case .text(let text) = key { return view.insertText(text) }
        if latch.isActive(.control), let sequence = key.controlSequence {
            view.send(sequence)
        } else {
            switch key {
            case .escape: view.send(EscapeSequences.cmdEsc)
            case .tab: view.send(EscapeSequences.cmdTab)
            case .left: view.sendKeyLeft()
            case .up: view.sendKeyUp()
            case .down: view.sendKeyDown()
            case .right: view.sendKeyRight()
            case .function(let number):
                if EscapeSequences.cmdF.indices.contains(number - 1) { view.send(EscapeSequences.cmdF[number - 1]) }
            case .text: break
            }
        }
        if !isRepeat { controlUsed() }
    }

    public func releaseHeldKey() { controlUsed() }

    /// Terminál po každém použití Control vypne, zamčený se mu proto musí vrátit.
    fileprivate func controlUsed() {
        latch.consumeOneShots()
        view?.controlModifier = latch.isActive(.control)
    }

    fileprivate func focusChanged(_ isFocused: Bool) {
        isActive = isFocused
        if !isFocused {
            latch.releaseAll()
            view?.controlModifier = false
        }
    }
}

/// Terminál, který hlásí, kdy se do něj píše a kdy použil Control z lišty.
final class KeyboardTerminalView: TerminalView {
    fileprivate(set) weak var keyboard: TerminalKeyboard?
    /// Okno terminálu se vrátilo z pozadí.
    fileprivate var onForeground: () -> Void = {}

    override init(frame: CGRect) {
        super.init(frame: frame)
        NotificationCenter.default.addObserver(self, selector: #selector(sceneWillEnterForeground), name: UIScene.willEnterForegroundNotification, object: nil)
        NotificationCenter.default.addObserver(self, selector: #selector(controlWasReset), name: .terminalViewControlModifierReset, object: self)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError() }

    @objc private func controlWasReset() { keyboard?.controlUsed() }

    /// Na iPadu může mít aplikace víc oken, návrat jiného se terminálu netýká.
    @objc private func sceneWillEnterForeground(_ notification: Notification) {
        if let window, notification.object as? UIScene === window.windowScene { onForeground() }
    }

    override func insertText(_ text: String) {
        LocalInput.happened()
        super.insertText(text)
    }

    override func pressesBegan(_ presses: Set<UIPress>, with event: UIPressesEvent?) {
        LocalInput.happened()
        super.pressesBegan(presses, with: event)
    }

    /// SwiftTerm mazání pošle bez Controlu a nechá ho zapnutý. Pro další klávesu by pak platil až u písmene po něm.
    override func deleteBackward() {
        LocalInput.happened()
        super.deleteBackward()
        keyboard?.controlUsed()
    }

    override func becomeFirstResponder() -> Bool {
        let succeeded = super.becomeFirstResponder()
        if succeeded { keyboard?.focusChanged(true) }
        return succeeded
    }

    override func resignFirstResponder() -> Bool {
        let succeeded = super.resignFirstResponder()
        if succeeded { keyboard?.focusChanged(false) }
        return succeeded
    }
}
#endif

/// Předává vstup a požadavky terminálu relaci.
public final class TerminalCoordinator: TerminalViewDelegate {
    /// Víc by program na serveru do schránky dávat neměl.
    static let largestCopy = 1 << 20

    /// Slabě, na Macu relace zobrazení drží.
    private weak var session: TerminalModel?
    private let copy: (String) -> Void
    /// Má si terminál po připojení vzít klávesnici?
    var wantsFocus = true

    init(session: TerminalModel, copy: @escaping (String) -> Void) {
        self.session = session
        self.copy = copy
    }

    func detach(_ view: TerminalView) {
        session?.detach()
        view.terminalDelegate = nil
        _ = view.updateUiClosed()
    }

    public func send(source: TerminalView, data: ArraySlice<UInt8>) { session?.send(Data(data)) }

    public func sizeChanged(source: TerminalView, newCols: Int, newRows: Int) { session?.resize(columns: newCols, rows: newRows) }

    /// Název posílá program na serveru, proto jen jeden krátký řádek.
    public func setTerminalTitle(source: TerminalView, title: String) {
        let line = title.filter { !$0.isNewline }.prefix(120).trimmingCharacters(in: .whitespaces)
        session?.title = line.isEmpty ? nil : line
    }

    public func clipboardCopy(source: TerminalView, content: Data) {
        #if os(macOS)
        // Ani terminál schovaný za jinou záložkou nebo v okně, které není v popředí.
        guard source.window?.isKeyWindow == true else { return }
        #endif
        // Zamčená aplikace schránku nemění.
        guard session?.isInputBlocked == false, content.count <= Self.largestCopy, let text = String(data: content, encoding: .utf8), !text.isEmpty else { return }
        copy(text)
    }

    /// Odkaz pochází z výstupu serveru: otevírá se jen web, nikdy místní soubor nebo jiná aplikace.
    public func requestOpenLink(source: TerminalView, request: TerminalLinkRequest) {
        guard let url = Self.webLink(request.link) else { return }
        #if os(macOS)
        request.openDefault()
        #else
        UIApplication.shared.open(url)
        #endif
    }

    static func webLink(_ link: String) -> URL? {
        guard let url = URL(string: link), let scheme = url.scheme?.lowercased(), ["http", "https"].contains(scheme) else { return nil }
        return url
    }

    public func hostCurrentDirectoryUpdate(source: TerminalView, directory: String?) {}
    public func scrolled(source: TerminalView, position: Double) {}
    public func rangeChanged(source: TerminalView, startY: Int, endY: Int) {}
}
