import AppKit
import RemoteKit
import SwiftUI

/// Samostatné okno, jak ho zná SwiftUI. Každé otevření má nové číslo: stejnou hodnotu by systém přidělil i oknu, které právě mizí,
/// a nové by nevzniklo.
struct TabWindowID: Hashable, Codable {
    static let main = "main", sessions = "session", files = "files"

    let tab: SessionTab
    let number: Int
}

/// Samostatná okna relací a souborů, ke každé záložce nejvýš jedno. Zavření se pozná podle okna samotného: obsah z něj zmizí
/// i tehdy, když se jen přesune do záložky.
final class TabWindows {
    /// Umí to jen SwiftUI, takže to dosadí až jeho scéna.
    var openWindow: OpenWindowAction?
    /// Uživatel nebo systém okno zavřel.
    var onClose: (SessionTab) -> Void = { _ in }
    /// Zavřelo se hlavní okno.
    var onMainClose: () -> Void = {}
    /// Jestli se hlavní okno smí zavřít hned, nebo se má napřed zeptat.
    var allowsClosingMain: () -> Bool = { true }
    /// Hlavní okno se stromem a záložkami.
    weak var main: NSWindow?
    /// Ke každému oknu jen jedna. Obsah okna může vzniknout znovu a dvě by si klik předávaly dokola.
    private let guards = NSMapTable<NSWindow, CloseGuard>.weakToStrongObjects()

    private struct Opened {
        let id: TabWindowID
        /// Nil, dokud se otevírá.
        weak var window: NSWindow?
    }
    private var opened: [SessionTab: Opened] = [:]
    private var count = 0

    init() {
        NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: nil, queue: nil) { [weak self] note in
            let window = note.object as? NSWindow
            MainActor.assumeIsolated {
                if let self, let window, window === self.main { return self.onMainClose() }
                guard let self, let window, let tab = self.opened.first(where: { $0.value.window === window })?.key else { return }
                self.opened[tab] = nil
                self.onClose(tab)
            }
        }
    }

    /// Zavírací tlačítko hlavního okna se napřed zeptá. Systém ho může vyměnit, proto se dá volat znovu.
    func guardClosing(of window: NSWindow) {
        let known = guards.object(forKey: window) ?? CloseGuard { [weak self] in self?.allowsClosingMain() ?? true }
        guards.setObject(known, forKey: window)
        known.install(on: window)
    }

    /// Otevře okno, nebo dá dopředu to, které už otevřené je.
    func open(_ tab: SessionTab) {
        if let known = opened[tab] {
            known.window?.deminiaturize(nil)
            known.window?.makeKeyAndOrderFront(nil)
            return
        }
        guard let openWindow else { return }
        count += 1
        let id = TabWindowID(tab: tab, number: count)
        opened[tab] = Opened(id: id)
        if case .session = tab { openWindow(id: TabWindowID.sessions, value: id) } else { openWindow(id: TabWindowID.files, value: id) }
    }

    /// Obsah z okna odešel, nebo skončil. Okno se zavře a nikoho to už nezajímá, i kdyby se totéž hned otevřelo znovu.
    func release(_ tab: SessionTab) { if let window = opened.removeValue(forKey: tab)?.window { close(window) } }

    /// Přímo, bez otázky na přenosy: nic neruší. Dialog nad oknem ale musí napřed zmizet.
    private func close(_ window: NSWindow) {
        Task {
            for _ in 0..<50 where window.attachedSheet != nil { try? await Task.sleep(for: .milliseconds(20)) }
            if let sheet = window.attachedSheet { window.endSheet(sheet) }
            window.close()
        }
    }

    /// Obsah patří do tohohle okna. Zavřená okna SwiftUI nezahodí a dál je překresluje, ta ho už ukázat nesmí.
    fileprivate func isCurrent(_ id: TabWindowID) -> Bool { opened[id.tab]?.id == id }

    /// Okno vzniklo. Mezitím už nemusí být potřeba.
    fileprivate func found(_ window: NSWindow, _ id: TabWindowID) { if isCurrent(id) { opened[id.tab]?.window = window } else { close(window) } }
}

