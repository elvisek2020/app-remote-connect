#if DEBUG
import AppKit
import RemoteDesktopCore
import RemoteKit
import SwiftUI
import UniformTypeIdentifiers

/// Zkouška obrazovek na Macu bez klikání: spočítá, kam by tažené položky spadly, ověří tažení v seznamu a uloží snímky oken.
/// Spouští ji proměnná `REMOTEAPPS_SCREENS` se složkou na snímky a potřebuje i `REMOTEAPPS_DATA`. Okna drží mimo obrazovku.
enum ScreenSelfTest {
    private static let folder = ProcessInfo.processInfo.environment["REMOTEAPPS_SCREENS"].map { URL(filePath: $0, directoryHint: .isDirectory) }
    private static let corner = NSPoint(x: -4000, y: 200)
    private static var failures = 0

    static func start(_ app: AppModel) {
        guard folder != nil else { return }
        guard TestSupport.dataDirectory != nil else { exit(3) }
        NotificationCenter.default.addObserver(forName: NSApplication.willFinishLaunchingNotification, object: nil, queue: .main) { _ in
            MainActor.assumeIsolated { _ = NSApp.setActivationPolicy(.accessory) }
        }
        NotificationCenter.default.addObserver(forName: NSApplication.didFinishLaunchingNotification, object: nil, queue: .main) { _ in
            Task { @MainActor in
                await run(app)
                print(failures == 0 ? "Hotovo, všechno prošlo." : "CHYBY: \(failures)")
                exit(failures == 0 ? 0 : 1)
            }
        }
    }

    private static func check(_ what: String, _ passed: Bool) {
        print((passed ? "  ok    " : "  CHYBA ") + what)
        if !passed { failures += 1 }
    }

    private static func run(_ app: AppModel) async {
        for window in NSApp.windows { window.setFrameOrigin(corner) }
        do {
            await snapshot("prazdny", LibraryView(), app, size: NSSize(width: 560, height: 640))
            let demo = try await Demo(app)
            checkPlans(demo, app)
            await checkDragging(demo, app)
            try await screens(demo, app)
        } catch { check("příprava: \(error)", false) }
    }

    // MARK: - Smyšlená data

    private struct Demo {
        let company: ConnectionFolder, servers: ConnectionFolder, lab: ConnectionFolder, home: ConnectionFolder
        let web: ConnectionProfile, database: ConnectionProfile, notebook: ConnectionProfile, mac: ConnectionProfile, loose: ConnectionProfile
        let login: AccessLogin, tunnel: SavedTunnel

        init(_ app: AppModel) async throws {
            company = ConnectionFolder(name: "Firma", icon: .work, color: .blue)
            servers = ConnectionFolder(name: "Servery", icon: .server, color: .purple, parent: company.id)
            lab = ConnectionFolder(name: "Zkušební", icon: .wrench, color: .orange, parent: servers.id)
            home = ConnectionFolder(name: "Doma", icon: .home, color: .green)
            for folder in [company, servers, lab, home] { try app.save(folder) }
            if let file = ProcessInfo.processInfo.environment["REMOTEAPPS_KEY"], let data = FileManager.default.contents(atPath: file) {
                try app.importKey(try await SSHKeyFile(data).unlocked(name: "Servery", passphrase: "", savesPassphrase: false))
            }
            let method = app.sshKeys.first.map { SSHLoginMethod.importedKey($0.id) } ?? .deviceKey
            login = AccessLogin(name: "Správce serverů", username: "spravce", method: method)
            try app.save(login, password: .set("smyslene"))
            try app.save(AccessLogin(name: "Domácí účet", username: "jana"), password: .set("smyslene"))
            tunnel = SavedTunnel(name: "Domů", host: "brana.example", username: "jana")
            try app.save(tunnel)
            web = ConnectionProfile(kind: .ssh, name: "Web", host: "web.example", login: login.id, folder: servers.id)
            database = ConnectionProfile(kind: .ssh, name: "Databáze", host: "db.example", username: "admin", folder: servers.id)
            notebook = ConnectionProfile(kind: .windows, name: "Notebook", host: "notebook.example", username: "FIRMA\\jana", folder: company.id)
            var mac = ConnectionProfile(kind: .macScreenSharing, name: "Mac v pracovně", host: "mac.local", username: "jana", sshTunnel: tunnel.id, folder: home.id)
            mac.isFavorite = true
            self.mac = mac
            var loose = ConnectionProfile(kind: .ssh, name: "Raspberry", host: "192.0.2.20", username: "pi")
            loose.sshLoginMethod = .deviceKey
            self.loose = loose
            for profile in [web, database, notebook, mac, loose] { try app.save(profile) }
        }
    }

