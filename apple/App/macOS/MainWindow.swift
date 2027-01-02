import AppKit
import RemoteKit
import SwiftUI

/// Hlavní okno: vlevo strom připojení, vpravo záložky. Přes celou obrazovku je vidět jen obsah relace.
struct MainWindow<Tree: View, Tools: View, Overview: View>: View {
    @Environment(AppModel.self) private var app
    @ViewBuilder let tree: Tree
    /// Přidávání a ostatní nabídky. Jsou pod stromem, a když je sbalený, v liště okna.
    @ViewBuilder let tools: Tools
    /// První záložka.
    @ViewBuilder let overview: Overview
    @AppStorage(MainWindowKeys.hidesTree) private var hidesTree = false
    @AppStorage(MainWindowKeys.treeWidth) private var treeWidth = MainWindowKeys.standardWidth
    /// Šířka během tažení. Uloží se, až ho uživatel pustí.
    @State private var width = MainWindowKeys.standardWidth
    @State private var window: ObjectIdentifier?
    @State private var isFullScreen = false

    /// Zavřené okno SwiftUI dál překresluje. Obsah a otázky smí ukázat jen to, které je opravdu hlavní.
    private var isCurrent: Bool { window == app.mainWindow }
    private var showsOnlySession: Bool { isFullScreen && app.tabs.active != nil }
    /// Přes celou obrazovku se schová jen na čas, volba uživatele zůstane.
    private var showsTree: Bool { !hidesTree && !showsOnlySession }

    var body: some View {
        // Vlastní rozdělení: `NavigationSplitView` stav panelu s předvolbami přetahoval a při zobrazení měnil velikost okna.
        HStack(spacing: 0) {
            if showsTree {
                tree
                    .safeAreaInset(edge: .bottom, spacing: 0) { bottomBar }
                    .frame(width: width).background(.background.secondary)
                PanelEdge(width: $width) { treeWidth = width }.zIndex(1)
            }
            VStack(spacing: 0) {
                if !showsOnlySession { TabStrip() }
                // Lišta okna potřebuje jeden stálý obsah.
                ZStack {
                    if let tab = app.tabs.active {
                        if isCurrent { TabContent(tab: tab, close: { app.requestClose(tab) }).id(tab) }
                    } else { overviewTab }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .toolbar {
            if showsOnlySession {
                // Bez řady záložek by se jinam nedalo přepnout.
                ToolbarItem(placement: .navigation) { TabMenu() }
            } else {
                ToolbarItem(placement: .navigation) {
                    Button(MainWindowKeys.treeTitle(hidesTree), systemImage: "sidebar.leading") { hidesTree.toggle() }.help(MainWindowKeys.treeTitle(hidesTree) + " (⌃⌘S)")
                }
            }
        }
        .windowToolbarFullScreenVisibility(app.tabs.active == nil ? .automatic : .onHover)
        .onAppear { width = MainWindowKeys.clamped(treeWidth) }
        // S lištou okna je to na výšku 480.
        .frame(minWidth: 760, minHeight: 428)
        .background(WindowReader { window in
            Task {
                // Mimo překreslování, které okno zrovna našlo.
                self.window = ObjectIdentifier(window)
                app.becameMain(window)
            }
            app.tabWindows.guardClosing(of: window)
        })
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didBecomeKeyNotification)) { note in
            if let window = note.object as? NSWindow, window === app.tabWindows.main { app.tabWindows.guardClosing(of: window) }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.willEnterFullScreenNotification)) { if $0.object as? NSWindow === app.tabWindows.main { isFullScreen = true } }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.willExitFullScreenNotification)) { if $0.object as? NSWindow === app.tabWindows.main { isFullScreen = false } }
        #if DEBUG
        .onReceive(NotificationCenter.default.publisher(for: TestSupport.fullScreen)) { isFullScreen = $0.object as? Bool ?? false }
        #endif
        // Hledá se ve stromu.
        .onChange(of: app.libraryRequest) { _, request in
            // Seznam si mezitím žádost mohl vzít.
            guard request == .search else { return }
            if showsOnlySession { app.select(nil) }
            hidesTree = false
        }
        .modifier(ClosingDialogs(isCurrent: isCurrent))
    }

    private var bottomBar: some View {
        VStack(alignment: .leading, spacing: 0) {
            Divider()
            HStack(spacing: 2) { tools }
                .labelStyle(.iconOnly).menuStyle(.button).toggleStyle(.button).buttonStyle(.accessoryBar).menuIndicator(.hidden).fixedSize()
                .padding(.horizontal, 10).padding(.vertical, 6)
        }
        .background(.bar)
    }

    private var overviewTab: some View {
        overview.navigationTitle("Připojení").toolbar { if hidesTree { ToolbarItemGroup(placement: .primaryAction) { tools } } }
    }
}

/// Podoba hlavního okna v předvolbách. Platí jen v tomto zařízení.
enum MainWindowKeys {
    static let hidesTree = "hidesTree", treeWidth = "treeWidth"
    static let standardWidth = 250.0
    static func clamped(_ width: Double) -> Double { min(max(width, 180), 420) }
    static func treeTitle(_ isHidden: Bool) -> String { isHidden ? "Zobrazit seznam připojení" : "Skrýt seznam připojení" }
}

