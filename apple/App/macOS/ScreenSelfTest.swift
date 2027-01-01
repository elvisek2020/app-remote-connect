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
            await checkSelection(demo, app)
            await checkLock(demo, app)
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
        guard let window = NSApp.windows.first(where: { $0.contentView != nil && $0.isVisible && $0.level == .normal }) else { return check("okno aplikace", false) }
        window.setFrame(NSRect(origin: corner, size: NSSize(width: 560, height: 1000)), display: true)
        try? await Task.sleep(for: .seconds(1))
        /// Obdélník řádku v souřadnicích okna, tedy odspodu.
        func frame(_ row: ListRow) -> NSRect? {
            guard let frame = TestSupport.rowFrame(row, in: window), let content = window.contentView else { return nil }
            return NSRect(x: frame.minX, y: content.bounds.height - frame.maxY, width: frame.width, height: frame.height)
        }
        func pull(_ row: NSRect, at x: CGFloat = 80) async {
            let start = NSPoint(x: row.minX + x, y: row.midY)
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
        // Za úchyt na začátku řádku.
        await pull(home, at: 18)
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

    // MARK: - Výběr a klávesnice

    /// Jeden klik vybere, dvojklik a Enter otevřou. Šipky chodí po všech řádcích, při hledání po výsledcích.
    private static func checkSelection(_ demo: Demo, _ app: AppModel) async {
        print("Výběr a klávesnice:")
        var opened: [UUID] = []
        TestSupport.open = { opened.append($0.id) }
        defer { TestSupport.open = nil }
        func pause() async { try? await Task.sleep(for: .milliseconds(400)) }
        func click(_ row: ListRow, _ count: Int, in window: NSWindow) async {
            guard let frame = TestSupport.rowFrame(row, in: window), let content = window.contentView else { return check("řádek \(row) v okně", false) }
            let point = NSPoint(x: frame.midX, y: content.bounds.height - frame.midY)
            for number in 1...count {
                mouse(.leftMouseDown, point, window, clicks: number)
                try? await Task.sleep(for: .milliseconds(40))
                mouse(.leftMouseUp, point, window, clicks: number)
                try? await Task.sleep(for: .milliseconds(60))
            }
            await pause()
        }
        func press(_ key: UInt16, _ text: String, in window: NSWindow) async {
            for type in [NSEvent.EventType.keyDown, .keyUp] {
                guard let event = NSEvent.keyEvent(
                    with: type, location: .zero, modifierFlags: key > 120 ? [.function, .numericPad] : [], timestamp: ProcessInfo.processInfo.systemUptime,
                    windowNumber: window.windowNumber, context: nil, characters: text, charactersIgnoringModifiers: text, isARepeat: false, keyCode: key
                ) else { continue }
                window.sendEvent(event)
            }
            await pause()
        }
        let up = (UInt16(126), "\u{F700}"), down = (UInt16(125), "\u{F701}"), left = (UInt16(123), "\u{F702}"), right = (UInt16(124), "\u{F703}"), enter = (UInt16(36), "\r")

        let window = host(LibraryView(), app, size: NSSize(width: 560, height: 1000))
        await pause()
        let notebook = ListRow.profile(demo.notebook.id)
        await click(notebook, 1, in: window)
        check("jeden klik jen vybere", TestSupport.selectedRow == notebook && opened.isEmpty)
        save("vybrany", window)
        await click(notebook, 2, in: window)
        check("dvojklik otevře, a jen jednou", opened == [demo.notebook.id])
        await press(enter.0, enter.1, in: window)
        check("Enter otevře vybraný", opened == [demo.notebook.id, demo.notebook.id])
        await press(down.0, down.1, in: window)
        check("šipka dolů jde na další řádek", TestSupport.selectedRow == .profile(demo.loose.id))
        await press(up.0, up.1, in: window)
        await press(left.0, left.1, in: window)
        check("šipka vlevo jde na složku", TestSupport.selectedRow == .folder(demo.company.id))
        await press(left.0, left.1, in: window)
        check("podruhé ji sbalí", TestSupport.rowFrame(notebook, in: window) == nil)
        await press(right.0, right.1, in: window)
        check("šipka vpravo ji rozbalí", TestSupport.rowFrame(notebook, in: window) != nil)
        await click(.folder(demo.home.id), 1, in: window)
        check("složku sbalí jeden klik", TestSupport.rowFrame(.profile(demo.mac.id), in: window) == nil && opened.count == 2)
        await click(.folder(demo.home.id), 1, in: window)
        window.close()

        // Výsledky jsou podle názvu: Databáze, Web.
        let search = host(LibraryView(query: "servery"), app, size: NSSize(width: 560, height: 500))
        await pause()
        await press(enter.0, enter.1, in: search)
        check("Enter otevře první výsledek", opened.last == demo.database.id && opened.count == 3)
        await press(down.0, down.1, in: search)
        await press(enter.0, enter.1, in: search)
        check("šipka vybere další výsledek", opened.last == demo.web.id && opened.count == 4)
        search.close()
    }

    // MARK: - Zámek

    /// Zamčená aplikace nesmí nic ukázat ani přijmout, ani v okně, které se otevře až potom.
    private static func checkLock(_ demo: Demo, _ app: AppModel) async {
        print("Zámek:")
        var answer = OwnerCheck.notSetUp
        TestSupport.owner = { answer }
        func pause() async { try? await Task.sleep(for: .milliseconds(500)) }
        let lock: @MainActor () -> Void = {
            app.lock.lock()
            // Zamčené okno jinak patří na obrazovku.
            for window in NSApp.windows where window is LockPanel { window.setFrameOrigin(corner) }
        }
        check("bez hesla k účtu zapnout nejde", await app.changeLock(LockOptions(isOn: true)) == .notSetUp && !app.lock.options.isOn)
        answer = .verified
        check("po ověření ano a pamatuje si to", await app.changeLock(LockOptions(isOn: true, afterLeaving: 5)) == .verified && LockOptions(AppDefaults.store) == app.lock.options)

        let window = host(LibraryView(), app, size: NSSize(width: 560, height: 500))
        let session = app.session(for: demo.database.id)
        await pause()
        lock()
        await pause()
        func others() -> [NSWindow] { NSApp.windows.filter { $0.level == .normal && !($0 is LockPanel) } }
        check("okna nejsou vidět", window.isVisible && others().allSatisfy { $0.alphaValue == 0 && $0.ignoresMouseEvents && $0.isExcludedFromWindowsMenu })
        check("zamčené okno je jedno", NSApp.windows.filter { $0 is LockPanel && $0.isVisible }.count == 1)
        check("relace nedostane vstup", session?.isInputBlocked == true)
        if let panel = NSApp.windows.first(where: { $0 is LockPanel }) { save("zamek", panel) }

        // Okno a dialog, které se otevřely až pod zámkem.
        let late = host(LibraryView(), app, size: NSSize(width: 560, height: 500)), sheet = NSPanel(contentRect: .init(x: 0, y: 0, width: 200, height: 100), styleMask: .titled, backing: .buffered, defer: false)
        late.beginSheet(sheet) { _ in }
        await pause()
        check("nové okno ani dialog nejsou vidět", late.alphaValue == 0 && sheet.alphaValue == 0)
        check("nová relace nedostane vstup", app.session(for: demo.web.id)?.isInputBlocked == true)
        var opened = false
        TestSupport.open = { _ in opened = true }
        for type in [NSEvent.EventType.leftMouseDown, .leftMouseUp, .leftMouseDown, .leftMouseUp] { mouse(type, NSPoint(x: 280, y: 100), late, clicks: 2) }
        await pause()
        check("klik do schovaného okna propadne", !opened)
        TestSupport.open = nil
        app.errorMessage = "Zkouška"
        await pause()
        check("hláška počká", app.errorMessage != nil)
        app.errorMessage = nil
        check("nastavení zámku pod zámkem nejde změnit", await app.changeLock(LockOptions()) == .canceled)

        answer = .canceled
        await app.lock.unlock()
        await pause()
        check("bez ověření zůstane zamčeno", app.lock.isLocked && window.alphaValue == 0)
        answer = .verified
        await app.lock.unlock()
        await pause()
        check("po odemčení je všechno zpátky", others().filter(\.isVisible).allSatisfy { $0.alphaValue == 1 && !$0.ignoresMouseEvents } && !NSApp.windows.contains { $0 is LockPanel && $0.isVisible })
        check("relace zase dostane vstup", session?.isInputBlocked == false)

        // Modální hlášení otevřené z úlohy drží hlavní frontu, zámek ho musí zavřít.
        let alert = NSAlert()
        alert.messageText = "Zkouška"
        RunLoop.main.add(Timer(timeInterval: 0.5, repeats: false) { _ in MainActor.assumeIsolated { lock() } }, forMode: .common)
        alert.window.setFrameOrigin(corner)
        check("zámek zavře modální hlášení", alert.runModal() == .abort)
        await app.lock.unlock()
        late.endSheet(sheet)
        for window in [late, window] { window.close() }
        for id in [demo.database.id, demo.web.id] { app.closeSession(id) }
        check("zámek jde vypnout", await app.changeLock(LockOptions()) == .verified && !app.lock.options.isOn)
        TestSupport.owner = nil
    }

    private static func mouse(_ type: NSEvent.EventType, _ point: NSPoint, _ window: NSWindow, clicks: Int = 1) {
        guard let event = NSEvent.mouseEvent(
            with: type, location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: window.windowNumber, context: nil,
            eventNumber: 0, clickCount: clicks, pressure: type == .leftMouseUp ? 0 : 1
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
        // Vlastní vzhled, odkaz na web, tmux a neověřovaný server. Dřív by zkouškám tažení přidaly řádky.
        var link = ConnectionProfile(kind: .web, name: "Disk v síti", folder: demo.home.id, url: "https://nas.example:5001"), terminal = demo.database, desktop = demo.notebook
        (link.knownIcon, link.knownColor) = (.storage, .orange)
        (terminal.tmux, terminal.skipsServerCheck, terminal.knownColor) = ("prace", true, .purple)
        (desktop.skipsServerCheck, desktop.knownIcon) = (true, .laptop)
        for profile in [link, terminal, desktop] { try app.save(profile) }
        await snapshot("seznam-se-vzhledem", LibraryView(), app, size: list)
        await snapshot("hledani", LibraryView(query: "example firma"), app, size: NSSize(width: 560, height: 420))
        await snapshot("hledani-adresa", LibraryView(query: "jana@novy.example"), app, size: NSSize(width: 420, height: 320))
        await snapshot("hledani-nic", LibraryView(query: "tohle tu není"), app, size: NSSize(width: 420, height: 320))
        for (name, profile) in [("web", link), ("tmux", terminal), ("bez-overeni", desktop)] {
            await snapshot("editor-\(name)", ProfileEditor(profile: profile, purpose: .edit), app, fits: true)
        }
        var wrong = terminal
        (wrong.tmux, wrong.skipsServerCheck) = ("špatný název", false)
        await snapshot("editor-tmux-chyba", ProfileEditor(profile: wrong, purpose: .edit), app, fits: true)
        await snapshot("vzhled", ProfileStyleEditor(profile: .constant(link)), app, fits: true)
        await snapshot("rychle-pripojeni", QuickConnectView { _ in }, app, fits: true)
        await snapshot("rychle-pripojeni-ssh", QuickConnectView(address: "server.example:22") { _ in }, app, fits: true)
        await snapshot("rychle-pripojeni-chyba", QuickConnectView(address: "jana:heslo@server.example") { _ in }, app, fits: true)
        await snapshot("udaje-slozky", FolderLoginView(folder: demo.company), app)
        check("odkaz na web relaci nemá", app.session(for: link.id) == nil)
        try await files(demo, app)
        try await sshConfig(app)
        for (name, profile) in [("remote-desktop", demo.notebook), ("vnc", demo.mac), ("ssh", demo.database), ("ssh-udaje", demo.web)] {
            await snapshot("editor-\(name)", ProfileEditor(profile: profile, purpose: .edit), app, fits: true)
        }
        let shared = try SharedFolder(URL.temporaryDirectory)
        app.sharedFolders.set(shared, for: demo.notebook)
        await snapshot("editor-sdilena-slozka", ProfileEditor(profile: demo.notebook, purpose: .edit), app, fits: true)
        check("sdílená složka patří jen svému serveru", app.sharedFolders.folder(of: demo.notebook) == shared && app.sharedFolders.folder(of: app.copy(of: demo.notebook)) == nil)
        app.sharedFolders.set(nil, for: demo.notebook)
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
        let updates = UpdateController(app: app), settings = SettingsView(updates: updates, available: 2000)
        await snapshot("nastaveni", settings, app, fits: true)
        let low = host(SettingsView(updates: updates, available: 400), app)
        try? await Task.sleep(for: .milliseconds(500))
        check("nastavení se na nízké obrazovce posouvá", (low.contentView?.fittingSize.height ?? 0) <= 400 && scrollViews(low.contentView).contains { ($0.documentView?.frame.height ?? 0) > $0.contentView.bounds.height + 1 })
        low.close()
        TestSupport.owner = { .verified }
        _ = await app.changeLock(LockOptions(isOn: true, whenIdle: 5))
        await snapshot("nastaveni-zamek", settings, app, fits: true)
        _ = await app.changeLock(LockOptions())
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

    /// Okno Soubory se smyšleným serverem a totéž pro Mac, ke kterému se nepřipojuje.
    private static func files(_ demo: Demo, _ app: AppModel) async throws {
        TestSupport.usesExampleFiles = true
        defer { TestSupport.usesExampleFiles = false }
        let size = NSSize(width: 620, height: 560), local = FileManager.default.temporaryDirectory.appending(path: "zpráva.txt")
        try Data("Nová zpráva".utf8).write(to: local)
        defer { try? FileManager.default.removeItem(at: local) }
        guard let files = app.files(for: demo.database.id) else { return check("okno Soubory", false) }
        files.connect()
        try? await Task.sleep(for: .seconds(1))
        check("soubory jsou seřazené", files.files.first { !$0.isHidden }?.kind == .folder && files.folder == "/home/jana")
        await snapshot("soubory", FilesView(files: files), app, size: size)
        files.upload([local])
        try? await Task.sleep(for: .milliseconds(500))
        check("stejné jméno se zeptá", files.transfers.conflict?.canReplace == true)
        files.transfers.answer(.keepBoth)
        try? await Task.sleep(for: .seconds(1))
        check("nechat obojí přidá číslo", files.files.contains { $0.name == "zpráva 2.txt" })
        await snapshot("soubory-prenosy", FilesView(files: files), app, size: size)
        app.closeFiles(demo.database.id)
        if let mac = app.session(for: demo.mac.id) as? SessionModel {
            await snapshot("soubory-mac", MacFilesView(session: mac), app, size: size)
            app.closeSession(demo.mac.id)
        }
    }

    /// Smyšlené nastavení `ssh`. Skutečné zkouška nečte.
    private static func sshConfig(_ app: AppModel) async throws {
        let file = FileManager.default.temporaryDirectory.appending(path: "remoteapps-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: file) }
        try Data("""
        Host novy
            HostName novy.example
            User jana
            IdentityFile ~/.ssh/remoteapps-zkouska-neexistuje
        Host databaze
            HostName db.example
            User admin
        Host uvnitr
            HostName uvnitr.example
            ProxyJump novy
        Host *
            Compression yes
        """.utf8).write(to: file)
        await snapshot("import-ssh", SSHConfigView(file: file), app)
        await snapshot("import-ssh-chybi", SSHConfigView(file: file.appendingPathExtension("neni")), app)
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