    // MARK: - Kam co spadne

    private static func checkPlans(_ demo: Demo, _ app: AppModel) {
        let tree = app.tree, shown = ShownFolder.list(tree, collapsed: [])
        func plan(_ item: DraggedItem, _ row: ListRow, _ height: Double, collapsed: Set<UUID> = []) -> DropPlan? {
            DropPlan.make(item, over: row, at: height, shown: collapsed.isEmpty ? shown : ShownFolder.list(tree, collapsed: collapsed), in: tree)
        }
        let web = demo.web.id, database = demo.database.id, notebook = DraggedItem.profile(demo.notebook)
        print("Kam co spadne:")
        // Doma, Mac; Firma, Servery, Zkušební, prázdná, Databáze, Web, Notebook.
        check("řádky a úrovně", shown.map { $0.rows.map(\.level) } == [[1, 2], [1, 2, 3, 4, 3, 3, 2]])
        check("připojení nad řádek", plan(notebook, .profile(web), 0.2) == DropPlan(step: .placeProfile(demo.notebook.id, .before(web)), mark: .above(.profile(web)), level: 3))
        check("připojení pod řádek", plan(notebook, .profile(web), 0.8) == DropPlan(step: .placeProfile(demo.notebook.id, .after(web)), mark: .below(.profile(web)), level: 3))
        check("připojení na sebe nic nedělá", plan(notebook, .profile(demo.notebook.id), 0.2) == nil)
        check("připojení do složky", plan(notebook, .folder(demo.home.id), 0.9) == DropPlan(step: .putProfile(demo.notebook.id, into: demo.home.id), mark: .inside(.folder(demo.home.id))))
        check("připojení do prázdné složky", plan(notebook, .empty(demo.lab.id), 0.5)?.step == .putProfile(demo.notebook.id, into: demo.lab.id))
        check("na záhlaví vlastní složky je na začátek", plan(.profile(demo.web), .folder(demo.servers.id), 0.9)?.step == .placeProfile(web, .before(database)))
        check("první řádek na záhlaví vlastní složky nic nedělá", plan(.profile(demo.database), .folder(demo.servers.id), 0.9) == nil)
        check("připojení ven ze složky", plan(notebook, .looseHeader, 0.5)?.step == .putProfile(demo.notebook.id, into: nil))
        check("připojení na Oblíbené", plan(notebook, .favorite(demo.mac.id), 0.5) == DropPlan(step: .addFavorite(demo.notebook.id), mark: .inside(.favoritesHeader)))
        check("oblíbené podruhé ne", plan(.profile(demo.mac), .favoritesHeader, 0.5) == nil)

        let home = DraggedItem.folder(demo.home.id)
        check("složka nad složku", plan(home, .folder(demo.company.id), 0.1)?.step == .placeFolder(demo.home.id, .before(demo.company.id)))
        check("složka do složky", plan(home, .folder(demo.company.id), 0.5)?.step == .putFolder(demo.home.id, into: demo.company.id))
        check("složka do třetí úrovně se nevejde", plan(home, .folder(demo.lab.id), 0.3) == DropPlan(step: .placeFolder(demo.home.id, .before(demo.lab.id)), mark: .above(.folder(demo.lab.id)), level: 3))
        check("složka pod sbalenou", plan(home, .folder(demo.company.id), 0.9, collapsed: [demo.company.id])?.step == .placeFolder(demo.home.id, .after(demo.company.id)))
        check("složka pod poslední řádek rozbalené", plan(home, .profile(demo.notebook.id), 0.9) == DropPlan(step: .placeFolder(demo.home.id, .after(demo.company.id)), mark: .below(.profile(demo.notebook.id)), level: 1))
        check("připojení na stejném místě je v ní", plan(.profile(demo.web), .profile(demo.notebook.id), 0.9) == DropPlan(step: .placeProfile(web, .after(demo.notebook.id)), mark: .below(.profile(demo.notebook.id)), level: 2))
        check("složka sama do sebe ne", plan(.folder(demo.company.id), .folder(demo.servers.id), 0.5) == nil && plan(.folder(demo.company.id), .folder(demo.company.id), 0.5) == nil)
        check("podsložka na nejvyšší úroveň", plan(.folder(demo.servers.id), .looseHeader, 0.5)?.step == .putFolder(demo.servers.id, into: nil))
        // Firma je poslední složka, Raspberry je bez složky.
        let last = DropPlan(step: .placeFolder(demo.home.id, .after(demo.company.id)), mark: .below(.profile(demo.notebook.id)), level: 1)
        check("složka z nejvyšší úrovně pod složky je za poslední", plan(home, .looseHeader, 1) == last && plan(home, .profile(demo.loose.id), 1) == last)
        check("poslední složka pod složky nic nedělá", plan(.folder(demo.company.id), .looseHeader, 1) == nil && plan(.folder(demo.company.id), .profile(demo.loose.id), 1) == nil)
        check("složka na Oblíbené ne", plan(home, .favoritesHeader, 0.5) == nil)
    }