/// Hrana panelu, za kterou se dá táhnout.
private struct PanelEdge: View {
    @Binding var width: Double
    let finished: () -> Void

    var body: some View {
        Divider().overlay { EdgeHandle(width: $width, finished: finished).frame(width: 9) }
            .accessibilityElement().accessibilityLabel("Šířka seznamu").accessibilityValue("\(Int(width))")
            .accessibilityAdjustableAction { direction in
                width = MainWindowKeys.clamped(width + (direction == .increment ? 20 : -20))
                finished()
            }
    }
}

/// Myš nad hranou. Gesto ze SwiftUI ji mezi dvěma seznamy nedostane spolehlivě.
private struct EdgeHandle: NSViewRepresentable {
    @Binding var width: Double
    let finished: () -> Void

    final class Handle: NSView {
        var width = 0.0
        var change: (Double) -> Void = { _ in }, finished: () -> Void = {}
        /// Kde tažení začalo a jak široký panel tehdy byl.
        private var start: (x: CGFloat, width: Double)?

        override var mouseDownCanMoveWindow: Bool { false }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        override func resetCursorRects() { addCursorRect(bounds, cursor: .columnResize) }
        override func mouseDown(with event: NSEvent) { start = (event.locationInWindow.x, width) }
        override func mouseDragged(with event: NSEvent) { if let start { change(MainWindowKeys.clamped(start.width + event.locationInWindow.x - start.x)) } }
        override func mouseUp(with event: NSEvent) {
            if start != nil { finished() }
            start = nil
        }
    }

    func makeNSView(context: Context) -> Handle { Handle() }
    func updateNSView(_ view: Handle, context: Context) { (view.width, view.change, view.finished) = (width, { width = $0 }, finished) }
}

/// Otázky, než se zavře záložka nebo celé okno.
private struct ClosingDialogs: ViewModifier {
    @Environment(AppModel.self) private var app
    let isCurrent: Bool

    private var question: AppModel.ClosingQuestion? { isCurrent ? app.closingQuestion : nil }
    private var closesTab: Binding<Bool> { .init(get: { if case .tab = question { true } else { false } }, set: { if !$0, isCurrent { app.closingQuestion = nil } }) }
    private var closesWindow: Binding<Bool> { .init(get: { if case .window = question { true } else { false } }, set: { if !$0, isCurrent { app.closingQuestion = nil } }) }
    private var tab: SessionTab? { if case .tab(let tab) = question { tab } else { nil } }
    private var count: Int { if case .window(let count) = question { count } else { 0 } }

    func body(content: Content) -> some View {
        let transfers = app.transfersInTabs
        content
            .alert(EndingTransfers.title, isPresented: closesTab, presenting: tab) { tab in
                Button(EndingTransfers.confirmation, role: .destructive) { app.close(tab) }
                Button("Nechat otevřené", role: .cancel) {}
            } message: { tab in
                Text("Zavřením záložky se zruší. " + (app.endingTransfers(with: tab)?.consequence ?? ""))
            }
            .alert("Odpojit \(counted(count, "připojení", "připojení", "připojení"))?", isPresented: closesWindow) {
                Button("Odpojit", role: .destructive) { app.tabWindows.main?.close() }
                Button("Zrušit", role: .cancel) {}
            } message: {
                Text("Zavřením okna se zavřou i jeho záložky. Samostatná okna běží dál." + (transfers.isEmpty ? "" : " Přenos souborů ještě běží a zruší se. " + transfers[0].consequence))
            }
            // Zavření okna vyřídí otázka nad tím. Tahle je pro ukončení aplikace, které by přenosy zrušilo.
            .dismissalConfirmationDialog(EndingTransfers.title, shouldPresent: isCurrent && !transfers.isEmpty && !app.lock.isLocked) {
                Button("Ukončit a zrušit přenos", role: .destructive) {
                    for ending in app.transfersInTabs { ending.transfers.cancelAll() }
                    // Až bude volba platit, jinak by se aplikace zeptala znovu.
                    Task { NSApp.terminate(nil) }
                }
                Button("Zrušit", role: .cancel) {}
            } message: {
                Text("Ukončením aplikace se zruší. " + (transfers.first?.consequence ?? ""))
            }
    }
}

/// Zeptá se, než uživatel zavře hlavní okno se živými záložkami. Převezme jen zavírací tlačítko: vlastní otázka SwiftUI by zastavila
/// i ukončení aplikace a místo delegáta okna stát nesmí, SwiftUI podle něj pozná, že se má před ukončením ptát na přenosy.
final class CloseGuard: NSObject {
    private let allows: () -> Bool
    private weak var target: AnyObject?
    private var action: Selector?

    init(_ allows: @escaping () -> Bool) { self.allows = allows }

    func install(on window: NSWindow) {
        guard let button = window.standardWindowButton(.closeButton), button.target !== self else { return }
        (target, action) = (button.target, button.action)
        (button.target, button.action) = (self, #selector(clicked))
    }

    @objc private func clicked(_ button: NSButton) { if let action, allows() { NSApp.sendAction(action, to: target, from: button) } }
}
