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
        app.buttons["SSH server"].firstMatch.tap()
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
        XCTAssertTrue(app.staticTexts["Zatím žádné připojení"].waitForExistence(timeout: 5))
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
        app.buttons["Mac"].firstMatch.tap()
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
        app.buttons["Přidat SSH server"].firstMatch.tap()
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
        let forget = app.buttons["Zapomenout klíč SSH serveru"].firstMatch
        for _ in 0..<3 where !forget.isHittable { app.swipeUp() }
        forget.tap()
        app.buttons["Zapomenout"].firstMatch.tap()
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
        check(["Přidat Mac", "Přidat Windows", "Přidat SSH server"])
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
        app.buttons["SSH server"].firstMatch.tap()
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
        app.buttons["Přidat SSH server"].firstMatch.tap()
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
        guard app.staticTexts["Zatím žádné připojení"].waitForExistence(timeout: 5) else { throw XCTSkip("nějaké připojení tu už je") }
        let buttons = ["Přidat Mac", "Přidat Windows", "Přidat SSH server"].map { app.buttons[$0].firstMatch }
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

    private func seed(_ data: URL, name: String, host: String, port: Int = 22, kind: String = "ssh") throws {
        let id = UUID().uuidString
        let profile: [String: Any] = [
            "schema": 1, "id": id, "kind": kind, "name": name, "host": host, "port": port, "username": "tester", "pictureMode": "standard", "sharesClipboard": true,
        ]
        try JSONSerialization.data(withJSONObject: profile).write(to: data.appending(path: "Profiles/\(id).json"))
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

    private func folder(_ name: String) -> XCUIElement { app.descendants(matching: .any)["složka.\(name)"].firstMatch }

    private func type(_ text: String, into field: XCUIElement) {
        XCTAssertTrue(field.waitForExistence(timeout: 10))
        field.tap()
        // Nový iPhone místo kláves nejdřív ukáže nápovědu.
        let hint = app.buttons.matching(NSPredicate(format: "label IN {'Continue', 'Pokračovat'}")).firstMatch
        if hint.exists { hint.tap() }
        field.typeText(text)
    }

    private func choose(_ name: String) {
        let picker = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'Složka'")).firstMatch
        if !picker.waitForExistence(timeout: 2) || !picker.isHittable { app.swipeUp() }
        picker.tap()
        let option = app.buttons[name].firstMatch
        XCTAssertTrue(option.waitForExistence(timeout: 5))
        option.tap()
    }

    private func move(_ row: XCUIElement, to target: String) {
        row.press(forDuration: 1.2)
        app.buttons["Přesunout do složky"].firstMatch.tap()
        let option = app.buttons[target].firstMatch
        XCTAssertTrue(option.waitForExistence(timeout: 5))
        snapshot("přesun")
        option.tap()
    }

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

    private func confirm(_ button: String, message: String) {
        // Delší text jako identifikátor XCTest odmítne.
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label == %@", message)).firstMatch.waitForExistence(timeout: 5), "chybí: \(message)")
        app.buttons[button].firstMatch.tap()
    }

    private func snapshot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}