    // MARK: - Tažení v okně

    /// Myš se nepohne: okno dostane vlastní události, kterými tažení začne. Nad seznamem se pak posune a pustí stejným rozhraním,
    /// jaké používá systém.
    private static func checkDragging(_ demo: Demo, _ app: AppModel) async {
        print("Tažení v okně:")
        // Skutečné okno aplikace, tak vysoké, aby v něm byly vidět všechny řádky.
        guard let window = NSApp.windows.first(where: { $0.contentView != nil && $0.isVisible }) else { return check("okno aplikace", false) }
        window.setFrame(NSRect(origin: corner, size: NSSize(width: 560, height: 1000)), display: true)
        try? await Task.sleep(for: .seconds(1))
        /// Obdélník řádku v souřadnicích okna, tedy odspodu.
        func frame(_ row: ListRow) -> NSRect? {
            guard let frame = TestSupport.rowFrame(row), let content = window.contentView else { return nil }
            return NSRect(x: frame.minX, y: content.bounds.height - frame.maxY, width: frame.width, height: frame.height)
        }
        func pull(_ row: NSRect) async {
            let start = NSPoint(x: row.minX + 80, y: row.midY)
            mouse(.leftMouseDown, start, window)
            for step in 1...12 {
                try? await Task.sleep(for: .milliseconds(30))
                mouse(.leftMouseDragged, NSPoint(x: start.x + CGFloat(step * 3), y: start.y + CGFloat(step * 3)), window)
            }
            mouse(.leftMouseUp, NSPoint(x: start.x + 24, y: start.y + 24), window)
            try? await Task.sleep(for: .seconds(1))
        }
        guard let first = frame(.profile(demo.loose.id)), let target = frame(.profile(demo.database.id)) else { return check("řádky v okně", false) }
        await pull(first)
        check("tažení myší začalo", TestSupport.draggedRow() == demo.loose.id)
        check("relace se tažením neotevřela", app.sessions.isEmpty)
        let board = NSPasteboard(name: .init("cz.elvisek.remoteapps.zkouska-tazeni"))
        board.clearContents()
        board.setData(Data(), forType: .init(UTType.remoteAppsExport.identifier))
        defer { board.releaseGlobally() }
        let info = DragInfo(window: window, board: board)
        // Těsně pod horní okraj řádku Databáze, tedy před něj.
        info.point = NSPoint(x: target.midX, y: target.maxY - 4)
        guard let view = destination(info, in: window) else { return check("okno puštění přijímá", false) }
        _ = view.draggingEntered(info)
        check("okno puštění přijímá", view.draggingUpdated(info) == .move)
        try? await Task.sleep(for: .milliseconds(500))
        save("tazeni", window)
        check("pustit šlo", view.prepareForDragOperation(info) && view.performDragOperation(info))
        view.concludeDragOperation(info)
        try? await Task.sleep(for: .seconds(1))
        check("připojení je ve složce na svém místě", app.tree.profiles(in: demo.servers.id).map(\.name) == ["Raspberry", "Databáze", "Web"])
        // Složku do prázdného místa pod seznamem. Bez složky teď nic není, takže se nadpis ukáže až během tažení.
        guard let home = frame(.folder(demo.home.id)) else { return check("složka v okně", false) }
        await pull(home)
        check("tažení složky začalo", TestSupport.draggedRow() == demo.home.id)
        info.point = NSPoint(x: target.midX, y: 30)
        _ = view.draggingEntered(info)
        _ = view.draggingUpdated(info)
        try? await Task.sleep(for: .seconds(1))
        check("prázdné místo pod seznamem složku přijímá", view.draggingUpdated(info) == .move)
        save("tazeni-slozky", window)
        check("složku pustit šlo", view.prepareForDragOperation(info) && view.performDragOperation(info))
        view.concludeDragOperation(info)
        try? await Task.sleep(for: .seconds(1))
        check("složka je poslední", app.tree.folders(in: nil).map(\.name) == ["Firma", "Doma"])
        app.sortFolders(in: nil)
        app.move(app.profiles[demo.loose.id] ?? demo.loose, to: nil)
    }

