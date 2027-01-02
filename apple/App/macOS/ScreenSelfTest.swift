#if DEBUG
import AppKit
import RemoteDesktopCore
import RemoteKit
import RemoteSurface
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
        // I po pádu má být vidět, kam zkouška došla.
        setvbuf(stdout, nil, _IOLBF, 0)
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
        // Co zbylo po nedokončené zkoušce.
        for key in [MainWindowKeys.hidesTree, MainWindowKeys.treeWidth, OpeningPlace.key, FolderState.key] { AppDefaults.store.removeObject(forKey: key) }
        for window in NSApp.windows { window.setFrameOrigin(corner) }
        // Na zamčeném Macu systém okno po spuštění neotevře.
        try? await Task.sleep(for: .seconds(1))
        if app.tabWindows.main == nil { app.lockScreen?.openLibrary() }
        for _ in 0..<100 where app.tabWindows.main == nil { try? await Task.sleep(for: .milliseconds(20)) }
        app.tabWindows.main?.setFrameOrigin(corner)
        guard let main = app.tabWindows.main else { return check("hlavní okno", false) }
        do {
            await snapshot("prazdny", LibraryView(), app, size: NSSize(width: 1000, height: 640))
            try damage(app)
            app.becameMain(main)
            await check("upozornění je u prázdné knihovny jen jednou") { TestSupport.shownWarnings == 1 }
            save("prazdny-upozorneni", main)
            try repair(app)
            let demo = try await Demo(app)
            checkPlans(demo, app)
            pretendKey(main)
            await checkDragging(demo, app, in: main)
            await checkSelection(demo, app)
            await checkLock(demo, app)
            // Mezitím se jako hlavní hlásila okna zkoušky.
            app.becameMain(main)
            await checkMainWindow(demo, app, main)
            await checkTabs(demo, app, main)
            await checkClosing(demo, app, main)
            try await screens(demo, app)
            try await checkBigLibrary(app, main)
        } catch { check("příprava: \(error)", false) }
    }

    // MARK: - Poškozený soubor

    private static let damaged = TestSupport.dataDirectory.map { $0.appending(path: "Profiles/\(UUID().uuidString).json") }

    private static func damage(_ app: AppModel) throws {
        guard let damaged else { return }
        try FileManager.default.createDirectory(at: damaged.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data("tohle není JSON".utf8).write(to: damaged)
        app.profiles.reload()
    }

    private static func repair(_ app: AppModel) throws {
        if let damaged { try FileManager.default.removeItem(at: damaged) }
        app.profiles.reload()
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
        check("složka do třetí úrovně se vejde", plan(home, .folder(demo.lab.id), 0.3)?.step == .putFolder(demo.home.id, into: demo.lab.id))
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
        checkDeepest(demo, app)
    }

    /// Pod prázdnou složku přidá další až do poslední úrovně a zase je smaže.
    private static func checkDeepest(_ demo: Demo, _ app: AppModel) {
        var added: [ConnectionFolder] = []
        while app.tree.level(of: added.last?.id ?? demo.lab.id) < ConnectionTree.deepest {
            let folder = ConnectionFolder(name: "Hluboko \(added.count + 1)", parent: added.last?.id ?? demo.lab.id)
            guard (try? app.save(folder)) != nil else { break }
            added.append(folder)
        }
        defer { for folder in added.reversed() { app.delete(folder) } }
        let tree = app.tree, shown = ShownFolder.list(tree, collapsed: []), home = demo.home.id
        guard let last = added.last?.id else { return check("hluboké složky", false) }
        check("poslední úroveň", tree.level(of: last) == ConnectionTree.deepest && shown.flatMap(\.rows).map(\.level).max() == ConnectionTree.deepest + 1)
        check("složka do poslední úrovně se nevejde", DropPlan.make(.folder(home), over: .folder(last), at: 0.3, shown: shown, in: tree)
            == DropPlan(step: .placeFolder(home, .before(last)), mark: .above(.folder(last)), level: ConnectionTree.deepest))
        check("složka pod poslední úroveň ne", DropPlan.make(.folder(home), over: .empty(last), at: 0.3, shown: shown, in: tree) == nil)
    }

    // MARK: - Tažení v okně

    /// Myš se nepohne: okno dostane vlastní události, kterými tažení začne. Nad seznamem se pak posune a pustí stejným rozhraním,
    /// jaké používá systém.
    private static func checkDragging(_ demo: Demo, _ app: AppModel, in window: NSWindow) async {
        print("Tažení v okně:")
        window.setFrame(NSRect(origin: corner, size: NSSize(width: 1000, height: 640)), display: true)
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
                mouse(.leftMouseDragged, NSPoint(x: start.x + CGFloat(step * 3), y: start.y), window)
            }
            // Zpátky na svém řádku, jinak by ji systém opravdu pustil jinam.
            mouse(.leftMouseUp, start, window)
            try? await Task.sleep(for: .seconds(1))
        }
        guard let first = frame(.profile(demo.loose.id)), let target = frame(.profile(demo.database.id)) else { return check("řádky v okně", false) }
        await pull(first)
        check("tažení myší začalo", TestSupport.draggedRow(in: window) == demo.loose.id)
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
        check("tažení složky začalo", TestSupport.draggedRow(in: window) == demo.home.id)
        info.point = NSPoint(x: target.midX, y: 90)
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
        let window = host(LibraryView(), app, size: NSSize(width: 1000, height: 640))
        await pause()
        check("po otevření má klávesy strom, ne hledání", !(window.firstResponder is NSText))
        let notebook = ListRow.profile(demo.notebook.id)
        await click(notebook, 1, in: window)
        check("jeden klik jen vybere", TestSupport.selectedRow == notebook && opened.isEmpty)
        save("vybrany", window)
        await click(notebook, 2, in: window)
        check("dvojklik otevře, a jen jednou", opened == [demo.notebook.id])
        await press(.enter, in: window)
        check("Enter otevře vybraný", opened == [demo.notebook.id, demo.notebook.id])
        await press(.down, in: window)
        check("šipka dolů jde na další řádek", TestSupport.selectedRow == .profile(demo.loose.id))
        await press(.up, in: window)
        await press(.left, in: window)
        check("šipka vlevo jde na složku", TestSupport.selectedRow == .folder(demo.company.id))
        await press(.left, in: window)
        check("podruhé ji sbalí", TestSupport.rowFrame(notebook, in: window) == nil)
        await press(.right, in: window)
        check("šipka vpravo ji rozbalí", TestSupport.rowFrame(notebook, in: window) != nil)
        let home = ListRow.folder(demo.home.id)
        func isCollapsed() -> Bool { TestSupport.rowFrame(.profile(demo.mac.id), in: window) == nil }
        await click(home, 1, in: window)
        check("jeden klik složku jen vybere", TestSupport.selectedRow == home && !isCollapsed())
        await click(home, 2, in: window)
        check("dvojklik ji sbalí", isCollapsed() && opened.count == 2)
        await click(notebook, 1, in: window)
        await click(home, 1, at: 10, in: window)
        check("šipka na řádku ji rozbalí a nevybere", !isCollapsed() && TestSupport.selectedRow == notebook)
        discard(window)

        // Výsledky jsou podle názvu: Databáze, Web.
        let search = host(LibraryView(query: "servery"), app, size: NSSize(width: 800, height: 500))
        await pause()
        await press(.enter, in: search)
        check("Enter otevře první výsledek", opened.last == demo.database.id && opened.count == 3)
        await press(.down, in: search)
        await press(.enter, in: search)
        check("šipka vybere další výsledek", opened.last == demo.web.id && opened.count == 4)
        discard(search)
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

        let window = host(LibraryView(), app, size: NSSize(width: 800, height: 500))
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
        let late = host(LibraryView(), app, size: NSSize(width: 800, height: 500)), sheet = NSPanel(contentRect: .init(x: 0, y: 0, width: 200, height: 100), styleMask: .titled, backing: .buffered, defer: false)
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
        for window in [late, window] { discard(window) }
        for id in [demo.database.id, demo.web.id] { app.closeSession(id) }
        check("zámek jde vypnout", await app.changeLock(LockOptions()) == .verified && !app.lock.options.isOn)
        TestSupport.owner = nil
    }

    // MARK: - Hlavní okno

    private static func pause() async { try? await Task.sleep(for: .milliseconds(700)) }

    /// Totéž, ale počká i na konec animace.
    private static func check(_ what: String, soon passed: () -> Bool) async {
        for _ in 0..<60 where !passed() { try? await Task.sleep(for: .milliseconds(50)) }
        check(what, passed())
    }

    /// Zobrazení relace, které je v okně vidět.
    private static func surface(in window: NSWindow?) -> NSView? {
        func find(_ view: NSView) -> NSView? { view is SurfaceContainer ? view.subviews.first : view.subviews.lazy.compactMap(find).first }
        return window?.contentView.flatMap(find)
    }

    /// Strom, záložky a klávesy v hlavním okně. Relace se nikam nepřipojují.
    private static func checkMainWindow(_ demo: Demo, _ app: AppModel, _ window: NSWindow) async {
        print("Hlavní okno:")
        var opened: [UUID] = [], showsOpened = false
        TestSupport.open = {
            opened.append($0.id)
            if showsOpened { app.show(.session($0.id)) }
        }
        TestSupport.usesExampleFiles = true
        defer { (TestSupport.open, TestSupport.usesExampleFiles) = (nil, false) }
        let database = SessionTab.session(demo.database.id), mac = SessionTab.session(demo.mac.id), files = SessionTab.files(demo.database.id)
        func center(_ tab: SessionTab) -> NSPoint? { tabCenter(tab, in: window) }
        func treeWidth() -> CGFloat? { TestSupport.rowFrame(.folder(demo.home.id), in: window)?.width }
        await pause()
        let standard = treeWidth() ?? 0
        for width in [760.0, 1400, 1000] {
            window.setFrame(NSRect(origin: corner, size: NSSize(width: width, height: 640)), display: true)
            await pause()
            check("šířka stromu se s oknem \(Int(width)) nemění", standard > 200 && treeWidth() == standard)
        }
        for (distance, width) in [(300.0, 420.0), (-400, 180), (70, 250)] {
            let edge = NSPoint(x: AppDefaults.store.object(forKey: MainWindowKeys.treeWidth) as? Double ?? MainWindowKeys.standardWidth, y: 300)
            mouse(.leftMouseDown, edge, window)
            for step in 1...10 {
                try? await Task.sleep(for: .milliseconds(20))
                mouse(.leftMouseDragged, NSPoint(x: edge.x + distance * CGFloat(step) / 10, y: edge.y), window)
            }
            mouse(.leftMouseUp, NSPoint(x: edge.x + distance, y: edge.y), window)
            await check("tažením za hranu je panel široký \(Int(width))") { AppDefaults.store.double(forKey: MainWindowKeys.treeWidth) == width && treeWidth() == standard + width - 250 }
        }
        check("nejmenší okno je 760 × 480", window.minSize == NSSize(width: 760, height: 480))
        for tab in [database, mac] {
            _ = app.session(for: tab.connection)
            app.show(tab)
        }
        await pause()
        check("nové připojení se otevře v záložce", app.tabs.docked == [database, mac] && app.tabs.active == mac && surface(in: window) != nil)
        check("a dostane klávesy", surface(in: window) != nil && window.focusedSurface === surface(in: window))

        await click(.profile(demo.database.id), 1, in: window)
        check("klik na otevřené přepne na jeho záložku", app.tabs.active == database && opened.isEmpty)
        check("klávesy má obsah záložky", window.focusedSurface != nil && window.focusedSurface === surface(in: window))
        save("okno-terminal", window)
        showsOpened = true
        await click(.profile(demo.database.id), 2, in: window)
        check("po dvojkliku na otevřené je má dál", opened == [demo.database.id] && app.tabs.active == database && window.focusedSurface != nil && window.focusedSurface === surface(in: window))
        await search("", in: window, app)
        await press(.escape, in: window)
        check("po hledání je má strom", window.focusedSurface == nil && !(window.firstResponder is NSText))
        await press(.enter, in: window)
        check("Enter na otevřeném je dá relaci", opened.count == 2 && window.focusedSurface != nil && window.focusedSurface === surface(in: window))
        (opened, showsOpened) = ([], false)
        await checkRenewal(demo, app, window)
        await click(.profile(demo.notebook.id), 1, in: window)
        check("klik na zavřené ukáže Přehled", app.tabs.active == nil && TestSupport.selectedRow == .profile(demo.notebook.id) && opened.isEmpty)
        check("klávesy zůstanou ve stromu", window.focusedSurface == nil)
        await press(.up, in: window)
        await press(.up, in: window)
        check("šipka na otevřeném ukáže jeho záložku", TestSupport.selectedRow == .profile(demo.database.id) && app.tabs.active == database && surface(in: window) != nil)
        check("a klávesy nechá stromu", window.focusedSurface == nil)
        await press(.up, in: window)
        check("šipka na složce ukáže Přehled", TestSupport.selectedRow == .folder(demo.lab.id) && app.tabs.active == nil && window.focusedSurface == nil)
        await press(.down, in: window)
        check("šipka zpátky ji ukáže bez kláves", app.tabs.active == database && surface(in: window) != nil && window.focusedSurface == nil)
        if let point = center(database) { await click(point, in: window) }
        check("klik na záložku, která už vidět je, jí je dá", app.tabs.active == database && window.focusedSurface != nil && window.focusedSurface === surface(in: window))
        let tab = NSEvent.keyEvent(
            with: .keyDown, location: .zero, modifierFlags: .control, timestamp: 0, windowNumber: window.windowNumber, context: nil, characters: "\t", charactersIgnoringModifiers: "\t", isARepeat: false, keyCode: 48
        )
        TabCommands.step(app, forward: true, by: tab, in: window)
        check("Control+Tab z nepřipojené relace přepne", app.tabs.active == mac)
        await checkConnecting(demo, app, window)
        app.select(database)
        await pause()
        await click(.folder(demo.servers.id), 1, in: window)
        check("klik na složku ukáže její obsah", app.tabs.active == nil && TestSupport.selectedRow == .folder(demo.servers.id))

        // Tabulka: první řádek je podsložka Zkušební, pod ní Databáze.
        if let table = overview(in: window) {
            check("přehled ukazuje obsah složky", table.numberOfRows == 3)
            func row(_ index: Int) -> NSPoint { table.convert(NSPoint(x: 60, y: table.rect(ofRow: index).midY), to: nil) }
            await click(row(1), 2, in: window)
            check("dvojklik v přehledu připojí", opened == [demo.database.id])
            window.makeFirstResponder(table)
            await press(.enter, in: window)
            check("Enter v přehledu připojí, a jen jednou", opened == [demo.database.id, demo.database.id])
            await click(row(0), 2, in: window)
            check("dvojklik na složku ji otevře", TestSupport.selectedRow == .folder(demo.lab.id))
            // Z Oblíbených se dá cestou vrátit na nejvyšší úroveň.
            await click(.favoritesHeader, 1, in: window)
            check("přehled ukazuje oblíbené", TestSupport.selectedRow == .favoritesHeader)
            save("okno-oblibene", window)
            let area = table.enclosingScrollView.map { $0.convert($0.bounds, to: nil) } ?? .zero
            await click(NSPoint(x: area.minX + 30, y: area.maxY + 20), 1, in: window)
            check("krok Připojení nad nimi vrátí kořen", TestSupport.selectedRow == nil)
        } else { check("tabulka přehledu", false) }

        // Hledání výběr drží na výsledku. Přehled vedle ukazuje jeho složku, i když hledání skončí.
        await click(.folder(demo.home.id), 1, in: window)
        await search("firma web", in: window, app)
        check("hledání vybere první výsledek a ukáže jeho složku", TestSupport.selectedRow == .profile(demo.web.id) && overview(in: window)?.numberOfRows == 3)
        await press(.escape, in: window)
        check("po hledání výběr zůstane", TestSupport.selectedRow == .profile(demo.web.id) && overview(in: window)?.numberOfRows == 3)
        await click(.folder(demo.home.id), 1, in: window)
        await search("tohle tu není", in: window, app)
        await press(.escape, in: window)
        check("hledání bez výsledku ho nechá být", TestSupport.selectedRow == .folder(demo.home.id) && overview(in: window)?.numberOfRows == 1)

        // Řada záložek.
        app.files(for: demo.database.id)?.connect()
        app.show(files)
        await pause()
        check("soubory jsou vedle svého terminálu", app.tabs.docked == [database, files, mac] && app.tabs.active == files)
        check("klávesy mají soubory", window.firstResponder is NSTableView)
        save("okno-zalozka-soubory", window)
        if let from = center(mac), let to = center(database) {
            await click(from, in: window)
            check("klik na záložku přepne", app.tabs.active == mac)
            mouse(.leftMouseDown, from, window)
            for step in 1...20 {
                try? await Task.sleep(for: .milliseconds(30))
                mouse(.leftMouseDragged, NSPoint(x: from.x + (to.x - 20 - from.x) * CGFloat(step) / 20, y: from.y), window)
            }
            mouse(.leftMouseUp, NSPoint(x: to.x - 20, y: from.y), window)
            await pause()
            check("tažením se záložka přesune", app.tabs.docked == [mac, database, files] && app.tabs.active == mac)
        } else { check("záložky v okně", false) }
        app.selectNextTab()
        check("další záložka", app.tabs.active == database)

        // Panel a celá obrazovka.
        app.select(mac)
        await pause()
        let full = window.contentLayoutRect.size, before = surface(in: window)?.frame.width ?? 0
        check("vedle stromu je místo na obsah", before > 0 && before < full.width - 170)
        do { try damage(app) } catch { check("poškozený soubor", false) }
        app.select(nil)
        await check("upozornění je nad stromem") { TestSupport.shownWarnings == 1 }
        AppDefaults.store.set(true, forKey: MainWindowKeys.hidesTree)
        await pause()
        await check("bez stromu je nad Přehledem") { TestSupport.shownWarnings == 1 }
        save("okno-upozorneni", window)
        do { try repair(app) } catch { check("opravený soubor", false) }
        app.select(mac)
        await pause()
        await check("sbalený strom nic nezabírá") { surface(in: window)?.frame.width == full.width }
        save("okno-sbaleny-strom", window)
        NotificationCenter.default.post(name: TestSupport.fullScreen, object: true)
        await pause()
        await check("přes celou obrazovku je jen obsah relace") { surface(in: window)?.frame.size == full }
        app.libraryRequest = .search
        await pause()
        check("okno přitom zůstalo stejně velké", window.contentLayoutRect.size == full)
        await check("hledání se vrátí ke stromu") { app.tabs.active == nil && !AppDefaults.store.bool(forKey: MainWindowKeys.hidesTree) && window.firstResponder is NSText }
        app.select(mac)
        await pause()
        await check("bez sbaleného stromu taky") { surface(in: window)?.frame.size == full }
        NotificationCenter.default.post(name: TestSupport.fullScreen, object: false)
        await pause()
        await check("po návratu je všechno zpátky") { surface(in: window)?.frame.width == before && !AppDefaults.store.bool(forKey: MainWindowKeys.hidesTree) }

        // Snímky s několika záložkami, i v nejmenším okně.
        for profile in [demo.web, demo.notebook, demo.loose] {
            _ = app.session(for: profile.id)
            app.show(.session(profile.id))
        }
        app.session(for: demo.web.id)?.notice = "Zkouška"
        await click(.folder(demo.servers.id), 1, in: window)
        await check("klik ve znovu zobrazeném stromu platí") { TestSupport.selectedRow == .folder(demo.servers.id) && app.tabs.active == nil }
        await press(.up, in: window)
        check("i šipka v něm", TestSupport.selectedRow == .folder(demo.company.id))
        app.libraryRequest = .search
        await pause()
        await click(.folder(demo.servers.id), 1, in: window)
        check("klik platí i z hledání", TestSupport.selectedRow == .folder(demo.servers.id))
        await press(.down, in: window)
        check("a klávesy přejdou do stromu", TestSupport.selectedRow == .folder(demo.lab.id))
        await click(.folder(demo.servers.id), 1, in: window)
        for isDark in [false, true] {
            NSApp.appearance = NSAppearance(named: isDark ? .darkAqua : .aqua)
            let suffix = isDark ? "-tmavy" : ""
            for (name, size, tab) in [("okno-prehled", NSSize(width: 1280, height: 800), nil), ("okno-relace", NSSize(width: 1280, height: 800), mac), ("okno-nejmensi", window.minSize, nil), ("okno-nejmensi-relace", window.minSize, database)] {
                window.setFrame(NSRect(origin: corner, size: size), display: true)
                app.select(tab)
                await pause()
                save(name + suffix, window)
            }
        }
        NSApp.appearance = nil
        app.select(nil)
        for (width, titles) in [(760.0, ["Název", "Adresa", "Stav"]), (1000, ["Název", "Adresa", "Účet", "Stav"]), (1280, ["Název", "Adresa", "Účet", "Druh", "Stav"]), (760, ["Název", "Adresa", "Stav"])] {
            window.setFrame(NSRect(origin: corner, size: NSSize(width: width, height: 640)), display: true)
            await pause()
            let table = overview(in: window), columns = table?.tableColumns.filter { !$0.isHidden } ?? []
            check("sloupce přehledu v okně \(Int(width)) se vejdou", columns.map(\.title) == titles && (table?.frame.width ?? .infinity) <= (table?.enclosingScrollView?.contentView.bounds.width ?? 0) + 1)
        }
        window.setFrame(NSRect(origin: corner, size: NSSize(width: 1000, height: 640)), display: true)
        app.closeTabs()
        await pause()
        await check("zavření všech záložek relace ukončí") { app.sessions.isEmpty && app.files.isEmpty && app.tabs.all.isEmpty }
    }

    /// Když relaci vymění změna údajů, třeba z jiného zařízení, klávesy zůstanou, kde jsou.
    private static func checkRenewal(_ demo: Demo, _ app: AppModel, _ window: NSWindow) async {
        func change(_ host: String) async -> Bool {
            let old = app.sessions[demo.database.id]
            guard var profile = app.profiles[demo.database.id] else { return false }
            profile.host = host
            do { try app.save(profile) } catch { return false }
            await pause()
            return app.sessions[demo.database.id] !== old && surface(in: window) != nil
        }
        let changed = await change("db2.example")
        check("vyměněná relace klávesy převezme", changed && window.focusedSurface != nil && window.focusedSurface === surface(in: window))
        await search("we", in: window, app)
        let changedAgain = await change(demo.database.host)
        check("a z hledání je nevezme", changedAgain && window.firstResponder is NSText)
        await press(.escape, in: window)
    }

    /// Kam v řadě kliknout na záložku, mimo její křížek.
    private static func tabCenter(_ tab: SessionTab, in window: NSWindow) -> NSPoint? {
        guard let frame = TestSupport.tabFrames[tab], let content = window.contentView else { return nil }
        return NSPoint(x: frame.midX - 20, y: content.bounds.height - frame.midY)
    }

    /// Obsah ukázaný šipkou klávesy nemá, dokud si o ně uživatel neřekne tlačítkem Připojit. Připojuje se k sobě na port, kde nikdo není.
    private static func checkConnecting(_ demo: Demo, _ app: AppModel, _ window: NSWindow) async {
        guard let original = app.profiles[demo.database.id] else { return check("připojení k sobě", false) }
        var local = original
        (local.host, local.port) = ("127.0.0.1", 9)
        do { try app.save(local) } catch { return check("připojení k sobě", false) }
        await pause()
        await click(.folder(demo.lab.id), 1, in: window)
        await press(.down, in: window)
        check("před připojením má klávesy strom", app.tabs.active == .session(local.id) && surface(in: window) != nil && window.focusedSurface == nil)
        // Karta se stavem je uprostřed a její první tlačítko skoro přesně v půlce.
        if let view = surface(in: window) { await click(view.convert(NSPoint(x: view.bounds.midX, y: view.bounds.midY), to: nil), in: window) }
        check("tlačítko Připojit je dá relaci", app.sessions[local.id].map { $0.phase != .idle } == true && window.focusedSurface != nil && window.focusedSurface === surface(in: window))
        await check("bez serveru se spojení nepovede") { if case .failed = app.sessions[local.id]?.phase { true } else { false } }
        do { try app.save(original) } catch { check("původní připojení", false) }
        await pause()
    }

    /// Napíše do hledání ve stromu.
    private static func search(_ text: String, in window: NSWindow, _ app: AppModel) async {
        app.libraryRequest = .search
        await pause()
        guard let field = window.firstResponder as? NSTextView else { return check("pole hledání", false) }
        if !text.isEmpty { field.insertText(text, replacementRange: NSRange(location: NSNotFound, length: 0)) }
        await pause()
    }

    /// Tabulka Přehledu.
    private static func overview(in window: NSWindow) -> NSTableView? { tables(window.contentView).first { $0.tableColumns.contains { $0.title == "Adresa" } } }

    private static func tables(_ view: NSView?) -> [NSTableView] {
        guard let view else { return [] }
        return (view as? NSTableView).map { [$0] } ?? view.subviews.flatMap(tables)
    }

    // MARK: - Záložky a okna

    /// Relace patří aplikaci: přesun mezi oknem a záložkou ji nechá být, ukončí ji až zavření. Nikam se nepřipojuje.
    private static func checkTabs(_ demo: Demo, _ app: AppModel, _ main: NSWindow) async {
        print("Záložky a okna:")
        let known = NSApp.windows.filter { $0 !== main }
        /// Vlastní okna relací.
        func opened() -> [NSWindow] { NSApp.windows.filter { $0.isVisible && $0.level == .normal && $0 !== main && !known.contains($0) } }
        func pause() async {
            for _ in 0..<100 {
                for window in opened() where window.frame.origin.x > corner.x / 2 { window.setFrameOrigin(corner) }
                try? await Task.sleep(for: .milliseconds(10))
            }
        }
        // Volba v Nastavení.
        AppDefaults.store.set(OpeningPlace.window.rawValue, forKey: OpeningPlace.key)
        for profile in [demo.database, demo.mac] {
            let tab = SessionTab.session(profile.id), session = app.session(for: profile.id)
            app.show(tab)
            app.show(tab)
            await pause()
            let first = opened()
            guard first.count == 1, let view = surface(in: first[0]) else { return check("\(profile.name) má okno", false) }
            check("\(profile.name) má jedno okno a sama se nepřipojuje", app.tabs.place(of: tab) == .window && session?.phase == .idle)
            save("okno-\(profile.kind.rawValue)", first[0])

            app.attach(tab)
            await pause()
            check("po přesunu do záložky se okno zavřelo", !first[0].isVisible && opened().isEmpty)
            check("a relace běží dál", app.sessions[profile.id] === session && app.tabs.active == tab && surface(in: main) === view)
            app.select(nil)
            await pause()
            check("schovaná nikde není vidět", view.window == nil && app.sessions[profile.id] === session && (session as? SessionModel)?.isShown != true)

            app.detach(tab)
            await pause()
            guard let second = opened().first else { return check("záložka zpátky v okně", false) }
            check("záložka zpátky v okně", app.tabs.docked.isEmpty && surface(in: second) === view && app.sessions[profile.id] === session)
            // Hned za sebou: staré okno ještě mizí a nové se teprve otevírá.
            app.attach(tab)
            app.detach(tab)
            await pause()
            guard let third = opened().first else { return check("rychle tam a zpátky", false) }
            check("rychle tam a zpátky", third !== second && opened().count == 1 && surface(in: third) === view && app.sessions[profile.id] === session)
            third.performClose(nil)
            await pause()
            check("zavření okna relaci ukončí", opened().isEmpty && main.isVisible && app.sessions[profile.id] == nil && app.tabs.all.isEmpty)
        }

        // Soubory Macu končí s jeho relací, i když mají jiné okno.
        let mac = app.session(for: demo.mac.id)
        for tab in [SessionTab.session(demo.mac.id), .macFiles(demo.mac.id)] { app.show(tab) }
        await pause()
        check("soubory Macu mají svoje okno", opened().count == 2)
        if let window = opened().first(where: { $0.title == "Soubory" }) { save("okno-soubory-mac", window) }
        opened().first { $0.title == "Soubory" }?.performClose(nil)
        await pause()
        check("jejich zavření relaci nechá", opened().count == 1 && app.sessions[demo.mac.id] === mac && app.tabs.all == [.session(demo.mac.id)])
        app.show(.macFiles(demo.mac.id))
        await pause()
        app.closeSession(demo.mac.id)
        await pause()
        check("s relací se zavřou obě okna", opened().isEmpty && app.tabs.all.isEmpty)

        TestSupport.usesExampleFiles = true
        defer { TestSupport.usesExampleFiles = false }
        let tab = SessionTab.files(demo.database.id)
        app.files(for: demo.database.id)?.connect()
        app.show(tab)
        await pause()
        guard let files = app.files[demo.database.id], let file = files.files.first(where: { $0.kind == .file }) else { return check("okno Soubory", false) }
        files.selection = [file.id]
        if let window = opened().first { save("okno-soubory", window) }
        app.attach(tab)
        await pause()
        check("soubory v záložce mají spojení i výběr", app.files[demo.database.id] === files && files.phase == .connected && files.selection == [file.id] && opened().isEmpty)
        TabCommands.close(app, in: main)
        await pause()
        check("zavřená záložka je ukončí, okno zůstane", main.isVisible && app.files[demo.database.id] == nil && app.tabs.active == nil && files.phase == .idle)
        AppDefaults.store.removeObject(forKey: OpeningPlace.key)
    }

    // MARK: - Zavírání hlavního okna

    private static func checkClosing(_ demo: Demo, _ app: AppModel, _ main: NSWindow) async {
        print("Zavírání hlavního okna:")
        TestSupport.usesExampleFiles = true
        defer { TestSupport.usesExampleFiles = false }
        let tab = SessionTab.files(demo.database.id), other = SessionTab.session(demo.mac.id)
        func open() async -> FilesModel? {
            let files = app.files(for: demo.database.id)
            files?.connect()
            app.show(tab)
            await pause()
            return files
        }
        /// Zmáčkne tlačítko v otázce.
        func answer(_ title: String, in window: NSWindow) async {
            func find(_ view: NSView) -> NSButton? { (view as? NSButton).flatMap { $0.title == title ? $0 : nil } ?? view.subviews.lazy.compactMap(find).first }
            guard let button = window.attachedSheet?.contentView.flatMap(find) else { return check("tlačítko \(title)", false) }
            button.performClick(nil)
            await pause()
        }
        // Přenos, který nikdy neskončí: z roury nic nepřijde.
        guard let files = await open() else { return check("soubory v záložce", false) }
        await click(.folder(demo.lab.id), 1, in: main)
        await press(.down, in: main)
        check("soubory ukázané šipkou klávesy nemají", app.tabs.active == tab && !(main.firstResponder is NSTableView))
        if let point = tabCenter(tab, in: main) { await click(point, in: main) }
        check("klik na jejich záložku jim je dá", app.tabs.active == tab && main.firstResponder is NSTableView)
        let pipe = FileManager.default.temporaryDirectory.appending(path: "roura-\(UUID().uuidString)")
        mkfifo(pipe.path, 0o600)
        defer { try? FileManager.default.removeItem(at: pipe) }
        files.upload([pipe])
        await pause()
        app.requestClose(tab)
        await pause()
        check("křížek se na běžící přenos zeptá", files.transfers.isActive && app.tabs.active == tab && main.attachedSheet != nil)
        if let sheet = main.attachedSheet { save("otazka-prenos", sheet) }
        await answer("Nechat otevřené", in: main)
        check("nechat otevřené záložku nechá", main.attachedSheet == nil && app.files[demo.database.id] === files && files.transfers.isActive)
        // Z hlavní smyčky, jako z nabídky. Kdyby se nezeptalo, zkouška tady skončí.
        print("  ukončení aplikace s přenosem…")
        RunLoop.main.perform { MainActor.assumeIsolated { NSApp.terminate(nil) } }
        await check("ukončení aplikace se na přenos zeptá") { main.attachedSheet != nil }
        await answer("Zrušit", in: main)
        check("zrušené ukončení přenos nechá", main.attachedSheet == nil && files.transfers.isActive)
        app.requestClose(tab)
        await pause()
        await answer(EndingTransfers.confirmation, in: main)
        check("potvrzení ji zavře", app.tabs.all.isEmpty && app.files.isEmpty && main.attachedSheet == nil)
        // Otevření roury čeká na druhou stranu.
        if case let end = Darwin.open(pipe.path, O_WRONLY | O_NONBLOCK), end >= 0 { Darwin.close(end) }

        _ = app.session(for: demo.mac.id)
        app.show(other)
        app.select(nil)
        TabCommands.close(app, in: main)
        await pause()
        check("na Přehledu se bez spojení zavře hned okno", !main.isVisible && app.tabs.all.isEmpty && app.sessions.isEmpty)
        // Znovu otevřené okno má nový obsah a starý může žít dál. Tlačítko přesto musí zavřít, a jen jednou.
        for _ in 0..<2 {
            app.lockScreen?.openLibrary()
            await pause()
            guard let window = app.tabWindows.main, window.isVisible else { return check("hlavní okno jde znovu otevřít", false) }
            print("  znovu otevřené je", window === main ? "totéž okno" : "nové okno")
            window.setFrameOrigin(corner)
            NotificationCenter.default.post(name: NSWindow.didBecomeKeyNotification, object: window)
            window.standardWindowButton(.closeButton)?.performClick(nil)
            await pause()
            check("bez spojení ho zavírací tlačítko zavře", !window.isVisible)
        }
        _ = app.session(for: demo.mac.id)
        app.show(other, in: .window)
        guard let second = await open() else { return check("soubory v záložce", false) }
        for window in NSApp.windows where window.isVisible && window.frame.origin.x > corner.x / 2 && window.level == .normal { window.setFrameOrigin(corner) }
        guard let window = app.tabWindows.main, window.isVisible else { return check("záložka hlavní okno zase otevře", false) }
        check("záložka hlavní okno zase otevře", app.tabs.active == tab && second.phase == .connected)
        window.standardWindowButton(.closeButton)?.performClick(nil)
        await pause()
        check("se spojením se zeptá", window.isVisible && window.attachedSheet != nil && app.closingQuestion == .window(1))
        if let sheet = window.attachedSheet { save("otazka-okno", sheet) }
        await answer("Zrušit", in: window)
        check("zrušení všechno nechá", window.isVisible && window.attachedSheet == nil && second.phase == .connected)
        app.select(nil)
        TabCommands.close(app, in: window)
        await pause()
        await answer("Odpojit", in: window)
        check("odpojení zavře okno i záložky", !window.isVisible && app.files.isEmpty && second.phase == .idle)
        check("vlastní okno běží dál", app.tabs.all == [other] && app.sessions[demo.mac.id] != nil)
        app.close(other)
        await pause()
    }

    /// - Parameter x: Jak daleko od začátku řádku. Nil je uprostřed.
    private static func click(_ row: ListRow, _ count: Int, at x: CGFloat? = nil, in window: NSWindow) async {
        guard let frame = TestSupport.rowFrame(row, in: window), let content = window.contentView else { return check("řádek \(row) v okně", false) }
        await click(NSPoint(x: x.map { frame.minX + $0 } ?? frame.midX, y: content.bounds.height - frame.midY), count, in: window)
    }

    private static func click(_ point: NSPoint, _ count: Int = 1, in window: NSWindow) async {
        for number in 1...count {
            mouse(.leftMouseDown, point, window, clicks: number)
            try? await Task.sleep(for: .milliseconds(40))
            mouse(.leftMouseUp, point, window, clicks: number)
            try? await Task.sleep(for: .milliseconds(60))
        }
        try? await Task.sleep(for: .milliseconds(400))
    }

    private enum Key {
        case up, down, left, right, enter, escape

        var event: (code: UInt16, text: String) {
            switch self {
            case .up: (126, "\u{F700}")
            case .down: (125, "\u{F701}")
            case .left: (123, "\u{F702}")
            case .right: (124, "\u{F703}")
            case .enter: (36, "\r")
            case .escape: (53, "\u{1B}")
            }
        }
    }

    private static func press(_ key: Key, in window: NSWindow) async {
        let (code, text) = key.event
        for type in [NSEvent.EventType.keyDown, .keyUp] {
            guard let event = NSEvent.keyEvent(
                with: type, location: .zero, modifierFlags: code > 120 ? [.function, .numericPad] : [], timestamp: ProcessInfo.processInfo.systemUptime,
                windowNumber: window.windowNumber, context: nil, characters: text, charactersIgnoringModifiers: text, isARepeat: false, keyCode: code
            ) else { continue }
            window.sendEvent(event)
        }
        try? await Task.sleep(for: .milliseconds(400))
    }

    /// Skutečné okno aplikace o sobě začne tvrdit, že je v popředí. Zkouška mu ho nedá, aby nikoho nerušila.
    private static func pretendKey(_ window: NSWindow) {
        for name in ["isKeyWindow", "isMainWindow"] {
            let selector = NSSelectorFromString(name)
            guard let method = class_getInstanceMethod(NSWindow.self, selector) else { return check("okno v popředí", false) }
            typealias Original = @convention(c) (NSWindow, Selector) -> Bool
            let original = unsafeBitCast(method_getImplementation(method), to: Original.self)
            let answer: @convention(block) (NSWindow) -> Bool = { [weak window] in $0 === window || original($0, selector) }
            method_setImplementation(method, imp_implementationWithBlock(answer))
        }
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
        let list = NSSize(width: 1000, height: 640)
        await snapshot("seznam", LibraryView(), app, size: list)
        AppDefaults.store.set(true, forKey: "onlyFavorites")
        await snapshot("jen-oblibene", LibraryView(), app, size: NSSize(width: 800, height: 500))
        AppDefaults.store.removeObject(forKey: "onlyFavorites")
        // Vlastní vzhled, odkaz na web, tmux a neověřovaný server. Dřív by zkouškám tažení přidaly řádky.
        var link = ConnectionProfile(kind: .web, name: "Disk v síti", folder: demo.home.id, url: "https://nas.example:5001"), terminal = demo.database, desktop = demo.notebook
        (link.knownIcon, link.knownColor) = (.storage, .orange)
        (terminal.tmux, terminal.skipsServerCheck, terminal.knownColor) = ("prace", true, .purple)
        (desktop.skipsServerCheck, desktop.knownIcon) = (true, .laptop)
        for profile in [link, terminal, desktop] { try app.save(profile) }
        await snapshot("seznam-se-vzhledem", LibraryView(), app, size: list)
        await snapshot("hledani", LibraryView(query: "example firma"), app, size: NSSize(width: 800, height: 500))
        await snapshot("hledani-adresa", LibraryView(query: "jana@novy.example"), app, size: NSSize(width: 800, height: 500))
        await snapshot("hledani-nic", LibraryView(query: "tohle tu není"), app, size: NSSize(width: 800, height: 500))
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
        discard(low)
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

    /// Zavřené okno by svůj obsah dál překreslovalo a hlásilo zkoušce místo hlavního.
    private static func discard(_ window: NSWindow) {
        window.close()
        window.contentViewController = nil
    }

    private static func snapshot(_ name: String, _ view: some View, _ app: AppModel, size: NSSize? = nil, fits: Bool = false) async {
        for isDark in [false, true] {
            let window = host(view, app, size: size, isDark: isDark)
            try? await Task.sleep(for: .milliseconds(900))
            if size == nil, let content = window.contentView { window.setContentSize(content.fittingSize) }
            try? await Task.sleep(for: .milliseconds(200))
            if fits, !isDark {
                let scrolls = scrollViews(window.contentView).compactMap { scroll in scroll.documentView.map { $0.frame.height - scroll.contentView.bounds.height } }
                check("\(name) se vejde bez posouvání, výška \(Int(window.frame.height))", scrolls.allSatisfy { $0 <= 1 } && window.frame.height < 800)
            }
            save(name + (isDark ? "-tmavy" : ""), window)
            discard(window)
        }
    }

    // MARK: - Velký seznam

    /// 2000 připojení a 500 složek. Nezáleží na rychlosti počítače: strom se smí sestavit jen párkrát, ne pro každý řádek.
    private static func checkBigLibrary(_ app: AppModel, _ window: NSWindow) async throws {
        print("Velký seznam:")
        var folders: [ConnectionFolder] = []
        for number in 0..<500 { folders.append(ConnectionFolder(name: "Složka \(number)", parent: number < 20 ? nil : folders[number / 4].id)) }
        try app.library.store(folders)
        try app.library.store((0..<2000).map { ConnectionProfile(kind: .ssh, name: "Server \($0)", host: "s\($0).example", username: "admin", folder: folders[$0 % 500].id) })
        app.lockScreen?.openLibrary()
        await pause()
        // Mezitím se jako hlavní hlásila okna zkoušky.
        app.becameMain(window)
        window.setFrame(NSRect(origin: corner, size: NSSize(width: 1000, height: 800)), display: true)
        try? await Task.sleep(for: .seconds(3))
        /// Nejdelší zdržení hlavního vlákna a kolikrát se strom sestavil.
        func measure(_ what: String, most: Int, _ work: () async -> Void) async {
            TestSupport.treeBuilds = 0
            var worst = Duration.zero
            let watch = Task {
                var last = ContinuousClock.now
                while !Task.isCancelled {
                    try? await Task.sleep(for: .milliseconds(2))
                    let now = ContinuousClock.now
                    (worst, last) = (max(worst, now - last), now)
                }
            }
            try? await Task.sleep(for: .milliseconds(50))
            await work()
            try? await Task.sleep(for: .seconds(1))
            watch.cancel()
            print("  \(what): strom \(TestSupport.treeBuilds)×, nejdelší zdržení \(worst)")
            check("\(what) strom nestaví pro každý řádek", TestSupport.treeBuilds <= most)
        }
        await measure("hledání", most: 8) { await search("server", in: window, app) }
        await measure("další písmeno", most: 8) { (window.firstResponder as? NSTextView)?.insertText(" 1", replacementRange: NSRange(location: NSNotFound, length: 0)) }
        save("velky-hledani", window)
        await measure("šipka ve výsledcích", most: 3) { await press(.down, in: window) }
        await measure("konec hledání", most: 8) { await press(.escape, in: window) }
        await measure("šipka ve stromu", most: 3) { await press(.down, in: window) }
        await measure("sbalení složky", most: 4) { await press(.left, in: window) }
        save("velky", window)
        // Připojení bez složky je až pod všemi rozbalenými.
        let last = ConnectionProfile(kind: .ssh, name: "Zcela dole", host: "dole.example", username: "admin")
        try app.save(last)
        await search("zcela dole", in: window, app)
        await press(.escape, in: window)
        await pause()
        check("po hledání je vidět i připojení bez složky", TestSupport.selectedRow == .profile(last.id) && isShown(.profile(last.id), in: window))
        await press(.up, in: window)
        let above = TestSupport.selectedRow
        await search("tohle tu není", in: window, app)
        await press(.escape, in: window)
        await pause()
        check("a po hledání bez výsledku to, co bylo vybrané", above != nil && above != .profile(last.id) && TestSupport.selectedRow == above && above.map { isShown($0, in: window) } == true)
    }

    /// Řádek je v té části stromu, na kterou je vidět.
    private static func isShown(_ row: ListRow, in window: NSWindow) -> Bool {
        guard let frame = TestSupport.rowFrame(row, in: window), let content = window.contentView else { return false }
        let point = NSPoint(x: frame.midX, y: content.bounds.height - frame.midY)
        return scrollViews(content).contains { list in
            // Nad stromem je hledání a pod ním nástroje.
            let area = list.convert(list.bounds, to: nil), insets = list.contentInsets
            return area.minX <= point.x && point.x <= area.maxX && area.minY + insets.bottom <= point.y && point.y <= area.maxY - insets.top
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
        view.effectiveAppearance.performAsCurrentDrawingAppearance {
            view.cacheDisplay(in: view.bounds, to: image)
        }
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
