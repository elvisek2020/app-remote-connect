import XCTest

/// Seznam připojení: složky, export, import a synchronizace. Server nepotřebuje. Systémová okna pro uložení a výběr souboru
/// zastupuje soubor v aplikaci, viz TestSupport.
@MainActor
final class LibraryUITests: XCTestCase {
    private let app = XCUIApplication()
    private static let password = "Dlouhé heslo 1"

    override func setUp() async throws {
        continueAfterFailure = false
        XCUIDevice.shared.orientation = .portrait
    }

    func testFoldersAndTransfer() {
        launch()
        // Složka s ikonou a barvou.
        more("Nová složka…")
        XCTAssertFalse(app.buttons["Uložit"].isEnabled)
        type("Domácí síť", into: app.textFields["Název"])
        app.buttons["Zelená"].tap()
        app.buttons["Dům"].tap()
        XCTAssertTrue(app.buttons["Dům"].isSelected && app.buttons["Zelená"].isSelected)
        XCTAssertFalse(app.buttons["Složka"].isSelected)
        snapshot("složka")
        app.buttons["Uložit"].tap()
        XCTAssertTrue(folder("Domácí síť").waitForExistence(timeout: 5))

        // Připojení rovnou do složky.
        app.buttons["Přidat"].firstMatch.tap()
        app.buttons["Terminal / SSH"].firstMatch.tap()
        type("server.example", into: app.textFields["Adresa"])
        type("Zkušební", into: app.textFields["Název"])
        type("tester", into: app.textFields["Uživatel"])
        choose("Domácí síť")
        snapshot("připojení ve složce")
        app.buttons["Uložit"].tap()
        let row = app.staticTexts["Zkušební"].firstMatch
        XCTAssertTrue(row.waitForExistence(timeout: 5))
        XCTAssertFalse(app.staticTexts["Bez složky"].exists)

        // Sbalená složka si to pamatuje i po novém spuštění.
        folder("Domácí síť").tap()
        XCTAssertTrue(row.waitForNonExistence(timeout: 5))
        launch()
        XCTAssertTrue(folder("Domácí síť").waitForExistence(timeout: 10))
        XCTAssertFalse(row.exists)
        folder("Domácí síť").tap()
        XCTAssertTrue(row.waitForExistence(timeout: 5))

        // Přesun ven a do nové složky.
        move(row, to: "Bez složky")
        XCTAssertTrue(app.staticTexts["Bez složky"].waitForExistence(timeout: 5))
        move(row, to: "Nová složka…")
        type("Práce", into: app.textFields["Název"])
        app.buttons["Uložit"].tap()
        XCTAssertTrue(folder("Práce").waitForExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["Bez složky"].waitForNonExistence(timeout: 5))
        snapshot("dvě složky")

        // Export, smazání a import.
        export(Self.password)
        delete("Zkušební")
        deleteFolder("Práce")
        importFile(Self.password)
        XCTAssertTrue(app.staticTexts["Nová připojení: 1"].waitForExistence(timeout: 10))
        snapshot("náhled importu")
        app.buttons["Importovat"].tap()
        XCTAssertTrue(app.staticTexts["Import je hotový"].waitForExistence(timeout: 10))
        snapshot("výsledek importu")
        app.buttons["Hotovo"].tap()
        XCTAssertTrue(row.waitForExistence(timeout: 5))
        XCTAssertTrue(folder("Práce").exists)

        // Podruhé už tu všechno je.
        importFile(Self.password)
        XCTAssertTrue(app.staticTexts["Už tu jsou: 1"].waitForExistence(timeout: 10))
        XCTAssertFalse(app.buttons["Importovat"].isEnabled)
        app.buttons["Přepsat podle souboru"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Importovat"].isEnabled)
        app.buttons["Zrušit"].tap()

        delete("Zkušební")
        deleteFolder("Práce")
        deleteFolder("Domácí síť")
        XCTAssertTrue(app.staticTexts["Přidej první připojení"].waitForExistence(timeout: 5))
    }

    /// Soubor, který čtou i testy aplikace pro Windows, otevřený stejně jako ze Souborů nebo AirDropu.
    func testSampleFile() throws {
        let sample = try XCTUnwrap(Bundle(for: Self.self).url(forResource: "sample", withExtension: "remoteapps"))
        launch()
        app.open(sample)
        let secret = app.secureTextFields["Heslo k souboru"]
        XCTAssertTrue(secret.waitForExistence(timeout: 20))
        type("špatné heslo", into: secret)
        app.buttons["Otevřít"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Heslo nesouhlasí, nebo je soubor poškozený."].waitForExistence(timeout: 20))
        snapshot("špatné heslo")
        type(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 20) + "Příliš žluťoučký kůň", into: secret)
        app.buttons["Otevřít"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Nová připojení: 6"].waitForExistence(timeout: 20))
        snapshot("ukázka")
        app.buttons["Importovat"].tap()
        XCTAssertTrue(app.staticTexts["Import je hotový"].waitForExistence(timeout: 10))
        for (title, numbers) in [("Přidaná připojení", ["6"]), ("Složky", ["2"]), ("Hesla", ["5"]), ("SSH klíče", ["2", "0"])] {
            // Klíče v Klíčence simulátoru přežijí i odinstalování aplikace a podruhé se neukládají.
            let line = app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH %@", title)).firstMatch.label
            XCTAssertTrue(numbers.contains { line.hasSuffix($0) }, line)
        }
        snapshot("výsledek ukázky")
        app.buttons["Hotovo"].tap()
        XCTAssertTrue(folder("Domácí síť").waitForExistence(timeout: 5))
        XCTAssertTrue(folder("Servery").exists)
        snapshot("seznam")

        // Export i s hesly a klíči z Klíčenky: po smazání se musí vrátit.
        export(Self.password)
        delete("Mac ve sklepě")
        importFile(Self.password)
        XCTAssertTrue(app.staticTexts["Nová připojení: 1"].waitForExistence(timeout: 10))
        snapshot("část tu už je")
        app.buttons["Zrušit"].tap()
        for orientation in [UIDeviceOrientation.landscapeLeft, .portrait] {
            XCUIDevice.shared.orientation = orientation
            sleep(2)
            snapshot("seznam \(orientation.isLandscape ? "na šířku" : "na výšku")")
        }
    }

    /// Soubor otevřený během relace ji nepřeruší a počká, až ji uživatel zavře.
    func testFileOpenedDuringSession() throws {
        let sample = try XCTUnwrap(Bundle(for: Self.self).url(forResource: "sample", withExtension: "remoteapps"))
        launch()
        app.buttons["Přidat"].firstMatch.tap()
        app.buttons["VNC / Apple Sharing"].firstMatch.tap()
        // Adresa vyhrazená pro dokumentaci: nikdo na ní neodpoví a relace se dál připojuje.
        type("192.0.2.1", into: app.textFields["Adresa"])
        type("Nikdo", into: app.textFields["Název"])
        app.buttons["Uložit"].tap()
        app.staticTexts["Nikdo"].firstMatch.tap()
        let close = app.buttons.matching(NSPredicate(format: "label IN {'Zrušit', 'Zavřít'}")).firstMatch
        XCTAssertTrue(close.waitForExistence(timeout: 10))
        // app.open by aplikaci spustilo znovu. Vadný soubor relaci nesmí zavřít o nic víc než dobrý.
        let damaged = FileManager.default.temporaryDirectory.appending(path: "vadny-\(UUID().uuidString).remoteapps")
        try Data("ahoj".utf8).write(to: damaged)
        defer { try? FileManager.default.removeItem(at: damaged) }
        XCUIDevice.shared.system.open(damaged)
        XCTAssertTrue(app.staticTexts["Tohle není soubor s připojeními z RemoteApps."].waitForExistence(timeout: 10))
        XCTAssertTrue(app.staticTexts["Upozornění"].exists, "hláška patří relaci")
        app.buttons["OK"].firstMatch.tap()
        XCTAssertTrue(close.waitForExistence(timeout: 5), "relace se zavřela")
        XCTAssertFalse(app.buttons["Další možnosti"].firstMatch.isHittable)
        XCUIDevice.shared.system.open(sample)
        XCTAssertTrue(app.staticTexts["Soubor s připojeními se otevře, až relaci zavřeš."].waitForExistence(timeout: 10))
        app.buttons["OK"].firstMatch.tap()
        XCTAssertFalse(app.secureTextFields["Heslo k souboru"].exists)
        XCTAssertTrue(close.waitForExistence(timeout: 5))
        close.tap()
        XCTAssertTrue(app.secureTextFields["Heslo k souboru"].waitForExistence(timeout: 10))
        app.buttons["Zrušit"].firstMatch.tap()
        delete("Nikdo")
    }

    /// Hláška ze seznamu nesmí zavřít žádné otevřené okno a zahodit, co v něm uživatel napsal. Počká, až ho zavře sám.
    func testAnErrorDoesNotCloseAnOpenSheet() throws {
        let sample = try XCTUnwrap(Bundle(for: Self.self).url(forResource: "sample", withExtension: "remoteapps"))
        let damaged = FileManager.default.temporaryDirectory.appending(path: "vadny-\(UUID().uuidString).remoteapps")
        try Data("ahoj".utf8).write(to: damaged)
        defer { try? FileManager.default.removeItem(at: damaged) }
        _ = try separateData()
        launch()
        let message = app.staticTexts["Tohle není soubor s připojeními z RemoteApps."]
        /// Otevře vadný soubor, ověří, že okno zůstalo, a po jeho zavření i hlášku.
        func check(_ element: XCUIElement, holds value: String? = nil, close: String = "Zrušit", _ what: String) {
            XCTAssertTrue(element.waitForExistence(timeout: 10), what)
            XCUIDevice.shared.system.open(damaged)
            XCTAssertFalse(message.waitForExistence(timeout: 4), "hláška zavřela \(what)")
            XCTAssertTrue(element.exists, "zavřelo se \(what)")
            if let value { XCTAssertEqual(element.value as? String, value) }
            snapshot("vadný soubor a \(what)")
            app.buttons[close].firstMatch.tap()
            XCTAssertTrue(message.waitForExistence(timeout: 10), "hláška se po zavření neukázala: \(what)")
            app.buttons["OK"].firstMatch.tap()
            XCTAssertTrue(message.waitForNonExistence(timeout: 5))
        }
        app.buttons["Terminal / SSH"].firstMatch.tap()
        type("rozdelano.example", into: app.textFields["Adresa"])
        check(app.textFields["Adresa"], holds: "rozdelano.example", "editor")
        more("Nová složka…")
        type("Rozdělaná", into: app.textFields["Název"])
        check(app.textFields["Název"], holds: "Rozdělaná", "složka")
        openSync()
        check(app.switches["Synchronizovat přes iCloud"].firstMatch, close: "Hotovo", "synchronizace")
        XCUIDevice.shared.system.open(sample)
        check(app.secureTextFields["Heslo k souboru"], "import")

        // Hláška i dobrý soubor najednou: ukážou se po sobě.
        more("Nová složka…")
        type("Rozdělaná", into: app.textFields["Název"])
        XCUIDevice.shared.system.open(sample)
        sleep(2)
        check(app.textFields["Název"], holds: "Rozdělaná", "složka před importem")
        XCTAssertTrue(app.secureTextFields["Heslo k souboru"].waitForExistence(timeout: 10), "soubor se po hlášce neotevřel")
        app.buttons["Zrušit"].firstMatch.tap()

        more("Nová složka…")
        type("Kvůli exportu", into: app.textFields["Název"])
        app.buttons["Uložit"].tap()
        XCTAssertTrue(folder("Kvůli exportu").waitForExistence(timeout: 5))
        more("Exportovat…")
        type("rozepsané", into: app.secureTextFields["Heslo k souboru"])
        check(app.secureTextFields["Heslo k souboru"], holds: String(repeating: "•", count: 9), "export")
    }

    /// Chyba, která vznikne v editoru, se ukáže v něm a úpravy zůstanou.
    func testErrorsInTheEditorKeepTheChanges() throws {
        let data = try separateData()
        try seed(data, name: "Úpravy", host: "puvodni.example")
        // Poškozený soubor s klíči serverů, který nejde odložit stranou, a připojení, která nejdou uložit.
        try Data("ahoj".utf8).write(to: data.appending(path: "known-hosts.json"))
        let profiles = data.appending(path: "Profiles")
        func allowWriting(_ allowed: Bool) throws {
            for url in [profiles, data] { try FileManager.default.setAttributes([.posixPermissions: allowed ? 0o755 : 0o555], ofItemAtPath: url.path) }
        }
        addTeardownBlock { for url in [data, profiles] { try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: url.path) } }
        launch()
        let row = app.staticTexts["Úpravy"].firstMatch
        XCTAssertTrue(row.waitForExistence(timeout: 10))
        try allowWriting(false)
        row.press(forDuration: 1.2)
        app.buttons["Upravit"].firstMatch.tap()
        let user = app.textFields["Uživatel"]
        type("novy", into: user)
        let edited = user.value as? String
        XCTAssertNotEqual(edited, "tester")
        let alert = app.staticTexts["Něco se nepovedlo"]
        func dismiss(_ what: String) {
            XCTAssertTrue(alert.waitForExistence(timeout: 10), "chybí hláška: \(what)")
            snapshot("chyba v editoru: \(what)")
            app.buttons["OK"].firstMatch.tap()
            XCTAssertTrue(alert.waitForNonExistence(timeout: 5))
            XCTAssertTrue(user.exists, "editor se zavřel: \(what)")
            XCTAssertEqual(user.value as? String, edited)
        }
        app.buttons["Uložit"].tap()
        dismiss("uložení")
        let forget = app.buttons["Další volby"].firstMatch
        for _ in 0..<3 where !forget.isHittable { app.swipeUp() }
        forget.tap()
        app.buttons["Klíč SSH serveru…"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Zapomenout klíč SSH serveru?"].waitForExistence(timeout: 5))
        app.buttons.matching(NSPredicate(format: "label == 'Zapomenout'")).allElementsBoundByIndex.last?.tap()
        dismiss("klíč serveru")
        try allowWriting(true)
        app.buttons["Uložit"].tap()
        XCTAssertTrue(app.staticTexts["\(edited ?? "") na puvodni.example"].waitForExistence(timeout: 5))

        // Složka se uloží, ale připojení se do ní nepřesune. Hláška patří seznamu a přijde ve chvíli, kdy se okno zavírá.
        try FileManager.default.setAttributes([.posixPermissions: 0o555], ofItemAtPath: profiles.path)
        move(row, to: "Nová složka…")
        type("Nepřesunuto", into: app.textFields["Název"])
        app.buttons["Uložit"].tap()
        XCTAssertTrue(alert.waitForExistence(timeout: 10))
        app.buttons["OK"].firstMatch.tap()
        XCTAssertTrue(folder("Nepřesunuto").waitForExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["Bez složky"].exists)
    }

    /// S největším písmem se některé popisky zalomí a jiné ne, tlačítka přesto musí být stejně velká.
    func testButtonsWithTheLargestText() throws {
        let data = try separateData()
        app.launchArguments += ["-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"]
        launch()
        func check(_ titles: [String], isTall: Bool = true) {
            let buttons = titles.map { app.buttons[$0].firstMatch }
            for button in buttons {
                XCTAssertTrue(button.waitForExistence(timeout: 20))
                XCTAssertEqual(button.frame.width, buttons[0].frame.width, accuracy: 0.5)
                XCTAssertEqual(button.frame.height, buttons[0].frame.height, accuracy: 0.5)
            }
            for (upper, lower) in zip(buttons, buttons.dropFirst()) { XCTAssertLessThan(upper.frame.maxY, lower.frame.minY) }
            // Bez velkého písma by test nic nezkoušel: běžné tlačítko má 50 bodů a tady má aspoň jedno dva řádky.
            if isTall { XCTAssertGreaterThan(buttons[0].frame.height, 120) }
        }
        check(["Remote Desktop", "VNC / Apple Sharing", "Terminal / SSH", "Web"])
        snapshot("největší písmo: prázdný")
        app.swipeUp()
        snapshot("největší písmo: tlačítka")

        for kind in ["ssh", "windows", "macScreenSharing"] { try seed(data, name: "Nikdo \(kind)", host: "127.0.0.1", port: 1, kind: kind) }
        app.terminate()
        launch()
        let row = app.staticTexts["Nikdo ssh"].firstMatch
        XCTAssertTrue(row.waitForExistence(timeout: 10))
        snapshot("největší písmo: seznam")
        for _ in 0..<4 where !row.isHittable { app.swipeUp() }
        snapshot("největší písmo: seznam dole")
        row.tap()
        check(["Zkusit znovu", "Zavřít"])
        XCTAssertTrue(app.buttons["Zkusit znovu"].isHittable && app.buttons["Zavřít"].firstMatch.isHittable)
        snapshot("největší písmo: karta")
        XCUIDevice.shared.orientation = .landscapeLeft
        sleep(2)
        snapshot("největší písmo: karta na šířku")
        check(["Zkusit znovu", "Zavřít"], isTall: false)
        for title in ["Zkusit znovu", "Zavřít"] { XCTAssertTrue(app.frame.contains(app.buttons[title].firstMatch.frame), "\(title) je mimo obrazovku") }
        XCUIDevice.shared.orientation = .portrait
        sleep(1)
        app.buttons["Zavřít"].firstMatch.tap()
        XCTAssertTrue(row.waitForExistence(timeout: 10))
    }

    /// Připojení přidané do sbalené složky by vypadalo, že se neuložilo.
    func testNewConnectionExpandsItsFolder() {
        launch()
        more("Nová složka…")
        type("Sbalená", into: app.textFields["Název"])
        app.buttons["Uložit"].tap()
        XCTAssertTrue(folder("Sbalená").waitForExistence(timeout: 5))
        folder("Sbalená").tap()
        XCTAssertTrue(app.staticTexts["Prázdná složka"].waitForNonExistence(timeout: 5))
        app.buttons["Přidat"].firstMatch.tap()
        app.buttons["Terminal / SSH"].firstMatch.tap()
        type("server.example", into: app.textFields["Adresa"])
        type("Schované", into: app.textFields["Název"])
        type("tester", into: app.textFields["Uživatel"])
        choose("Sbalená")
        app.buttons["Uložit"].tap()
        XCTAssertTrue(app.staticTexts["Schované"].firstMatch.waitForExistence(timeout: 5))
        delete("Schované")
        deleteFolder("Sbalená")
    }

    /// Jiné zařízení změnilo adresu připojení, jehož relace tu skončila. Nová relace se smí ukázat, ale připojit ji musí
    /// uživatel.
    func testAChangeFromAnotherDeviceDoesNotReconnect() throws {
        _ = try separateData()
        app.launchEnvironment["REMOTEAPPS_REMOTE_HOST"] = "localhost"
        launch()
        app.buttons["Terminal / SSH"].firstMatch.tap()
        type("127.0.0.1", into: app.textFields["Adresa"])
        type("Vzdálená změna", into: app.textFields["Název"])
        type("tester", into: app.textFields["Uživatel"])
        let port = app.textFields["Port"].firstMatch
        for _ in 0..<3 where port.value as? String != "1" {
            port.coordinate(withNormalizedOffset: CGVector(dx: 0.97, dy: 0.5)).doubleTap()
            port.typeText(XCUIKeyboardKey.delete.rawValue + "1")
        }
        app.buttons["Uložit"].tap()
        app.staticTexts["Vzdálená změna"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Zkusit znovu"].waitForExistence(timeout: 20))
        // Klidová karta: název a tlačítko, žádný další pokus. Změnu si aplikace v popředí najde sama do 30 sekund.
        XCTAssertTrue(app.buttons["Připojit"].waitForExistence(timeout: 50), "změna nedorazila, nebo se relace připojila sama")
        sleep(3)
        XCTAssertTrue(app.buttons["Připojit"].exists && !app.buttons["Zkusit znovu"].exists, "relace se připojila sama")
        snapshot("po změně odjinud")
        app.buttons["Připojit"].tap()
        XCTAssertTrue(app.buttons["Zkusit znovu"].waitForExistence(timeout: 20))
        app.buttons["Zavřít"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["tester na localhost:1"].waitForExistence(timeout: 5))
    }

    /// Export a import přes skutečná systémová okna, bez hesel, takže i bez kódu zařízení.
    func testSystemFileWindows() {
        app.launch()
        more("Nová složka…")
        type("Přenos", into: app.textFields["Název"])
        app.buttons["Uložit"].tap()
        XCTAssertTrue(folder("Přenos").waitForExistence(timeout: 5))
        more("Exportovat…")
        app.switches["Včetně hesel a SSH klíčů"].firstMatch.switches.firstMatch.tap()
        type(Self.password, into: app.secureTextFields["Heslo k souboru"])
        type(Self.password, into: app.secureTextFields["Heslo znovu"])
        app.buttons["Exportovat"].firstMatch.tap()
        let saver = app.buttons.matching(NSPredicate(format: "label IN {'Uložit', 'Save'}")).firstMatch
        XCTAssertTrue(saver.waitForExistence(timeout: 20))
        // Okno se ještě dokresluje a dřívější ťuknutí by zahodilo.
        sleep(3)
        snapshot("okno pro uložení")
        saver.tap()
        // Z minulého běhu tu soubor může být.
        let replace = app.buttons.matching(NSPredicate(format: "label IN {'Nahradit', 'Replace'}")).firstMatch
        if replace.waitForExistence(timeout: 2) { replace.tap() }
        XCTAssertTrue(app.secureTextFields["Heslo znovu"].waitForNonExistence(timeout: 10))
        deleteFolder("Přenos")

        more("Importovat…")
        let file = app.cells.matching(NSPredicate(format: "label BEGINSWITH 'RemoteApps 20' OR identifier BEGINSWITH 'RemoteApps 20'")).firstMatch
        XCTAssertTrue(file.waitForExistence(timeout: 15))
        sleep(1)
        snapshot("okno pro výběr")
        file.tap()
        let open = app.buttons.matching(NSPredicate(format: "label IN {'Otevřít', 'Open'}")).firstMatch
        if !app.secureTextFields["Heslo k souboru"].waitForExistence(timeout: 5), open.isHittable { open.tap() }
        type(Self.password, into: app.secureTextFields["Heslo k souboru"])
        app.buttons["Otevřít"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Importovat"].waitForExistence(timeout: 20))
        app.buttons["Importovat"].tap()
        XCTAssertTrue(app.staticTexts["Import je hotový"].waitForExistence(timeout: 10))
        app.buttons["Hotovo"].tap()
        deleteFolder("Přenos")
    }

    func testEmptyLibraryButtons() throws {
        launch()
        guard app.staticTexts["Přidej první připojení"].waitForExistence(timeout: 5) else { throw XCTSkip("nějaké připojení tu už je") }
        let buttons = ["Remote Desktop", "VNC / Apple Sharing", "Terminal / SSH", "Web"].map { app.buttons[$0].firstMatch }
        for button in buttons {
            XCTAssertTrue(button.isHittable)
            XCTAssertEqual(button.frame.size.width, buttons[0].frame.size.width, accuracy: 0.5)
            XCTAssertEqual(button.frame.size.height, buttons[0].frame.size.height, accuracy: 0.5)
        }
        XCTAssertTrue(app.buttons["Importovat ze souboru…"].isHittable)
        XCTAssertTrue(app.buttons["Synchronizovat přes iCloud"].isHittable)
        snapshot("prázdný")
        XCUIDevice.shared.orientation = .landscapeLeft
        sleep(2)
        snapshot("prázdný na šířku")
        XCUIDevice.shared.orientation = .portrait
        sleep(1)
        app.buttons["Synchronizovat přes iCloud"].firstMatch.tap()
        XCTAssertTrue(app.switches["Synchronizovat přes iCloud"].waitForExistence(timeout: 5))
        snapshot("synchronizace")
        app.buttons["Hotovo"].tap()
    }

    /// Klíčenka simulátoru se s ničím nesynchronizuje, ale záznamy pro iCloud v ní jsou skutečné. Zapnutí a vypnutí nesmí o nic
    /// přijít. V sestavení bez oprávnění se synchronizace nezapne a řekne proč.
    func testSyncSwitch() {
        let everywhere = "Připojení z ní zůstanou, jen budou bez složky. Platí to pro všechna zařízení se zapnutou synchronizací."
        let here = "Připojení z ní zůstanou, jen budou bez složky. Platí to jen tady: na iCloudu zůstane kopie, která se po zapnutí synchronizace vrátí."
        launch()
        more("Nová složka…")
        type("Sdílená", into: app.textFields["Název"])
        app.buttons["Uložit"].tap()
        XCTAssertTrue(folder("Sdílená").waitForExistence(timeout: 5))
        app.buttons["Další možnosti"].firstMatch.tap()
        let heading = app.staticTexts["Synchronizace přes iCloud"].firstMatch
        XCTAssertTrue(heading.waitForExistence(timeout: 5))
        snapshot("nabídka")
        XCTAssertLessThan(heading.frame.height, 30, "nadpis se zalomil na dva řádky")
        app.buttons["Zapnout…"].firstMatch.tap()
        let toggle = app.switches["Synchronizovat přes iCloud"].firstMatch
        XCTAssertTrue(toggle.waitForExistence(timeout: 5))
        XCTAssertEqual(toggle.value as? String, "0")
        toggle.switches.firstMatch.tap()
        let on = app.staticTexts["Zapnuto"], unavailable = app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'iCloud není dostupný'")).firstMatch
        XCTAssertTrue(on.waitForExistence(timeout: 10) || unavailable.exists)
        snapshot("synchronizace zapnutá")
        XCTAssertEqual(toggle.value as? String, unavailable.exists ? "0" : "1")
        guard on.exists else {
            app.buttons["Hotovo"].tap()
            return deleteFolder("Sdílená")
        }
        app.buttons["Hotovo"].tap()
        launch()
        XCTAssertTrue(folder("Sdílená").waitForExistence(timeout: 10))
        openSync()
        XCTAssertTrue(on.waitForExistence(timeout: 5))
        toggle.switches.firstMatch.tap()
        XCTAssertTrue(on.waitForNonExistence(timeout: 5))
        XCTAssertEqual(toggle.value as? String, "0")
        app.buttons["Hotovo"].tap()
        XCTAssertTrue(folder("Sdílená").waitForExistence(timeout: 5), "vypnutí nesmí nic smazat")

        // Smazání s vypnutou synchronizací platí jen tady, se zapnutou všude.
        deleteFolder("Sdílená", message: here)
        openSync()
        toggle.switches.firstMatch.tap()
        XCTAssertTrue(on.waitForExistence(timeout: 5))
        app.buttons["Hotovo"].tap()
        XCTAssertTrue(folder("Sdílená").waitForExistence(timeout: 5), "z iCloudu se má vrátit")
        deleteFolder("Sdílená", message: everywhere)
        for value in ["1", "0"] {
            openSync()
            XCTAssertTrue(toggle.waitForExistence(timeout: 5))
            XCTAssertEqual(toggle.value as? String, value)
            toggle.switches.firstMatch.tap()
            app.buttons["Hotovo"].tap()
            XCTAssertFalse(folder("Sdílená").waitForExistence(timeout: 2), "smazaná složka se vrátila")
        }
        openSync()
        toggle.switches.firstMatch.tap()
        app.buttons["Hotovo"].tap()
    }

    // MARK: - Pořadí, oblíbené a vnoření

    /// Tažením jde změnit pořadí, přesunout do složky i ven z ní, vnořit složku a přidat mezi oblíbená.
    func testDragging() throws {
        let data = try separateData()
        let home = try seedFolder(data, "Doma"), work = try seedFolder(data, "Práce")
        for name in ["Alfa", "Beta", "Cyril"] { try seed(data, name: name, host: "\(name.lowercased()).example", folder: home) }
        try seed(data, name: "Dana", host: "dana.example", folder: work)
        launch()
        XCTAssertTrue(waitForOrder(["Alfa", "Beta", "Cyril", "Dana"]))
        // Za poslední a před první.
        drag(text("Alfa"), to: text("Cyril"), at: 1.6) { self.isOrder(["Beta", "Cyril", "Alfa", "Dana"]) }
        drag(text("Alfa"), to: text("Beta"), at: -0.2) { self.isOrder(["Alfa", "Beta", "Cyril", "Dana"]) }
        // Do jiné složky: na záhlaví bez čísla, tedy podle názvu, na řádek přesně vedle něj.
        drag(text("Beta"), to: folder("Práce"), at: 0.5) { self.isOrder(["Alfa", "Cyril", "Beta", "Dana"]) }
        drag(text("Cyril"), to: text("Beta"), at: -0.2) { self.text("Cyril").frame.minY > self.folder("Práce").frame.maxY && self.isOrder(["Alfa", "Cyril", "Beta", "Dana"]) }
        // Ven ze složky: nadpis Bez složky se ukáže až během tažení pod posledním řádkem.
        XCTAssertFalse(app.staticTexts["Bez složky"].exists)
        drag(text("Alfa"), to: text("Dana"), at: 4) { self.isOrder(["Cyril", "Beta", "Dana", "Alfa"]) }
        XCTAssertTrue(app.staticTexts["Bez složky"].exists)
        // Složky mezi sebou a jedna do druhé.
        drag(folder("Práce"), to: folder("Doma"), at: 0.05) { self.folder("Práce").frame.minY < self.folder("Doma").frame.minY }
        drag(folder("Doma"), to: folder("Práce"), at: 0.5) { self.value(of: self.folder("Doma")).hasSuffix("úroveň 2") }
        snapshot("po přetažení")
        // Na Oblíbené, i když už tam něco je.
        favorite("Dana")
        let favorites = app.buttons["oblíbené"].firstMatch
        XCTAssertTrue(favorites.waitForExistence(timeout: 5))
        drag(text("Cyril"), to: favorites, at: 0.5) { self.value(of: favorites).hasSuffix("připojení: 2") }
        // Zůstane to i po novém spuštění.
        app.terminate()
        launch()
        XCTAssertTrue(folder("Doma").waitForExistence(timeout: 10))
        XCTAssertTrue(value(of: folder("Doma")).hasSuffix("úroveň 2"))
        XCTAssertTrue(value(of: favorites).hasSuffix("připojení: 2"))
    }

    /// Řádky sbalené složky zůstávají v seznamu skryté na svém starém místě. Co uživatel pustí přes ně, to do ní spadnout nesmí.
    func testDraggingBelowACollapsedFolder() throws {
        let data = try separateData()
        let first = try seedFolder(data, "Aaa")
        for index in 1...5 { try seed(data, name: "Uvnitř \(index)", host: "v.example", folder: first) }
        let names = ["Bbb", "Ccc", "Ddd"]
        for name in names {
            _ = try seedFolder(data, name)
            try seed(data, name: "Pro \(name)", host: "t.example", favorite: true)
        }
        launch()
        XCTAssertTrue(text("Uvnitř 1").waitForExistence(timeout: 10))
        folder("Aaa").tap()
        XCTAssertTrue(text("Uvnitř 1").waitForNonExistence(timeout: 5))
        sleep(1)
        for name in names { drag(text("Pro \(name)"), to: folder(name), at: 0.5) { self.value(of: self.folder(name)).hasSuffix("připojení: 1") } }
        XCTAssertTrue(value(of: folder("Aaa")).hasSuffix("připojení: 5"), value(of: folder("Aaa")))
        // Prázdné místo hluboko pod seznamem patří k poslednímu řádku, tady k nadpisu Bez složky.
        for name in names { folder(name).tap() }
        sleep(1)
        drag(text("Pro Bbb"), to: app.windows.firstMatch, at: 0.94) { self.value(of: self.folder("Bbb")).hasSuffix("připojení: 0") }
        XCTAssertTrue(app.staticTexts["Bez složky"].waitForExistence(timeout: 5))
        // Složka na stejném místě skončí za poslední složkou.
        drag(folder("Aaa"), to: app.windows.firstMatch, at: 0.94) { self.folder("Aaa").frame.minY > self.folder("Ddd").frame.minY }
        XCTAssertTrue(folder("Aaa").frame.maxY <= text("Bez složky").frame.minY && !value(of: folder("Aaa")).contains("úroveň"), value(of: folder("Aaa")))
    }

    /// Totéž, když bez složky nic není a nadpis se ukáže až během tažení.
    func testDraggingAFolderToTheEnd() throws {
        let data = try separateData()
        let first = try seedFolder(data, "Aaa"), last = try seedFolder(data, "Ccc")
        _ = try seedFolder(data, "Bbb")
        for (name, folder) in [("Alfa", first), ("Cyril", last)] { try seed(data, name: name, host: "v.example", folder: folder) }
        launch()
        XCTAssertTrue(waitForOrder(["Alfa", "Cyril"]))
        drag(folder("Aaa"), to: app.windows.firstMatch, at: 0.9) { self.isOrder(["Cyril", "Alfa"]) }
        XCTAssertTrue(folder("Aaa").frame.minY > text("Cyril").frame.maxY && !value(of: folder("Aaa")).contains("úroveň"), value(of: folder("Aaa")))
        snapshot("složka na konci")
    }

    /// Za úchyt jde táhnout hned, bez podržení, a klepnutí vedle něj se tím nespustí. Kde se pořadí měnit nedá, táhnout nejde.
    func testDraggingByTheGrip() throws {
        let data = try separateData(), home = try seedFolder(data, "Doma")
        _ = try seedFolder(data, "Práce")
        for name in ["Alfa", "Beta", "Cyril"] { try seed(data, name: name, host: "\(name.lowercased()).example", folder: home) }
        launch()
        XCTAssertTrue(waitForOrder(["Alfa", "Beta", "Cyril"]))
        let list = app.collectionViews.firstMatch
        func grip(_ row: XCUIElement) -> XCUICoordinate {
            // Úchyt je před ikonou a čtečka ho nevidí, takže se bere podle kraje seznamu.
            app.coordinate(withNormalizedOffset: .zero).withOffset(CGVector(dx: list.frame.minX + (row.elementType == .button ? 36 : 56), dy: row.frame.midY))
        }
        func pull(_ row: XCUIElement, to target: XCUIElement, at height: Double, until isDone: () -> Bool) {
            let end = target.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: height))
            grip(row).press(forDuration: 0.05, thenDragTo: end, withVelocity: 250, thenHoldForDuration: 0.3)
            XCTAssertTrue(waitFor(isDone), "tažení za úchyt se nepovedlo")
            XCTAssertTrue(app.buttons["Další možnosti"].firstMatch.isHittable, "tažení otevřelo relaci")
        }
        pull(text("Alfa"), to: text("Cyril"), at: 1.6) { self.isOrder(["Beta", "Cyril", "Alfa"]) }
        pull(folder("Práce"), to: folder("Doma"), at: 0.05) { self.folder("Práce").frame.minY < self.folder("Doma").frame.minY }
        pull(text("Beta"), to: folder("Práce"), at: 0.5) { self.value(of: self.folder("Práce")).hasSuffix("připojení: 1") }
        snapshot("po tažení za úchyt")
    }

    /// Totéž bez tažení, z nabídky.
    func testOrderFromTheMenu() throws {
        let data = try separateData()
        let home = try seedFolder(data, "Doma")
        for name in ["Alfa", "Beta", "Cyril"] { try seed(data, name: name, host: "\(name.lowercased()).example", folder: home) }
        launch()
        XCTAssertTrue(text("Alfa").waitForExistence(timeout: 10))
        order("Alfa", "Posunout dolů")
        XCTAssertTrue(waitForOrder(["Beta", "Alfa", "Cyril"]))
        order("Cyril", "Posunout nahoru")
        XCTAssertTrue(waitForOrder(["Beta", "Cyril", "Alfa"]))
        order("Alfa", "Seřadit podle názvu")
        XCTAssertTrue(waitForOrder(["Alfa", "Beta", "Cyril"]))
        text("Alfa").press(forDuration: 1.2)
        app.buttons["Pořadí"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Posunout nahoru"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons["Posunout nahoru"].isEnabled, "první nemá kam nahoru")
    }

    func testDuplicate() throws {
        let data = try separateData()
        for name in ["Alfa", "Zeta"] { try seed(data, name: name, host: "\(name.lowercased()).example") }
        launch()
        XCTAssertTrue(text("Alfa").waitForExistence(timeout: 10))
        choose("Duplikovat", of: "Alfa")
        XCTAssertTrue(app.staticTexts["Nové připojení"].waitForExistence(timeout: 5))
        XCTAssertEqual(app.textFields["Název"].value as? String, "Alfa – kopie")
        XCTAssertEqual(app.textFields["Adresa"].value as? String, "alfa.example")
        app.buttons["Zrušit"].firstMatch.tap()
        XCTAssertFalse(text("Alfa – kopie").waitForExistence(timeout: 2), "zrušená kopie něco nechala")
        for name in ["Alfa – kopie", "Alfa – kopie 2"] {
            choose("Duplikovat", of: "Alfa")
            XCTAssertTrue(app.textFields["Název"].waitForExistence(timeout: 5))
            XCTAssertEqual(app.textFields["Název"].value as? String, name)
            app.buttons["Uložit"].firstMatch.tap()
            XCTAssertTrue(app.textFields["Název"].waitForNonExistence(timeout: 5))
            XCTAssertTrue(text(name).waitForExistence(timeout: 5))
        }
        XCTAssertTrue(waitForOrder(["Alfa", "Alfa – kopie 2", "Alfa – kopie", "Zeta"]))
    }

    func testFavorites() throws {
        let data = try separateData()
        let home = try seedFolder(data, "Doma")
        try seed(data, name: "Alfa", host: "alfa.example", folder: home)
        try seed(data, name: "Beta", host: "beta.example")
        launch()
        let filter = app.navigationBars.descendants(matching: .any).matching(NSPredicate(format: "label == 'Jen oblíbené'")).firstMatch
        XCTAssertTrue(filter.waitForExistence(timeout: 10))
        // Prázdný výsledek se vysvětlí a jde z něj zpátky.
        filter.tap()
        XCTAssertTrue(app.staticTexts["Zatím tu nic není"].waitForExistence(timeout: 5))
        XCTAssertFalse(text("Alfa").exists)
        snapshot("žádná oblíbená")
        app.buttons["Zobrazit vše"].tap()
        XCTAssertTrue(text("Alfa").waitForExistence(timeout: 5))

        let favorites = app.buttons["oblíbené"].firstMatch
        XCTAssertFalse(favorites.exists)
        favorite("Alfa")
        XCTAssertTrue(favorites.waitForExistence(timeout: 5))
        XCTAssertEqual(count("Alfa"), 2, "zůstává i ve své složce")
        XCTAssertLessThan(favorites.frame.minY, folder("Doma").frame.minY)
        snapshot("oblíbené")
        favorites.tap()
        XCTAssertTrue(waitFor { self.count("Alfa") == 1 })
        favorites.tap()
        XCTAssertTrue(waitFor { self.count("Alfa") == 2 })
        filter.tap()
        XCTAssertTrue(text("Beta").waitForNonExistence(timeout: 5))
        XCTAssertTrue(text("Alfa").exists)
        XCTAssertFalse(folder("Doma").exists)
        snapshot("jen oblíbené")
        // Pamatuje si to i po novém spuštění.
        app.terminate()
        launch()
        XCTAssertTrue(app.buttons["Zobrazit vše"].waitForExistence(timeout: 10))
        // Oblíbené jsou podle názvu, takže posun by na obrazovce nic neudělal.
        text("Alfa").press(forDuration: 1.2)
        XCTAssertTrue(app.buttons["Přesunout"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons["Pořadí"].exists)
        app.buttons["Odebrat hvězdu"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Zatím tu nic není"].waitForExistence(timeout: 5))
        filter.tap()
        XCTAssertTrue(text("Beta").waitForExistence(timeout: 5))
        XCTAssertFalse(favorites.exists)
    }

    /// Co přibude, to musí být vidět, i když je zapnutý filtr. Jinak by to vypadalo, že se to neuložilo.
    func testNewItemsTurnTheFilterOff() throws {
        let data = try separateData()
        try seed(data, name: "Alfa", host: "alfa.example", favorite: true)
        try seed(data, name: "Beta", host: "beta.example")
        launch()
        let filter = app.navigationBars.descendants(matching: .any).matching(NSPredicate(format: "label == 'Jen oblíbené'")).firstMatch
        XCTAssertTrue(filter.waitForExistence(timeout: 10))
        func filtered(_ what: String, _ work: () -> Void) {
            if !app.buttons["Zobrazit vše"].exists { filter.tap() }
            XCTAssertTrue(app.buttons["Zobrazit vše"].waitForExistence(timeout: 5))
            XCTAssertTrue(text("Beta").waitForNonExistence(timeout: 5))
            work()
            XCTAssertTrue(app.buttons["Zobrazit vše"].waitForNonExistence(timeout: 5), "\(what): filtr zůstal")
            XCTAssertTrue(text("Beta").waitForExistence(timeout: 5))
        }
        func add(_ name: String, isFavorite: Bool) {
            app.buttons["Přidat"].firstMatch.tap()
            app.buttons["Remote Desktop"].firstMatch.tap()
            type(name, into: app.textFields["Název"])
            type("gama.example", into: app.textFields["Adresa"])
            if isFavorite {
                let toggle = app.switches["Oblíbené"].firstMatch
                for _ in 0..<3 where !toggle.isHittable { app.swipeUp() }
                toggle.switches.firstMatch.tap()
            }
            app.buttons["Uložit"].firstMatch.tap()
        }
        filtered("nové připojení") { add("Gama", isFavorite: false) }
        XCTAssertTrue(text("Gama").exists)
        filtered("duplikát") {
            choose("Duplikovat", of: "Alfa")
            XCTAssertTrue(app.textFields["Název"].waitForExistence(timeout: 5))
            app.buttons["Uložit"].firstMatch.tap()
        }
        XCTAssertTrue(text("Alfa – kopie").exists)
        filtered("složka") {
            more("Nová složka…")
            type("Nová", into: app.textFields["Název"])
            app.buttons["Uložit"].tap()
        }
        XCTAssertTrue(folder("Nová").exists)
        export(Self.password)
        delete("Gama")
        filtered("import") {
            importFile(Self.password)
            XCTAssertTrue(app.buttons["Importovat"].waitForExistence(timeout: 20))
            app.buttons["Importovat"].tap()
            XCTAssertTrue(app.staticTexts["Import je hotový"].waitForExistence(timeout: 10))
            app.buttons["Hotovo"].tap()
        }
        XCTAssertTrue(text("Gama").exists)
        // Nové oblíbené ve filtru vidět je, takže zůstane zapnutý.
        filter.tap()
        add("Delta", isFavorite: true)
        XCTAssertTrue(text("Delta").waitForExistence(timeout: 5))
        XCTAssertTrue(app.buttons["Zobrazit vše"].exists)
    }

    func testNestedFolders() throws {
        let data = try separateData()
        let root = try seedFolder(data, "Firma")
        try seed(data, name: "Alfa", host: "alfa.example", folder: root)
        launch()
        XCTAssertTrue(folder("Firma").waitForExistence(timeout: 10))
        let place = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'Umístění'")).firstMatch
        for (parent, name) in [("Firma", "Servery"), ("Servery", "Zkušební")] {
            folder(parent).press(forDuration: 1.2)
            app.buttons["Nová podsložka…"].firstMatch.tap()
            type(name, into: app.textFields["Název"])
            XCTAssertTrue((place.label + value(of: place)).hasSuffix(parent), place.label)
            snapshot("podsložka \(name)")
            app.buttons["Uložit"].tap()
            XCTAssertTrue(folder(name).waitForExistence(timeout: 5))
        }
        XCTAssertTrue(waitFor { self.value(of: self.folder("Zkušební")).hasSuffix("úroveň 3") }, value(of: folder("Zkušební")))
        folder("Zkušební").press(forDuration: 1.2)
        XCTAssertTrue(app.buttons["Upravit složku"].waitForExistence(timeout: 5))
        XCTAssertTrue(app.buttons["Nová podsložka…"].exists, "třetí úroveň není poslední")
        snapshot("nabídka složky")
        app.buttons["Upravit složku"].firstMatch.tap()
        app.buttons["Zrušit"].firstMatch.tap()
        move(text("Alfa"), to: "Zkušební")
        XCTAssertTrue(waitFor { self.text("Alfa").frame.minY > self.folder("Zkušební").frame.maxY })
        snapshot("tři úrovně")
        // Nové připojení do vnořené složky ji i s nadřazenými rozbalí.
        folder("Firma").tap()
        XCTAssertTrue(folder("Servery").waitForNonExistence(timeout: 5))
        app.buttons["Přidat"].firstMatch.tap()
        app.buttons["Terminal / SSH"].firstMatch.tap()
        type("Beta", into: app.textFields["Název"])
        type("beta.example", into: app.textFields["Adresa"])
        type("tester", into: app.textFields["Uživatel"])
        choose("Zkušební")
        app.buttons["Uložit"].tap()
        XCTAssertTrue(text("Beta").waitForExistence(timeout: 5))
        // Obsah smazané složky přejde do nadřazené.
        deleteFolder("Servery", message: "Co v ní je, přejde do složky Firma.")
        XCTAssertTrue(waitFor { self.value(of: self.folder("Zkušební")).hasSuffix("úroveň 2") })
        // Umístění jde změnit i v úpravě.
        folder("Zkušební").press(forDuration: 1.2)
        app.buttons["Upravit složku"].firstMatch.tap()
        XCTAssertTrue(place.waitForExistence(timeout: 5))
        place.tap()
        app.buttons["Nejvyšší úroveň"].firstMatch.tap()
        app.buttons["Uložit"].tap()
        XCTAssertTrue(waitFor { self.folder("Zkušební").exists && !self.value(of: self.folder("Zkušební")).contains("úroveň") })
    }

    /// Složky jdou vnořit do osmi úrovní a i na poslední zbude místo na název.
    func testDeepFolders() throws {
        let data = try separateData()
        var parent: String?
        for level in 1...8 { parent = try seedFolder(data, "Úroveň \(level)", parent: parent) }
        try seed(data, name: "Alfa", host: "alfa.example", folder: parent)
        launch()
        XCTAssertTrue(folder("Úroveň 1").waitForExistence(timeout: 10))
        for _ in 0..<4 where !(text("Alfa").exists && text("Alfa").isHittable) { app.swipeUp() }
        XCTAssertTrue(value(of: folder("Úroveň 8")).hasSuffix("úroveň 8"), value(of: folder("Úroveň 8")))
        // Čtvrtá úroveň je odsazená normálně, další už jen o kousek.
        XCTAssertLessThan(text("Alfa").frame.minX, app.frame.width * 0.55)
        snapshot("osm úrovní")
        folder("Úroveň 7").press(forDuration: 1.2)
        XCTAssertTrue(app.buttons["Nová podsložka…"].waitForExistence(timeout: 5))
        app.buttons["Upravit složku"].firstMatch.tap()
        app.buttons["Zrušit"].firstMatch.tap()
        folder("Úroveň 8").press(forDuration: 1.2)
        XCTAssertTrue(app.buttons["Upravit složku"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons["Nová podsložka…"].exists, "devátá úroveň není")
        app.buttons["Upravit složku"].firstMatch.tap()
        app.buttons["Zrušit"].firstMatch.tap()
        // Z poslední úrovně ven a zpátky.
        move(text("Alfa"), to: "Úroveň 1")
        XCTAssertTrue(waitFor { self.text("Alfa").frame.minX < self.app.frame.width * 0.35 })
    }

    // MARK: - Hledání, rychlé připojení a web

    /// Hledá v názvu, adrese i složce bez ohledu na háčky a velká písmena, také s filtrem oblíbených.
    func testSearch() throws {
        let data = try separateData()
        let home = try seedFolder(data, "Domácí síť")
        try seed(data, name: "Účetní", host: "pc.example", folder: home)
        try seed(data, name: "Zeta", host: "zeta.example", folder: home, favorite: true)
        try seed(data, name: "Nikdo", host: "127.0.0.1", port: 1)
        launch()
        XCTAssertTrue(text("Nikdo").waitForExistence(timeout: 10))
        let filter = app.navigationBars.descendants(matching: .any).matching(NSPredicate(format: "label == 'Jen oblíbené'")).firstMatch
        filter.tap()
        XCTAssertTrue(text("Nikdo").waitForNonExistence(timeout: 5))
        let field = app.searchFields.firstMatch
        type("UCETNI", into: field)
        XCTAssertTrue(text("Účetní").waitForExistence(timeout: 5))
        XCTAssertFalse(text("Zeta").exists)
        snapshot("hledání")
        func search(_ text: String) {
            app.searchFields.firstMatch.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 30) + text)
        }
        // Dvě slova, každé jinde: složka a název.
        search("domaci zet")
        XCTAssertTrue(text("Zeta").waitForExistence(timeout: 5))
        XCTAssertTrue(text("Účetní").waitForNonExistence(timeout: 5))
        search("tohle tu neni")
        XCTAssertTrue(app.staticTexts["Nic se nenašlo"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'Připojit k'")).firstMatch.exists)
        // Enter otevře první výsledek.
        search("nikdo\n")
        XCTAssertTrue(app.buttons["Zkusit znovu"].waitForExistence(timeout: 20))
        app.buttons["Zavřít"].firstMatch.tap()
        // Adresa, která v seznamu není, jde rovnou připojit a nikde po ní nic nezůstane.
        XCTAssertTrue(field.waitForExistence(timeout: 5))
        field.tap()
        search("jana@127.0.0.1:2")
        let connect = app.buttons["Připojit k jana@127.0.0.1:2…"].firstMatch
        XCTAssertTrue(connect.waitForExistence(timeout: 5))
        snapshot("hledání adresy")
        connect.tap()
        XCTAssertTrue(app.buttons["Zkusit znovu"].waitForExistence(timeout: 20))
        app.buttons["Zavřít"].firstMatch.tap()
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: data.appending(path: "Profiles").path).count, 3)
    }

    func testQuickConnect() throws {
        let data = try separateData()
        try seed(data, name: "Alfa", host: "alfa.example")
        launch()
        XCTAssertTrue(text("Alfa").waitForExistence(timeout: 10))
        // Na iPadu s klávesnicí i zkratkou. Patří oknu, do kterého se píše.
        if UIDevice.current.userInterfaceIdiom == .pad { app.typeKey("k", modifierFlags: .command) } else { more("Rychlé připojení…") }
        let address = app.textFields["Adresa"], connect = app.navigationBars["Rychlé připojení"].buttons["Připojit"]
        XCTAssertTrue(address.waitForExistence(timeout: 5))
        XCTAssertFalse(connect.isEnabled)
        func enter(_ text: String) { replace(address, with: text) }
        enter("127.0.0.1")
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label CONTAINS 'Vyber druh'")).firstMatch.waitForExistence(timeout: 5))
        XCTAssertFalse(connect.isEnabled)
        enter("jana:tajne@server.example")
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label CONTAINS 'Heslo do adresy nepatří'")).firstMatch.waitForExistence(timeout: 5))
        enter("server.example:22")
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label CONTAINS 'napiš i účet'")).firstMatch.waitForExistence(timeout: 5))
        XCTAssertFalse(connect.isEnabled)
        snapshot("rychlé připojení bez účtu")
        enter("rdp://127.0.0.1:1")
        XCTAssertTrue(connect.isEnabled)
        pick("Druh", "VNC / Apple Sharing")
        snapshot("rychlé připojení")
        connect.tap()
        XCTAssertTrue(app.buttons["Zkusit znovu"].waitForExistence(timeout: 20))
        XCTAssertFalse(app.buttons["Uložit připojení"].exists, "uložit jde až po připojení")
        if UIDevice.current.userInterfaceIdiom == .pad {
            app.typeKey("k", modifierFlags: .command)
            XCTAssertFalse(address.waitForExistence(timeout: 2), "zkratka patří relaci, která seznam zakrývá")
        }
        app.buttons["Zavřít"].firstMatch.tap()
        XCTAssertTrue(text("Alfa").waitForExistence(timeout: 5))
        XCTAssertFalse(text("127.0.0.1").exists)
    }

    func testWebLink() throws {
        let data = try separateData()
        launch()
        app.buttons["Web"].firstMatch.tap()
        let address = app.textFields["Adresa"], save = app.buttons["Uložit"].firstMatch
        type("ftp://nas.example", into: address)
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'Tohle není adresa webu'")).firstMatch.waitForExistence(timeout: 5))
        XCTAssertFalse(save.isEnabled)
        replace(address, with: "nas.example:5001/web")
        type("Disk", into: app.textFields["Název"])
        XCTAssertTrue(save.isEnabled)
        for title in ["Uživatel", "Port"] { XCTAssertFalse(app.textFields[title].exists, "odkaz nemá \(title)") }
        XCTAssertFalse(app.buttons["Další volby"].exists)
        snapshot("editor odkazu")
        save.tap()
        // Schéma se doplní samo.
        XCTAssertTrue(text("https://nas.example:5001/web").waitForExistence(timeout: 5))
        text("Disk").press(forDuration: 1.2)
        XCTAssertTrue(app.buttons["Otevřít v prohlížeči"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons["Připojit"].exists)
        snapshot("nabídka odkazu")
        app.buttons["Otevřít v prohlížeči"].firstMatch.tap()
        XCTAssertTrue(app.wait(for: .runningBackground, timeout: 15), "prohlížeč se neotevřel")
        app.activate()
        XCTAssertTrue(text("Disk").waitForExistence(timeout: 10))
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: data.appending(path: "Profiles").path).count, 1)
    }

    // MARK: - Vzhled, tmux a kontrola serveru

    func testLookTmuxAndServerCheck() throws {
        let data = try separateData()
        try seed(data, name: "Server", host: "server.example")
        launch()
        XCTAssertTrue(text("Server").waitForExistence(timeout: 10))
        choose("Upravit", of: "Server")
        app.buttons["Ikona a barva"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Dům"].waitForExistence(timeout: 5))
        XCTAssertEqual(app.buttons.matching(NSPredicate(format: "label == 'Podle druhu'")).allElementsBoundByIndex.filter(\.isSelected).count, 2)
        app.buttons["Dům"].tap()
        app.buttons["Zelená"].tap()
        XCTAssertTrue(app.buttons["Dům"].isSelected && app.buttons["Zelená"].isSelected)
        snapshot("vzhled připojení")
        app.navigationBars["Ikona a barva"].buttons["Hotovo"].tap()

        let tmux = app.switches.matching(NSPredicate(format: "label BEGINSWITH 'Pokračovat v tmux'")).firstMatch, save = app.navigationBars.buttons["Uložit"].firstMatch
        for _ in 0..<3 where !tmux.isHittable { app.swipeUp() }
        tmux.switches.firstMatch.tap()
        let name = app.textFields["Název relace"]
        XCTAssertTrue(name.waitForExistence(timeout: 5))
        XCTAssertEqual(name.value as? String, "remoteapps")
        replace(name, with: "moje relace")
        XCTAssertFalse(save.isEnabled, "mezera do názvu nepatří")
        snapshot("špatný název relace")
        replace(name, with: "remoteapps-2")
        XCTAssertTrue(save.isEnabled)

        // Zapne se až po potvrzení a v editoru je to pak vidět.
        func toggleCheck() {
            let more = app.buttons["Další volby"].firstMatch
            for _ in 0..<3 where !more.isHittable { app.swipeUp() }
            more.tap()
            let item = app.buttons["Neověřovat server"].firstMatch
            XCTAssertTrue(item.waitForExistence(timeout: 5))
            snapshot("další volby")
            item.tap()
        }
        let state = app.staticTexts["Server se neověřuje"].firstMatch
        toggleCheck()
        XCTAssertTrue(app.alerts["Neověřovat server?"].waitForExistence(timeout: 5))
        app.alerts.buttons["Zrušit"].firstMatch.tap()
        XCTAssertFalse(state.waitForExistence(timeout: 2))
        toggleCheck()
        app.alerts.buttons["Neověřovat"].firstMatch.tap()
        for _ in 0..<3 where !state.exists { app.swipeDown() }
        XCTAssertTrue(state.waitForExistence(timeout: 5))
        snapshot("server se neověřuje")
        save.tap()
        XCTAssertTrue(save.waitForNonExistence(timeout: 5))

        let file = try XCTUnwrap(FileManager.default.contentsOfDirectory(at: data.appending(path: "Profiles"), includingPropertiesForKeys: nil).first)
        let saved = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        XCTAssertEqual(saved["icon"] as? String, "home")
        XCTAssertEqual(saved["color"] as? String, "green")
        XCTAssertEqual(saved["tmux"] as? String, "remoteapps-2")
        XCTAssertEqual(saved["skipsServerCheck"] as? Bool, true)
        snapshot("seznam se vzhledem")
    }

    // MARK: - Obraz a sdílená složka

    /// Obojí platí jen v zařízení a v uloženém připojení po složce nic není. Výběr složky zastupuje složka v aplikaci.
    func testPictureAndSharedFolder() throws {
        let data = try separateData()
        try seed(data, name: "Kancelář", host: "pc.example", port: 3389, kind: "windows")
        app.launchEnvironment["REMOTEAPPS_EXCHANGE"] = "nic.txt"
        launch()
        more("Nastavení…")
        let meter = app.switches["Ukazovat měření obrazu"].firstMatch
        XCTAssertTrue(meter.waitForExistence(timeout: 5))
        XCTAssertEqual(value(of: meter), "0")
        pick("Obraz vzdálené plochy", "Plynulejší s H.264")
        meter.switches.firstMatch.tap()
        XCTAssertTrue(waitFor { value(of: meter) == "1" })
        snapshot("nastavení obrazu")
        app.buttons["Hotovo"].firstMatch.tap()

        let toggle = app.switches.matching(NSPredicate(format: "label BEGINSWITH 'Sdílet složku'")).firstMatch, warning = app.staticTexts["Vzdálený počítač uvidí a může měnit všechno v téhle složce."].firstMatch
        func open() {
            choose("Upravit", of: "Kancelář")
            XCTAssertTrue(app.textFields["Název"].waitForExistence(timeout: 5))
            for _ in 0..<3 where !toggle.isHittable { app.swipeUp() }
        }
        open()
        XCTAssertEqual(value(of: toggle), "0")
        toggle.switches.firstMatch.tap()
        XCTAssertTrue(warning.waitForExistence(timeout: 5))
        snapshot("sdílená složka")
        app.navigationBars.buttons["Uložit"].firstMatch.tap()
        XCTAssertTrue(toggle.waitForNonExistence(timeout: 5))
        let file = try XCTUnwrap(FileManager.default.contentsOfDirectory(at: data.appending(path: "Profiles"), includingPropertiesForKeys: nil).first)
        XCTAssertFalse(try String(contentsOf: file, encoding: .utf8).contains("tmp"), "složka se dostala do připojení")
        open()
        XCTAssertEqual(value(of: toggle), "1")
        toggle.switches.firstMatch.tap()
        XCTAssertTrue(warning.waitForNonExistence(timeout: 5))
        app.navigationBars.buttons["Uložit"].firstMatch.tap()
        XCTAssertTrue(toggle.waitForNonExistence(timeout: 5))
    }

    // MARK: - Soubory

    /// Smyšlené soubory místo serveru: procházení, úpravy, přenosy a stejná jména. Výběr v systému zastupuje soubor v aplikaci.
    func testFiles() throws {
        let data = try separateData()
        try seed(data, name: "Server", host: "server.example")
        app.launchEnvironment["REMOTEAPPS_FILES"] = "1"
        app.launchEnvironment["REMOTEAPPS_EXCHANGE"] = "zpráva.txt"
        app.launch()
        XCTAssertTrue(text("Server").waitForExistence(timeout: 10))
        choose("Soubory…", of: "Server")
        func item(_ label: String) -> XCUIElement { app.descendants(matching: .any).matching(NSPredicate(format: "label == %@", label)).firstMatch }
        /// Seznam připojení pod obrazovkou má tlačítko stejného jména.
        func more(_ action: String) {
            app.buttons.matching(NSPredicate(format: "label == 'Další možnosti'")).allElementsBoundByIndex.last { $0.isHittable }?.tap()
            let button = app.buttons[action].firstMatch
            XCTAssertTrue(button.waitForExistence(timeout: 5), "v nabídce chybí \(action)")
            button.tap()
        }
        let letter = item("zpráva.txt, soubor"), documents = item("Dokumenty, složka")
        XCTAssertTrue(letter.waitForExistence(timeout: 10))
        XCTAssertFalse(item(".bashrc, soubor").exists)
        snapshot("soubory")
        more("Skryté soubory")
        XCTAssertTrue(item(".bashrc, soubor").waitForExistence(timeout: 5))

        documents.tap()
        XCTAssertTrue(item("smlouva.pdf, soubor").waitForExistence(timeout: 5))
        app.buttons["O složku výš"].firstMatch.tap()
        XCTAssertTrue(letter.waitForExistence(timeout: 5))

        more("Nová složka…")
        let name = app.alerts.textFields.firstMatch
        type("a/b", into: name)
        XCTAssertFalse(app.alerts.buttons["Vytvořit"].isEnabled, "lomítko do názvu nepatří")
        replace(name, with: "Nová")
        snapshot("nová složka")
        app.alerts.buttons["Vytvořit"].tap()
        XCTAssertTrue(item("Nová, složka").waitForExistence(timeout: 5))
        item("Nová, složka").press(forDuration: 1.2)
        app.buttons["Smazat…"].firstMatch.tap()
        confirm("Smazat", message: "Ze serveru to zmizí hned a vrátit to nejde.")
        XCTAssertTrue(item("Nová, složka").waitForNonExistence(timeout: 5))
        documents.press(forDuration: 1.2)
        app.buttons["Smazat…"].firstMatch.tap()
        confirm("Smazat i s obsahem", message: "Složka není prázdná", isWhole: false)
        XCTAssertTrue(documents.waitForNonExistence(timeout: 5))

        // Soubor tu mohl zůstat z minula.
        letter.tap()
        if app.alerts.buttons["Přepsat"].waitForExistence(timeout: 2) { app.alerts.buttons["Přepsat"].tap() }
        XCTAssertTrue(text("Hotovo").waitForExistence(timeout: 10))
        app.buttons["Nahrát"].firstMatch.tap()
        XCTAssertTrue(app.alerts.buttons["Nechat obojí"].waitForExistence(timeout: 5))
        snapshot("stejné jméno")
        app.alerts.buttons["Nechat obojí"].tap()
        XCTAssertTrue(item("zpráva 2.txt, soubor").waitForExistence(timeout: 10))
        snapshot("přenosy")
        app.buttons["Uklidit"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Uklidit"].waitForNonExistence(timeout: 5))
        app.buttons.matching(NSPredicate(format: "label == 'Zavřít'")).firstMatch.tap()
        XCTAssertTrue(letter.waitForNonExistence(timeout: 5))
        XCTAssertTrue(text("Server").isHittable)
    }

    // MARK: - Zámek a okna

    /// Zamčená aplikace nic neukáže, ani po novém spuštění, a otevřený soubor počká.
    func testLock() throws {
        let sample = try XCTUnwrap(Bundle(for: Self.self).url(forResource: "sample", withExtension: "remoteapps"))
        let data = try separateData()
        try seed(data, name: "Tajný server", host: "server.example")
        app.launchEnvironment["REMOTEAPPS_OWNER"] = "ano"
        launch()
        XCTAssertTrue(text("Tajný server").waitForExistence(timeout: 10))
        app.buttons["Další možnosti"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Nastavení…"].firstMatch.waitForExistence(timeout: 5))
        XCTAssertFalse(app.buttons["Zamknout teď"].exists, "bez zapnutého zámku není co zamykat")
        app.buttons["Nastavení…"].firstMatch.tap()
        let toggle = app.switches["Zamykat aplikaci"].firstMatch
        XCTAssertTrue(toggle.waitForExistence(timeout: 5))
        XCTAssertEqual(value(of: toggle), "0")
        toggle.switches.firstMatch.tap()
        XCTAssertTrue(waitFor { value(of: toggle) == "1" })
        snapshot("nastavení se zámkem")
        app.buttons["Hotovo"].firstMatch.tap()

        // Zamčeno je vždycky po spuštění. První pokus je ten, který si aplikace vyžádá sama.
        let unlock = app.buttons["Odemknout"].firstMatch
        app.launchEnvironment["REMOTEAPPS_OWNER"] = "ne,ne,ano"
        launch()
        XCTAssertTrue(unlock.waitForExistence(timeout: 10))
        XCTAssertFalse(text("Tajný server").isHittable)
        unlock.tap()
        sleep(1)
        XCTAssertTrue(unlock.exists, "bez ověření se odemklo")
        XCUIDevice.shared.system.open(sample)
        sleep(4)
        snapshot("zámek")
        // Otevření souboru mohlo aplikaci na chvíli odsunout a návrat si o odemčení řekne sám.
        if unlock.exists {
            XCTAssertFalse(app.secureTextFields["Heslo k souboru"].exists, "soubor se otevřel pod zámkem")
            unlock.tap()
        }
        XCTAssertTrue(app.secureTextFields["Heslo k souboru"].waitForExistence(timeout: 10), "soubor po odemčení nepřišel")
        app.buttons["Zrušit"].firstMatch.tap()
        XCTAssertTrue(waitFor { text("Tajný server").isHittable })

        more("Zamknout teď")
        XCTAssertTrue(unlock.waitForExistence(timeout: 5))
        XCTAssertFalse(text("Tajný server").isHittable)
        unlock.tap()
        XCTAssertTrue(unlock.waitForNonExistence(timeout: 5))
        XCTAssertTrue(waitFor { text("Tajný server").isHittable })
    }

    /// Rozepsaný editor zámek přežije.
    func testLockKeepsWhatIsBeingWritten() throws {
        _ = try separateData()
        app.launchEnvironment["REMOTEAPPS_OWNER"] = "ano"
        launch()
        more("Nastavení…")
        let toggle = app.switches["Zamykat aplikaci"].firstMatch
        XCTAssertTrue(toggle.waitForExistence(timeout: 5))
        toggle.switches.firstMatch.tap()
        XCTAssertTrue(waitFor { value(of: toggle) == "1" })
        pick("Po odchodu z aplikace", "Hned")
        app.buttons["Hotovo"].firstMatch.tap()
        more("Nová složka…")
        type("Rozdělaná", into: app.textFields["Název"])
        XCUIDevice.shared.press(.home)
        sleep(2)
        app.activate()
        // Po návratu se ověří samo.
        XCTAssertTrue(waitFor { app.textFields["Název"].isHittable })
        XCTAssertEqual(app.textFields["Název"].value as? String, "Rozdělaná")
    }

    func testLockNeedsAPasscode() throws {
        _ = try separateData()
        app.launchEnvironment["REMOTEAPPS_OWNER"] = "nic"
        launch()
        more("Nastavení…")
        let toggle = app.switches["Zamykat aplikaci"].firstMatch
        XCTAssertTrue(toggle.waitForExistence(timeout: 5))
        toggle.switches.firstMatch.tap()
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'Zařízení nemá kód'")).firstMatch.waitForExistence(timeout: 5))
        XCTAssertEqual(value(of: toggle), "0")
        snapshot("zámek bez kódu")
    }

    /// Víc oken je jen na iPadu a až po zapnutí.
    func testMoreWindows() throws {
        let data = try separateData(), isPad = UIDevice.current.userInterfaceIdiom == .pad
        try seed(data, name: "Nikdo", host: "127.0.0.1", port: 1)
        launch()
        XCTAssertTrue(text("Nikdo").waitForExistence(timeout: 10))
        let item = app.buttons["Otevřít v novém okně"].firstMatch
        text("Nikdo").press(forDuration: 1.2)
        XCTAssertTrue(app.buttons["Duplikovat"].waitForExistence(timeout: 5))
        XCTAssertFalse(item.exists)
        app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.08)).tap()
        XCTAssertTrue(app.buttons["Duplikovat"].waitForNonExistence(timeout: 5))
        more("Nastavení…")
        XCTAssertTrue(app.switches["Zamykat aplikaci"].firstMatch.waitForExistence(timeout: 5))
        let toggle = app.switches["Víc oken"].firstMatch
        XCTAssertEqual(toggle.exists, isPad)
        guard isPad else { return }
        toggle.switches.firstMatch.tap()
        XCTAssertTrue(waitFor { value(of: toggle) == "1" })
        app.buttons["Hotovo"].firstMatch.tap()
        choose("Otevřít v novém okně", of: "Nikdo")
        let close = app.buttons["Zavřít"].firstMatch
        XCTAssertTrue(close.waitForExistence(timeout: 15))
        snapshot("relace ve vlastním okně")
        close.tap()
        // Okno zmizí a zůstane seznam.
        XCTAssertTrue(close.waitForNonExistence(timeout: 10))
        XCTAssertTrue(waitFor { text("Nikdo").isHittable })
        XCTAssertFalse(app.staticTexts["Připojení skončilo"].exists)
    }

    // MARK: - Editor, údaje a tunely

    /// Údaje pro celou složku dostanou jen zaškrtnutá připojení. Nové připojení ve složce si je vybere samo.
    func testLoginForAFolder() throws {
        let data = try separateData(), home = try seedFolder(data, "Doma"), inner = try seedFolder(data, "Servery", parent: home), logins = data.appending(path: "Logins"), id = UUID().uuidString
        try FileManager.default.createDirectory(at: logins, withIntermediateDirectories: true)
        try JSONSerialization.data(withJSONObject: ["schema": 1, "id": id, "name": "Správce", "username": "spravce"]).write(to: logins.appending(path: "\(id).json"))
        try seed(data, name: "Alfa", host: "alfa.example", folder: home)
        for name in ["Beta", "Cyril"] { try seed(data, name: name, host: "\(name.lowercased()).example", folder: inner) }
        launch()
        XCTAssertTrue(folder("Doma").waitForExistence(timeout: 10))
        folder("Doma").press(forDuration: 1.2)
        app.buttons["Přístupové údaje…"].firstMatch.tap()
        let save = app.buttons["Nastavit"].firstMatch
        XCTAssertTrue(save.waitForExistence(timeout: 5))
        XCTAssertFalse(save.isEnabled, "nic se nemění")
        pick("Přístupové údaje", "Správce")
        XCTAssertTrue(save.isEnabled)
        let last = app.switches.matching(NSPredicate(format: "label BEGINSWITH 'Cyril'")).firstMatch
        for _ in 0..<3 where !last.isHittable { app.swipeUp() }
        last.switches.firstMatch.tap()
        snapshot("údaje pro složku")
        save.tap()
        XCTAssertTrue(app.staticTexts["spravce na alfa.example"].waitForExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["spravce na beta.example"].exists && app.staticTexts["tester na cyril.example"].exists)

        folder("Doma").press(forDuration: 1.2)
        app.buttons["Nové připojení"].firstMatch.tap()
        app.buttons["Terminal / SSH"].firstMatch.tap()
        XCTAssertTrue(app.textFields["Adresa"].waitForExistence(timeout: 5))
        XCTAssertFalse(app.textFields["Uživatel"].exists, "údaje složky se nevybraly")
        XCTAssertTrue(app.staticTexts["Vybrané jsou údaje, které v téhle složce používají ostatní."].exists)
        snapshot("nové připojení ve složce")
        app.buttons["Zrušit"].firstMatch.tap()
    }

    /// V nabídkách se nic nezalomí na dva řádky.
    func testMenusDoNotWrap() throws {
        let data = try separateData()
        try seed(data, name: "Alfa", host: "alfa.example")
        try seed(data, name: "Beta", host: "beta.example", folder: try seedFolder(data, "Doma"), favorite: true)
        launch()
        func check(_ titles: [String], _ what: String) {
            let heights = titles.map { title in
                let item = app.buttons[title].firstMatch
                XCTAssertTrue(item.waitForExistence(timeout: 5), "\(what): chybí \(title)")
                return item.frame.height
            }
            snapshot(what)
            for (title, height) in zip(titles, heights) { XCTAssertEqual(height, heights.min() ?? 0, accuracy: 3, "\(what): \(title) se zalomilo") }
        }
        app.buttons["Další možnosti"].firstMatch.tap()
        check(["Rychlé připojení…", "Nová složka…", "SSH tunely…", "Přístupové údaje…", "Importovat…", "Exportovat…", "Nastavení…", "O aplikaci"], "nabídka ⋯")
        XCTAssertLessThan(app.staticTexts["Synchronizace přes iCloud"].firstMatch.frame.height, 30)
        app.buttons["O aplikaci"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Autor: ElvisEK"].waitForExistence(timeout: 5))
        snapshot("o aplikaci")
        app.buttons["Hotovo"].firstMatch.tap()
        app.buttons["Přidat"].firstMatch.tap()
        check(["Remote Desktop", "VNC / Apple Sharing", "Terminal / SSH", "Web"], "nabídka plus")
        app.buttons["Remote Desktop"].firstMatch.tap()
        app.buttons["Zrušit"].firstMatch.tap()
        text("Alfa").press(forDuration: 1.2)
        check(["Připojit", "Soubory…", "Upravit", "Duplikovat", "Přidat do oblíbených", "Přesunout", "Pořadí", "Smazat"], "nabídka řádku")
        app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.08)).tap()
        XCTAssertTrue(app.buttons["Duplikovat"].waitForNonExistence(timeout: 5))
        // Druhý výskyt je ve složce, ten první v oddílu Oblíbené.
        app.staticTexts.matching(NSPredicate(format: "label == 'Beta'")).element(boundBy: 1).press(forDuration: 1.2)
        check(["Připojit", "Upravit", "Duplikovat", "Odebrat hvězdu", "Přesunout", "Pořadí", "Smazat"], "nabídka oblíbeného")
    }

    /// V úzkém okně iPadu je adresa přes celou šířku a port pod ní, v běžném vedle sebe.
    func testNarrowWindow() throws {
        guard UIDevice.current.userInterfaceIdiom == .pad else { throw XCTSkip("jen iPad") }
        let data = try separateData()
        try seed(data, name: "Web", host: "adresa.firma.example", port: 13389)
        launch()
        let host = app.textFields["Adresa"], port = app.textFields["Port"], window = app.windows.firstMatch
        func isStacked() -> Bool {
            choose("Upravit", of: "Web")
            XCTAssertTrue(host.waitForExistence(timeout: 5))
            sleep(1)
            snapshot("editor, okno \(Int(window.frame.width))")
            defer { app.navigationBars.buttons["Zrušit"].firstMatch.tap() }
            return port.frame.minY > host.frame.maxY
        }
        XCTAssertFalse(isStacked())
        /// Zatáhne za pravý dolní roh okna na místo na obrazovce.
        func resize(to offset: CGVector) {
            let screen = XCUIApplication(bundleIdentifier: "com.apple.springboard")
            window.coordinate(withNormalizedOffset: CGVector(dx: 0.997, dy: 0.997))
                .press(forDuration: 0.6, thenDragTo: screen.coordinate(withNormalizedOffset: offset), withVelocity: 300, thenHoldForDuration: 0.5)
            sleep(2)
        }
        resize(to: CGVector(dx: 0.45, dy: 0.8))
        guard window.frame.width < 500 else { throw XCTSkip("okno se nezmenšilo, má \(window.frame.width)") }
        // Velikost okna si systém pamatuje i pro další testy.
        addTeardownBlock { @MainActor in
            for _ in 0..<3 where window.frame.width < 700 { resize(to: CGVector(dx: 0.99, dy: 0.99)) }
        }
        XCTAssertTrue(isStacked())
    }

    /// Editor všech druhů s přihlášením se na iPadu vejde celý. Na iPhonu se posouvá, ale nic se neztratí.
    func testEditorFits() throws {
        let data = try separateData()
        _ = try seedFolder(data, "Doma")
        let isPad = UIDevice.current.userInterfaceIdiom == .pad
        let kinds = [("windows", "Remote Desktop"), ("macScreenSharing", "VNC / Apple Sharing"), ("ssh", "Terminal / SSH")]
        for (kind, title) in kinds { try seed(data, name: "Ukázka \(title)", host: "ukazka.example", port: 1022, kind: kind) }
        launch()
        for orientation in isPad ? [UIDeviceOrientation.portrait, .landscapeLeft] : [.portrait] {
            XCUIDevice.shared.orientation = orientation
            sleep(1)
            for (_, title) in kinds {
                let row = text("Ukázka \(title)")
                for _ in 0..<3 where !row.isHittable { app.swipeUp() }
                choose("Upravit", of: "Ukázka \(title)")
                let first = app.textFields["Název"], last = app.buttons["Další volby"].firstMatch
                XCTAssertTrue(first.waitForExistence(timeout: 5))
                sleep(1)
                snapshot("editor \(title) \(orientation.isLandscape ? "na šířku" : "na výšku")")
                XCTAssertTrue(app.staticTexts[title].firstMatch.exists, "druh není v titulku")
                if isPad {
                    XCTAssertTrue(first.isHittable && last.exists && last.isHittable, "\(title) se nevejde")
                    let form = app.collectionViews.element(boundBy: app.collectionViews.count - 1).frame
                    XCTAssertLessThanOrEqual(last.frame.maxY, form.maxY, "\(title): poslední řádek je pod okrajem")
                    let top = first.frame.minY
                    app.collectionViews.element(boundBy: app.collectionViews.count - 1).swipeUp()
                    XCTAssertEqual(first.frame.minY, top, accuracy: 2, "\(title): obsah se posouvá")
                } else {
                    for _ in 0..<3 where !(last.exists && last.isHittable) { app.swipeUp() }
                    XCTAssertTrue(last.isHittable)
                    snapshot("editor \(title) dole")
                }
                app.buttons["Zrušit"].firstMatch.tap()
                XCTAssertTrue(first.waitForNonExistence(timeout: 5))
            }
        }
        XCUIDevice.shared.orientation = .portrait
    }

    /// Nové údaje rovnou z editoru: co je v něm napsané, zůstane, a údaje se rovnou vyberou. Heslo se pak nikde neukáže.
    func testLogins() throws {
        _ = try separateData()
        launch()
        app.buttons["Terminal / SSH"].firstMatch.tap()
        type("Server", into: app.textFields["Název"])
        type("server.example", into: app.textFields["Adresa"])
        type("spravce", into: app.textFields["Uživatel"])
        pick("Přístupové údaje", "Nové…")
        XCTAssertTrue(app.staticTexts["Nové přístupové údaje"].waitForExistence(timeout: 5))
        let name = app.textFields.matching(NSPredicate(format: "placeholderValue == 'Třeba Správce serverů'")).firstMatch
        XCTAssertEqual(name.value as? String, "spravce", "jméno se má předvyplnit")
        type("tajne-heslo", into: app.secureTextFields["Heslo"])
        snapshot("nové údaje")
        app.navigationBars["Nové přístupové údaje"].buttons["Uložit"].tap()
        XCTAssertTrue(app.staticTexts["Nové přístupové údaje"].waitForNonExistence(timeout: 5))
        XCTAssertEqual(app.textFields["Adresa"].value as? String, "server.example", "rozepsané se ztratilo")
        XCTAssertFalse(app.textFields["Uživatel"].exists, "vlastní účet se má schovat")
        XCTAssertTrue(app.descendants(matching: .any).matching(NSPredicate(format: "label CONTAINS 'spravce' AND label CONTAINS 'heslo je uložené'")).firstMatch.waitForExistence(timeout: 5))
        snapshot("editor s údaji")
        app.buttons["Uložit"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["spravce na server.example"].waitForExistence(timeout: 5))

        more("Přístupové údaje…")
        let row = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'spravce,'")).firstMatch
        XCTAssertTrue(row.waitForExistence(timeout: 5))
        XCTAssertTrue(row.label.contains("1 připojení"), row.label)
        snapshot("přístupové údaje")
        row.tap()
        XCTAssertTrue(app.staticTexts["uložené"].waitForExistence(timeout: 5))
        XCTAssertEqual(app.secureTextFields.count, 0)
        app.buttons["Odebrat heslo"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["odebere se"].waitForExistence(timeout: 5))
        app.buttons["Vrátit heslo"].firstMatch.tap()
        pick("SSH klíč", "Klíč zařízení")
        let options = app.buttons.matching(NSPredicate(format: "label == 'Možnosti klíče Klíč zařízení'"))
        XCTAssertTrue(options.firstMatch.waitForExistence(timeout: 5))
        snapshot("údaje s klíčem")
        func option(_ title: String) {
            options.allElementsBoundByIndex.last { $0.isHittable }?.tap()
            app.buttons[title].firstMatch.tap()
        }
        option("Zkopírovat veřejný klíč")
        XCTAssertTrue(app.descendants(matching: .any).matching(NSPredicate(format: "label CONTAINS 'Veřejný klíč je ve schránce'")).firstMatch.waitForExistence(timeout: 3))
        snapshot("klíč zkopírovaný")
        option("Zobrazit celý otisk")
        XCTAssertTrue(app.alerts.staticTexts.matching(NSPredicate(format: "label BEGINSWITH %@", "SHA256:".map(String.init).joined(separator: "\u{200B}"))).firstMatch.waitForExistence(timeout: 5))
        snapshot("celý otisk")
        app.alerts.buttons["Hotovo"].firstMatch.tap()
        app.navigationBars["Upravit údaje"].buttons["Uložit"].tap()
        XCTAssertTrue(waitFor { row.exists && row.label.contains("klíč zařízení a heslo") }, row.label)

        // Smazání řekne, koho se to týká, a jméno v připojení zůstane.
        row.press(forDuration: 1.2)
        app.buttons["Smazat…"].firstMatch.tap()
        confirm("Smazat", message: "Používá je: Server. Zůstane v nich jméno a na heslo se aplikace zeptá.", isWhole: false)
        XCTAssertTrue(row.waitForNonExistence(timeout: 5))

        // Ručně napsané jméno a heslo: systém nesmí nabízet, že heslo uloží do svých Hesel.
        app.buttons["Přidat údaje…"].firstMatch.tap()
        type("Ručně", into: app.textFields["Název"])
        type("tester", into: app.textFields["Uživatel"])
        type("Tajne-heslo-1", into: app.secureTextFields["Heslo"])
        app.navigationBars["Nové přístupové údaje"].buttons["Uložit"].tap()
        let typed = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'Ručně' AND label CONTAINS 'heslo je uložené'")).firstMatch
        XCTAssertTrue(typed.waitForExistence(timeout: 5))
        let offer = NSPredicate(format: "label IN {'Uložit heslo?', 'Save Password?'}")
        let system = XCUIApplication(bundleIdentifier: "com.apple.springboard")
        XCTAssertFalse(app.staticTexts.matching(offer).firstMatch.waitForExistence(timeout: 4) || system.staticTexts.matching(offer).firstMatch.exists, "systém nabízí uložit heslo")
        app.buttons["Hotovo"].firstMatch.tap()
        choose("Upravit", of: "Server")
        XCTAssertTrue(app.textFields["Uživatel"].waitForExistence(timeout: 5))
        XCTAssertEqual(app.textFields["Uživatel"].value as? String, "spravce")
    }

    func testTunnels() throws {
        let data = try separateData()
        try seed(data, name: "Mac doma", host: "mac.example", port: 5900, kind: "macScreenSharing")
        launch()
        XCTAssertTrue(text("Mac doma").waitForExistence(timeout: 10))
        more("SSH tunely…")
        XCTAssertTrue(app.buttons["Přidat tunel…"].waitForExistence(timeout: 5))
        snapshot("žádný tunel")
        app.buttons["Přidat tunel…"].tap()
        type("Domů", into: app.textFields["Název"])
        type("brana.example", into: app.textFields["Adresa"])
        let save = app.navigationBars["Nový SSH tunel"].buttons["Uložit"]
        XCTAssertFalse(save.isEnabled, "bez účtu nejde uložit")
        type("tester", into: app.textFields["Uživatel"])
        snapshot("nový tunel")
        save.tap()
        let row = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'Domů'")).firstMatch
        XCTAssertTrue(row.waitForExistence(timeout: 5))
        XCTAssertTrue(row.label.contains("Nepoužívá se"), row.label)
        app.buttons["Hotovo"].firstMatch.tap()

        choose("Upravit", of: "Mac doma")
        pick("SSH tunel", "Domů")
        snapshot("editor s tunelem")
        app.buttons["Uložit"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["tester na mac.example přes SSH"].waitForExistence(timeout: 5))
        more("SSH tunely…")
        XCTAssertTrue(waitFor { row.exists && row.label.contains("1 připojení") })
        snapshot("tunely")
        row.press(forDuration: 1.2)
        app.buttons["Smazat…"].firstMatch.tap()
        confirm("Smazat", message: "Používá ho: Mac doma. Dokud v nich nevybereš jiný, nepřipojí se.", isWhole: false)
        XCTAssertTrue(row.waitForNonExistence(timeout: 5))
        app.buttons["Hotovo"].firstMatch.tap()
        // Bez tunelu se nepřipojí a řekne proč.
        text("Mac doma").tap()
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'Tunel, který připojení používá'")).firstMatch.waitForExistence(timeout: 10))
        snapshot("chybí tunel")
        app.buttons["Zavřít"].firstMatch.tap()
    }

    /// Záloha smazaný tunel uloží jen jednou a řekne, ve kterých připojeních ho je potřeba vybrat.
    func testImportOfADeletedTunnel() throws {
        let data = try separateData(), tunnels = data.appending(path: "Tunnels"), id = UUID().uuidString
        try FileManager.default.createDirectory(at: tunnels, withIntermediateDirectories: true)
        let file = tunnels.appending(path: "\(id).json")
        try JSONSerialization.data(withJSONObject: ["schema": 1, "id": id, "name": "Domů", "host": "brana.example", "port": 22, "username": "tester"] as [String: Any]).write(to: file)
        try seed(data, name: "Alfa", host: "alfa.example", port: 5900, kind: "macScreenSharing", tunnel: id)
        launch()
        XCTAssertTrue(text("Alfa").waitForExistence(timeout: 10))
        export(Self.password)
        app.terminate()
        // Po záloze přibylo připojení a tunel zmizel.
        try seed(data, name: "Beta", host: "beta.example", port: 5900, kind: "macScreenSharing", tunnel: id)
        try FileManager.default.removeItem(at: file)
        launch()
        XCTAssertTrue(text("Beta").waitForExistence(timeout: 10))
        let advice = app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'Jejich tunel tu není'")).firstMatch
        for isFirst in [true, false] {
            importFile(Self.password)
            XCTAssertTrue(app.staticTexts["Už tu jsou: 1"].waitForExistence(timeout: 10))
            for _ in 0..<3 where !advice.exists { app.swipeUp() }
            XCTAssertTrue(advice.waitForExistence(timeout: 5))
            snapshot("náhled bez tunelu")
            XCTAssertEqual(app.buttons["Importovat"].isEnabled, isFirst)
            guard isFirst else { break }
            app.buttons["Importovat"].tap()
            XCTAssertTrue(app.staticTexts["Import je hotový"].waitForExistence(timeout: 10))
            for _ in 0..<3 where !advice.exists { app.swipeUp() }
            XCTAssertTrue(advice.waitForExistence(timeout: 5))
            snapshot("výsledek bez tunelu")
            app.buttons["Hotovo"].tap()
            XCTAssertTrue(advice.waitForNonExistence(timeout: 5))
        }
        app.buttons["Zrušit"].tap()
    }

    /// Stejný účet se stejným klíčem u dvou připojení je jedna položka.
    func testTakeover() throws {
        let data = try separateData()
        for name in ["Alfa", "Beta"] { try seed(data, name: name, host: "\(name.lowercased()).example", deviceKey: true) }
        launch()
        XCTAssertTrue(text("Alfa").waitForExistence(timeout: 10))
        more("Přístupové údaje…")
        app.buttons["Převzít z připojení…"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Pro: Alfa, Beta"].waitForExistence(timeout: 5))
        // Připojení upravené ve starší verzi by se od údajů odpojilo. Bez synchronizace se to stát nemůže.
        let warning = app.staticTexts.matching(NSPredicate(format: "label CONTAINS 'Nejdřív aktualizuj RemoteApps na všech zařízeních'")).firstMatch
        XCTAssertFalse(warning.exists)
        let bar = app.navigationBars["Převzít z připojení"]
        bar.buttons["Zrušit"].tap()
        app.buttons["Hotovo"].firstMatch.tap()
        openSync()
        app.switches["Synchronizovat přes iCloud"].firstMatch.switches.firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Zapnuto"].waitForExistence(timeout: 10))
        app.buttons["Hotovo"].tap()
        more("Přístupové údaje…")
        app.buttons["Převzít z připojení…"].firstMatch.tap()
        XCTAssertTrue(warning.waitForExistence(timeout: 5))
        snapshot("převzetí")
        bar.buttons["Převzít"].tap()
        XCTAssertTrue(bar.buttons["Hotovo"].waitForExistence(timeout: 5))
        snapshot("převzato")
        bar.buttons["Hotovo"].tap()
        let row = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'tester'")).firstMatch
        XCTAssertTrue(waitFor { row.exists && row.label.contains("2 připojení") })
    }

    /// Nové obrazovky s největším písmem.
    func testNewScreensWithTheLargestText() throws {
        let data = try separateData()
        let home = try seedFolder(data, "Doma"), inner = try seedFolder(data, "Servery", parent: home)
        try seed(data, name: "Alfa", host: "alfa.example", folder: inner, favorite: true)
        app.launchArguments += ["-UIPreferredContentSizeCategoryName", "UICTContentSizeCategoryAccessibilityXXXL"]
        launch()
        XCTAssertTrue(text("Alfa").waitForExistence(timeout: 10))
        snapshot("největší písmo: oblíbené")
        app.swipeUp()
        snapshot("největší písmo: vnořené")
        // Podržení seznam, který ještě dojíždí, jen zastaví.
        sleep(1)
        // Alfa z Oblíbených je teď pod horní lištou, kam prst nedosáhne, i když ji XCTest za dostupnou považuje. Podržení by tam
        // jen vrátilo seznam nahoru.
        let edit = app.buttons["Upravit"].firstMatch, rows = app.staticTexts.matching(NSPredicate(format: "label == 'Alfa'"))
        rows.element(boundBy: rows.count - 1).press(forDuration: 1.2)
        XCTAssertTrue(edit.waitForExistence(timeout: 5), "nabídka vnořeného řádku")
        snapshot("největší písmo: nabídka")
        edit.tap()
        XCTAssertTrue(app.textFields["Název"].waitForExistence(timeout: 5))
        app.buttons["Zrušit"].firstMatch.tap()
        for _ in 0..<2 { app.swipeDown() }
        sleep(1)
        choose("Upravit", of: "Alfa")
        XCTAssertTrue(app.textFields["Název"].waitForExistence(timeout: 5))
        snapshot("největší písmo: editor")
        // Vybraná složka je vidět bez odsazení, jinak by z jejího názvu zbyly tři tečky.
        let chosen = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'Složka'")).firstMatch
        for _ in 0..<8 where !(chosen.exists && chosen.isHittable) { app.swipeUp() }
        XCTAssertEqual((chosen.label + value(of: chosen)).components(separatedBy: "Servery").first?.contains("\u{2003}"), false, chosen.label)
        snapshot("největší písmo: editor dole")
        app.buttons["Zrušit"].firstMatch.tap()
        more("Přístupové údaje…")
        sleep(1)
        snapshot("největší písmo: údaje")
    }

    // MARK: - Kroky

    private func launch() {
        app.launchEnvironment["REMOTEAPPS_EXCHANGE"] = "uitest.remoteapps"
        app.launch()
    }

    /// Prázdná složka s daty jen pro tento test; Klíčenka je s ní jen v paměti.
    private func separateData() throws -> URL {
        let data = FileManager.default.temporaryDirectory.appending(path: "data-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: data.appending(path: "Profiles"), withIntermediateDirectories: true)
        addTeardownBlock { try? FileManager.default.removeItem(at: data) }
        app.launchEnvironment["REMOTEAPPS_DATA"] = data.path
        return data
    }

    private func seed(
        _ data: URL, name: String, host: String, port: Int = 22, kind: String = "ssh", folder: String? = nil, favorite: Bool = false, deviceKey: Bool = false,
        tunnel: String? = nil
    ) throws {
        let id = UUID().uuidString
        var profile: [String: Any] = [
            "schema": 1, "id": id, "kind": kind, "name": name, "host": host, "port": port, "username": "tester", "pictureMode": "standard", "sharesClipboard": true,
        ]
        if let folder { profile["folder"] = folder }
        if let tunnel { (profile["schema"], profile["sshTunnel"]) = (2, tunnel) }
        if favorite { profile["favorite"] = true }
        if deviceKey { profile["usesDeviceKey"] = true }
        try JSONSerialization.data(withJSONObject: profile).write(to: data.appending(path: "Profiles/\(id).json"))
    }

    private func seedFolder(_ data: URL, _ name: String, parent: String? = nil) throws -> String {
        let id = UUID().uuidString, folders = data.appending(path: "Folders")
        try FileManager.default.createDirectory(at: folders, withIntermediateDirectories: true)
        var folder: [String: Any] = ["schema": 1, "id": id, "name": name, "icon": "home", "color": "green"]
        if let parent { folder["parent"] = parent }
        try JSONSerialization.data(withJSONObject: folder).write(to: folders.appending(path: "\(id).json"))
        return id
    }

    /// Položka se jmenuje podle toho, jestli je synchronizace zapnutá.
    private func openSync() {
        app.buttons["Další možnosti"].firstMatch.tap()
        let item = app.buttons.matching(NSPredicate(format: "label IN {'Zapnuto', 'Zapnout…'}")).firstMatch
        XCTAssertTrue(item.waitForExistence(timeout: 5))
        item.tap()
    }

    private func more(_ item: String) {
        app.buttons["Další možnosti"].firstMatch.tap()
        let button = app.buttons[item].firstMatch
        XCTAssertTrue(button.waitForExistence(timeout: 5))
        button.tap()
    }

    private func folder(_ name: String) -> XCUIElement { app.buttons["složka.\(name)"].firstMatch }

    private func text(_ name: String) -> XCUIElement { app.staticTexts[name].firstMatch }
    /// Kolikrát je připojení v seznamu; oblíbené je tam dvakrát.
    private func count(_ name: String) -> Int { app.staticTexts.matching(NSPredicate(format: "label == %@", name)).count }
    private func value(of element: XCUIElement) -> String { element.value as? String ?? "" }

    private func waitFor(_ condition: () -> Bool) -> Bool {
        for _ in 0..<25 {
            if condition() { return true }
            usleep(200_000)
        }
        return false
    }

    /// Připojení odshora dolů.
    private func isOrder(_ names: [String]) -> Bool { names.allSatisfy { text($0).exists } && names.sorted { text($0).frame.minY < text($1).frame.minY } == names }
    private func waitForOrder(_ names: [String]) -> Bool { waitFor { isOrder(names) } }

    private func choose(_ action: String, of name: String) {
        text(name).press(forDuration: 1.2)
        let button = app.buttons[action].firstMatch
        XCTAssertTrue(button.waitForExistence(timeout: 5), "v nabídce chybí \(action)")
        button.tap()
    }

    private func order(_ name: String, _ action: String) {
        choose("Pořadí", of: name)
        let button = app.buttons[action].firstMatch
        XCTAssertTrue(button.waitForExistence(timeout: 5))
        button.tap()
    }

    private func favorite(_ name: String) { choose("Přidat do oblíbených", of: name) }

    /// Přetáhne řádek podržením a tažením. Vytížený simulátor někdy stihne dřív otevřít nabídku, pak se to zkusí znovu.
    /// - Parameter height: Kam na cílový prvek: 0 je jeho horní okraj, 1 dolní, mimo ně je okraj řádku.
    private func drag(_ row: XCUIElement, to target: XCUIElement, at height: Double, line: UInt = #line, until isDone: () -> Bool) {
        for _ in 0..<4 {
            let end = target.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: height))
            row.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)).press(forDuration: 0.55, thenDragTo: end, withVelocity: 250, thenHoldForDuration: 0.6)
            if waitFor(isDone) { return }
            while app.buttons["Pořadí"].exists { app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.08)).tap() }
            if app.buttons["Zrušit"].exists { app.buttons["Zrušit"].firstMatch.tap() }
        }
        XCTFail("přetažení se nepovedlo", line: line)
    }

    /// Vybere položku v rozbalovacím výběru.
    private func pick(_ picker: String, _ option: String) {
        let button = app.buttons.matching(NSPredicate(format: "label BEGINSWITH %@", picker)).allElementsBoundByIndex.last { $0.isHittable }
        XCTAssertNotNil(button, "chybí výběr \(picker)")
        button?.tap()
        let item = app.buttons[option].firstMatch
        XCTAssertTrue(item.waitForExistence(timeout: 5), "chybí volba \(option)")
        item.tap()
    }

    private func type(_ text: String, into field: XCUIElement) {
        XCTAssertTrue(field.waitForExistence(timeout: 10))
        field.tap()
        // Nový iPhone místo kláves nejdřív ukáže nápovědu.
        let hint = app.buttons.matching(NSPredicate(format: "label IN {'Continue', 'Pokračovat'}")).firstMatch
        // Nápověda může zmizet dřív, než na ni dojde.
        if hint.exists { hint.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)).tap() }
        field.typeText(text)
    }

    /// Smaže, co v poli je, a napíše jiný text. Text je u pravého okraje, takže klepnutí doprostřed by kurzor dalo před něj.
    private func replace(_ field: XCUIElement, with text: String) {
        XCTAssertTrue(field.waitForExistence(timeout: 10))
        field.coordinate(withNormalizedOffset: CGVector(dx: 0.98, dy: 0.5)).tap()
        field.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 40) + text)
    }

    private func choose(_ name: String) {
        let picker = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'Složka'")).firstMatch
        if !picker.waitForExistence(timeout: 2) || !picker.isHittable { app.swipeUp() }
        picker.tap()
        let option = option(name)
        XCTAssertTrue(option.waitForExistence(timeout: 5))
        option.tap()
    }

    private func move(_ row: XCUIElement, to target: String) {
        row.press(forDuration: 1.2)
        app.buttons["Přesunout"].firstMatch.tap()
        let option = option(target)
        XCTAssertTrue(option.waitForExistence(timeout: 5))
        snapshot("přesun")
        option.tap()
    }

    /// Volba v nabídce složek; podsložky jsou odsazené mezerami.
    private func option(_ name: String) -> XCUIElement { app.buttons.matching(NSPredicate(format: "label ENDSWITH %@ AND NOT label CONTAINS ','", name)).firstMatch }

    private func export(_ password: String) {
        more("Exportovat…")
        type(password, into: app.secureTextFields["Heslo k souboru"])
        XCTAssertFalse(app.buttons["Exportovat"].isEnabled)
        type(password, into: app.secureTextFields["Heslo znovu"])
        snapshot("export")
        app.buttons["Exportovat"].firstMatch.tap()
        // Simulátor si řekne o kód zařízení a přijme jakýkoli.
        let system = XCUIApplication(bundleIdentifier: "com.apple.springboard")
        let code = system.secureTextFields.firstMatch
        if code.waitForExistence(timeout: 10) {
            snapshot("ověření")
            code.tap()
            code.typeText("1234\n")
        }
        XCTAssertTrue(app.secureTextFields["Heslo znovu"].waitForNonExistence(timeout: 20))
    }

    private func importFile(_ password: String) {
        more("Importovat…")
        type(password, into: app.secureTextFields["Heslo k souboru"])
        app.buttons["Otevřít"].firstMatch.tap()
    }

    private func delete(_ name: String) {
        let row = app.staticTexts[name].firstMatch
        row.press(forDuration: 1.2)
        app.buttons["Smazat"].firstMatch.tap()
        confirm("Smazat", message: "Smaže se i uložené heslo.")
        XCTAssertTrue(row.waitForNonExistence(timeout: 5))
    }

    private func deleteFolder(_ name: String, message: String = "Připojení z ní zůstanou, jen budou bez složky.") {
        folder(name).press(forDuration: 1.2)
        app.buttons["Smazat složku"].firstMatch.tap()
        confirm("Smazat složku", message: message)
        XCTAssertTrue(folder(name).waitForNonExistence(timeout: 5))
    }

    private func confirm(_ button: String, message: String, isWhole: Bool = true) {
        // Delší text jako identifikátor XCTest odmítne.
        let text = app.alerts.staticTexts.matching(NSPredicate(format: isWhole ? "label == %@" : "label BEGINSWITH %@", message)).firstMatch
        XCTAssertTrue(text.waitForExistence(timeout: 5), "chybí: \(message)")
        app.alerts.buttons[button].firstMatch.tap()
    }

    private func snapshot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}