    private static func mouse(_ type: NSEvent.EventType, _ point: NSPoint, _ window: NSWindow) {
        guard let event = NSEvent.mouseEvent(
            with: type, location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: window.windowNumber, context: nil,
            eventNumber: 0, clickCount: 1, pressure: type == .leftMouseUp ? 0 : 1
        ) else { return }
        NSApp.postEvent(event, atStart: false)
    }

    /// Nejhlubší pohled, který v daném místě přijímá náš druh obsahu. Ten by puštění dostal i od systému.
    private static func destination(_ info: DragInfo, in window: NSWindow) -> NSView? {
        func accepts(_ view: NSView) -> Bool { view.registeredDraggedTypes.contains { UTType($0.rawValue).map(UTType.remoteAppsExport.conforms) == true } }
        func find(_ view: NSView) -> NSView? {
            guard view.bounds.contains(view.convert(info.point, from: nil)) else { return nil }
            for child in view.subviews.reversed() { if let found = find(child) { return found } }
            return accepts(view) ? view : nil
        }
        return window.contentView.flatMap(find)
    }

    // MARK: - Snímky

    private static func screens(_ demo: Demo, _ app: AppModel) async throws {
        print("Okna:")
        let list = NSSize(width: 560, height: 820)
        await snapshot("seznam", LibraryView(), app, size: list)
        AppDefaults.store.set(true, forKey: "onlyFavorites")
        await snapshot("jen-oblibene", LibraryView(), app, size: NSSize(width: 560, height: 400))
        AppDefaults.store.removeObject(forKey: "onlyFavorites")
        for (name, profile) in [("remote-desktop", demo.notebook), ("vnc", demo.mac), ("ssh", demo.database), ("ssh-udaje", demo.web)] {
            await snapshot("editor-\(name)", ProfileEditor(profile: profile, purpose: .edit), app, fits: true)
        }
        for kind in ConnectionProfile.Kind.listed { await snapshot("novy-\(kind.rawValue)", ProfileEditor(profile: ConnectionProfile(kind: kind), purpose: .new), app, fits: true) }
        var withKey = ConnectionProfile(kind: .ssh, name: "S klíčem", host: "server.example", username: "admin")
        withKey.sshLoginMethod = app.sshKeys.first.map { .importedKey($0.id) } ?? .deviceKey
        await snapshot("editor-klic", ProfileEditor(profile: withKey, purpose: .new), app, fits: true)
        await snapshot("slozka", FolderEditor(folder: demo.lab, isNew: false), app, fits: true)
        await snapshot("pristupove-udaje", LoginsView(), app)
        await snapshot("udaje", LoginEditor(login: demo.login, isNew: false), app, fits: true)
        await snapshot("prevzeti", TakeoverView(), app)
        await snapshot("tunely", TunnelsView(), app)
        await snapshot("tunel", TunnelEditor(tunnel: demo.tunnel, isNew: false), app, fits: true)
        await snapshot("synchronizace", SyncView(), app, fits: true)
        await snapshot("export", ExportView(), app, fits: true)
        await snapshot("import-klice", ImportKeyView { _ in }, app, fits: true)
        if let session = app.session(for: demo.web.id) {
            let request = CredentialRequest(context: .sshTunnel(host: "web.example"), suggestedUsername: "spravce", attempt: 2)
            await snapshot("heslo-k-udajum", PromptSheet(session: session, prompt: .credentials(request)), app)
            let challenge = HostKeyChallenge(
                host: "web.example", port: 22, algorithm: "ecdsa-sha2-nistp256", fingerprint: "SHA256:uNiVztksCsDhcc0u9e8BujQXVUpKZIDTMczCvj3tD2s", status: .unknown
            )
            await snapshot("otisk", PromptSheet(session: session, prompt: .hostKey(challenge)), app)
            app.closeSession(demo.web.id)
        }
    }