/// Samostatné okno jedné relace nebo souborů. Co ukazuje, patří aplikaci; okno jen řekne, že ho uživatel zavřel.
struct TabWindow: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let id: TabWindowID

    private var tab: SessionTab { id.tab }
    /// Každá změna čísla okna jde se změnou `tabs`, takže se o ní SwiftUI dozví.
    private var isHere: Bool { app.tabs.place(of: tab) == .window && app.tabWindows.isCurrent(id) }

    var body: some View {
        // Lišta okna potřebuje jeden stálý obsah, jinak by po obnovení spojení zmizela.
        ZStack { if isHere { TabContent(tab: tab, close: { dismiss() }) } }
            .frame(minWidth: isSession ? nil : 460, minHeight: isSession ? nil : 340)
            .background(WindowReader { app.tabWindows.found($0, id) })
            .confirmsEndingTransfers(isHere ? app.endingTransfers(with: tab) : nil)
    }

    private var isSession: Bool { if case .session = tab { true } else { false } }
}

/// Obsah záložky, stejný v hlavním i v samostatném okně. Lištu a název si přináší s sebou, takže vidět smí být v okně jen jeden.
/// Zmizením se nic nezavře ani neztratí; zavírá `AppModel.close`.
struct TabContent: View {
    let tab: SessionTab
    /// Uživatel chce relaci zavřít z jejího vlastního ovládání.
    let close: () -> Void

    var body: some View {
        content.toolbar { ToolbarItem { PlaceButton(tab: tab) } }
    }

    @ViewBuilder private var content: some View {
        switch tab {
        case .session(let id): SessionContent(id: id, close: close)
        case .files(let id): FilesContent(id: id, close: close)
        case .macFiles(let id): MacFilesContent(id: id)
        }
    }
}

/// Přesune obsah ze záložky do vlastního okna a zpátky.
struct PlaceButton: View {
    @Environment(AppModel.self) private var app
    let tab: SessionTab

    static let detach = ("Do vlastního okna", "macwindow.badge.plus"), attach = ("Vrátit do záložky", "dock.arrow.down.rectangle")

    var body: some View {
        if app.tabs.place(of: tab) == .window {
            Button(Self.attach.0, systemImage: Self.attach.1) { app.attach(tab) }.help("Vrátit mezi záložky hlavního okna")
        } else {
            Button(Self.detach.0, systemImage: Self.detach.1) { app.detach(tab) }.help("Přesunout do vlastního okna")
        }
    }
}

/// Řekne, ve kterém okně obsah je.
struct WindowReader: NSViewRepresentable {
    let found: (NSWindow) -> Void

    final class Reader: NSView {
        var found: (NSWindow) -> Void = { _ in }
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if let window { found(window) }
        }
    }

    func makeNSView(context: Context) -> Reader {
        let view = Reader()
        view.found = found
        return view
    }

    func updateNSView(_ view: Reader, context: Context) {}
}

// MARK: - Rozdělané přenosy

/// Přenosy, které by zavření ukončilo.
struct EndingTransfers {
    let transfers: Transfers
    /// Přenáší se přes Sdílení obrazovky. Mac si z nedokončeného nahrání nechá, co už přišlo.
    let toMac: Bool

    static let title = "Přenos ještě běží"
    static let confirmation = "Zavřít a zrušit přenos"

    /// Co se s nimi stane, pro otázku před zavřením.
    var consequence: String { leavesCopy ? "Na Macu může zůstat neúplná kopie, smaž ji tam." : "Nedokončený soubor se smaže." }

    private var leavesCopy: Bool { toMac && transfers.items.contains { $0.direction == .upload && $0.state == .running } }
}

extension View {
    /// Zavření okna by přenos zrušilo, proto se na něj zeptá.
    func confirmsEndingTransfers(_ ending: EndingTransfers?) -> some View { modifier(EndingTransfersDialog(ending: ending)) }
}

private struct EndingTransfersDialog: ViewModifier {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    let ending: EndingTransfers?
    @State private var isConfirmed = false

    /// Zeptá se i při ukončení aplikace. Pod zámkem by na otázku nebylo vidět a ukončení by na ni čekalo.
    private var asks: Bool { !isConfirmed && ending?.transfers.isActive == true && !app.lock.isLocked }

    func body(content: Content) -> some View {
        content.dismissalConfirmationDialog(EndingTransfers.title, shouldPresent: asks) {
            Button(EndingTransfers.confirmation, role: .destructive) {
                isConfirmed = true
                ending?.transfers.cancelAll()
                // Až bude volba platit, jinak by se okno zeptalo znovu.
                Task { dismiss() }
            }
            Button("Nechat otevřené", role: .cancel) {}
        } message: {
            Text("Zavřením okna se zruší. " + (ending?.consequence ?? ""))
        }
    }
}
