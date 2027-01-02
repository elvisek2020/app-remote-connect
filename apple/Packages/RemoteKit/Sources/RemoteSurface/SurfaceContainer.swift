#if os(macOS)
import AppKit

/// Místo v okně nebo v záložce, kam se dá zobrazení relace. Zobrazení samo patří relaci a jen se stěhuje z jednoho místa do
/// druhého, takže o nic nepřijde. Rozměr dostane až od skutečného místa: nulový by terminálu zalomil celý obsah.
public final class SurfaceContainer: NSView {
    let surface: NSView
    private let isQuiet: Bool
    private let takesFocus: () -> Bool

    /// - Parameters:
    ///   - isQuiet: Obsah neukázal uživatel, aby do něj psal. Klávesy dostane, jen když o ně nikdo jiný v okně nestojí.
    ///   - takesFocus: Jestli si zobrazení po ukázání smí vzít klávesy.
    init(_ surface: NSView, isQuiet: Bool = false, takesFocus: @escaping () -> Bool = { true }) {
        (self.surface, self.isQuiet, self.takesFocus) = (surface, isQuiet, takesFocus)
        super.init(frame: .zero)
    }

    @available(*, unavailable) required init?(coder: NSCoder) { fatalError("nepoužívá se") }

    public override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        guard window != nil else { return leave() }
        guard surface.superview !== self else { return }
        fit()
        addSubview(surface)
        // Až okno dokončí rozvržení. Kdo obsah otevřel nebo na něj přepnul, chce psát do něj.
        Task { [weak self] in
            guard let self, surface.superview === self, let window, takesFocus() else { return }
            if isQuiet { window.offerFocus(surface) } else { window.makeFirstResponder(surface) }
        }
    }

    public override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        if surface.superview === self { fit() }
    }

    /// Kdo si zobrazení mezitím vzal jinam, tomu zůstane.
    func leave() { if surface.superview === self { surface.removeFromSuperview() } }

    private func fit() { if !bounds.isEmpty, surface.frame != bounds { surface.frame = bounds } }
}

extension NSWindow {
    /// Dá klávesy zobrazení relace, ledaže uživatel mezitím píše nebo vybírá jinde v okně, třeba v hledání nebo ve stromu.
    /// - Returns: False, když je nedostalo.
    @discardableResult
    func offerFocus(_ surface: NSView) -> Bool {
        if firstResponder === surface { return true }
        // Pohled, ve kterém zobrazení je, klávesy drží jen proto, že o ně nikdo jiný nestál.
        if let current = firstResponder as? NSView, current is NSText || !surface.isDescendant(of: current) { return false }
        return makeFirstResponder(surface)
    }

    /// Plocha nebo terminál, do kterého se v okně píše.
    public var focusedSurface: NSView? { (firstResponder as? NSView).flatMap { $0.superview is SurfaceContainer ? $0 : nil } }
}
#endif