    private static func host(_ view: some View, _ app: AppModel, size: NSSize? = nil, isDark: Bool = false) -> NSWindow {
        let controller = NSHostingController(rootView: view.environment(app).defaultAppStorage(AppDefaults.store))
        let window = ActiveWindow(contentViewController: controller)
        // List s formulářem lištu s názvem nemá.
        window.styleMask = size == nil ? [.borderless] : [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView]
        window.title = "Připojení"
        window.isReleasedWhenClosed = false
        window.appearance = NSAppearance(named: isDark ? .darkAqua : .aqua)
        if let size { window.setContentSize(size) }
        window.setFrameOrigin(corner)
        window.orderFrontRegardless()
        window.setFrameOrigin(corner)
        return window
    }

    private static func snapshot(_ name: String, _ view: some View, _ app: AppModel, size: NSSize? = nil, fits: Bool = false) async {
        for isDark in [false, true] {
            let window = host(view, app, size: size, isDark: isDark)
            try? await Task.sleep(for: .milliseconds(900))
            if size == nil, let content = window.contentView { window.setContentSize(content.fittingSize) }
            try? await Task.sleep(for: .milliseconds(200))
            if fits, !isDark {
                let scrolls = scrollViews(window.contentView).compactMap { scroll in scroll.documentView.map { $0.frame.height - scroll.contentView.bounds.height } }
                check("\(name) se vejde bez posouvání, výška \(Int(window.frame.height))", scrolls.allSatisfy { $0 <= 1 } && window.frame.height < 760)
            }
            save(name + (isDark ? "-tmavy" : ""), window)
            window.close()
        }
    }

    private static func scrollViews(_ view: NSView?) -> [NSScrollView] {
        guard let view else { return [] }
        return (view as? NSScrollView).map { [$0] } ?? view.subviews.flatMap(scrollViews)
    }

    private static func save(_ name: String, _ window: NSWindow) {
        guard let folder, let view = window.contentView?.superview, let image = NSBitmapImageRep(
            bitmapDataPlanes: nil, pixelsWide: Int(view.bounds.width * 2), pixelsHigh: Int(view.bounds.height * 2), bitsPerSample: 8, samplesPerPixel: 4,
            hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0
        ) else { return check("snímek \(name)", false) }
        image.size = view.bounds.size
        view.cacheDisplay(in: view.bounds, to: image)
        do { try image.representation(using: .png, properties: [:])?.write(to: folder.appending(path: "\(name).png")) } catch { check("snímek \(name)", false) }
    }
}

/// Kreslí se jako okno v popředí, i když v něm není.
private final class ActiveWindow: NSWindow {
    override var isKeyWindow: Bool { true }
    override var isMainWindow: Bool { true }
    override var canBecomeKey: Bool { true }
    /// Systém by jinak kus okna nechal vidět.
    override func constrainFrameRect(_ frame: NSRect, to screen: NSScreen?) -> NSRect { frame }
}

/// Tažení, které okno dostane místo toho od systému.
private final class DragInfo: NSObject, NSDraggingInfo {
    private weak var window: NSWindow?
    let draggingPasteboard: NSPasteboard
    var point = NSPoint.zero

    init(window: NSWindow, board: NSPasteboard) { (self.window, draggingPasteboard) = (window, board) }

    var draggingDestinationWindow: NSWindow? { window }
    var draggingSourceOperationMask: NSDragOperation { [.move, .copy, .generic] }
    var draggingLocation: NSPoint { point }
    var draggedImageLocation: NSPoint { point }
    var draggedImage: NSImage? { nil }
    var draggingSource: Any? { nil }
    let draggingSequenceNumber = 1
    var draggingFormation = NSDraggingFormation.default
    var animatesToDestination = false
    var numberOfValidItemsForDrop = 1
    var springLoadingHighlight: NSSpringLoadingHighlight { .none }

    func slideDraggedImage(to screenPoint: NSPoint) {}
    func resetSpringLoading() {}
    func enumerateDraggingItems(
        options: NSDraggingItemEnumerationOptions, for view: NSView?, classes: [AnyClass], searchOptions: [NSPasteboard.ReadingOptionKey: Any],
        using block: (NSDraggingItem, Int, UnsafeMutablePointer<ObjCBool>) -> Void
    ) {}
}
#endif
