import RemoteKit
import SwiftTerm
import SwiftUI

/// Terminál jedné relace SSH.
public struct TerminalSurface {
    let session: TerminalModel
    let fontSize: Double
    /// Program na serveru chce něco dát do zdejší schránky (OSC 52). Číst ji nesmí.
    let copy: (String) -> Void

    public init(session: TerminalModel, fontSize: Double, copy: @escaping (String) -> Void) {
        self.session = session
        self.fontSize = fontSize
        self.copy = copy
    }

    public func makeCoordinator() -> TerminalCoordinator { TerminalCoordinator(session: session, copy: copy) }

    private func make(_ coordinator: TerminalCoordinator) -> TerminalView {
        let view = TerminalView(frame: CGRect(x: 0, y: 0, width: 640, height: 400))
        view.terminalDelegate = coordinator
        view.nativeBackgroundColor = .black
        view.nativeForegroundColor = .init(white: 0.9, alpha: 1)
        // Option skládá znaky podle klávesnice (na české Option+2 = @); se šipkami a mazáním zůstává Meta.
        view.optionAsMetaKey = false
        #if os(macOS)
        view.optionAsMetaKeyForFunctionalKeys = true
        #else
        view.keyboardAppearance = .dark
        #endif
        update(view)
        session.attach { [weak view] data in view?.feed(byteArray: ArraySlice(data)) }
        return view
    }

    private func update(_ view: TerminalView) {
        if view.font.pointSize != fontSize { view.font = .monospacedSystemFont(ofSize: fontSize, weight: .regular) }
        // Čtením stavu se SwiftUI přihlásí k jeho změnám: po připojení má terminál rovnou psát.
        let isLive = session.phase == .connected
        guard isLive else { return }
        Task { [weak view] in
            #if os(macOS)
            guard let view, let window = view.window, window.firstResponder !== view else { return }
            window.makeFirstResponder(view)
            #else
            guard let view, view.window != nil, !view.isFirstResponder else { return }
            _ = view.becomeFirstResponder()
            #endif
        }
    }
}

#if os(macOS)
extension TerminalSurface: NSViewRepresentable {
    public func makeNSView(context: Context) -> TerminalView { make(context.coordinator) }
    public func updateNSView(_ view: TerminalView, context: Context) { update(view) }
    public static func dismantleNSView(_ view: TerminalView, coordinator: TerminalCoordinator) { coordinator.detach(view) }
}
#else
extension TerminalSurface: UIViewRepresentable {
    public func makeUIView(context: Context) -> TerminalView { make(context.coordinator) }
    public func updateUIView(_ view: TerminalView, context: Context) { update(view) }
    public static func dismantleUIView(_ view: TerminalView, coordinator: TerminalCoordinator) { coordinator.detach(view) }
}
#endif

/// Předává vstup a požadavky terminálu relaci.
public final class TerminalCoordinator: TerminalViewDelegate {
    /// Víc by program na serveru do schránky dávat neměl.
    static let largestCopy = 1 << 20

    private let session: TerminalModel
    private let copy: (String) -> Void

    init(session: TerminalModel, copy: @escaping (String) -> Void) {
        self.session = session
        self.copy = copy
    }

    func detach(_ view: TerminalView) {
        session.detach()
        view.terminalDelegate = nil
        _ = view.updateUiClosed()
    }

    public func send(source: TerminalView, data: ArraySlice<UInt8>) { session.send(Data(data)) }

    public func sizeChanged(source: TerminalView, newCols: Int, newRows: Int) { session.resize(columns: newCols, rows: newRows) }

    /// Název posílá program na serveru, proto jen jeden krátký řádek.
    public func setTerminalTitle(source: TerminalView, title: String) {
        let line = title.filter { !$0.isNewline }.prefix(120).trimmingCharacters(in: .whitespaces)
        session.title = line.isEmpty ? nil : line
    }

    public func clipboardCopy(source: TerminalView, content: Data) {
        guard content.count <= Self.largestCopy, let text = String(data: content, encoding: .utf8), !text.isEmpty else { return }
        copy(text)
    }

    #if os(iOS)
    /// Odkaz pochází z výstupu serveru: otevírá se jen web.
    public func requestOpenLink(source: TerminalView, request: TerminalLinkRequest) {
        guard let url = URL(string: request.link), let scheme = url.scheme?.lowercased(), ["http", "https"].contains(scheme) else { return }
        UIApplication.shared.open(url)
    }
    #endif

    public func hostCurrentDirectoryUpdate(source: TerminalView, directory: String?) {}
    public func scrolled(source: TerminalView, position: Double) {}
    public func rangeChanged(source: TerminalView, startY: Int, endY: Int) {}
}
