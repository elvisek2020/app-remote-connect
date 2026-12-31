import XCTest

/// Skutečná relace proti zkušebnímu Macu. Spouští ji testing/mac/ui-test.sh, který pak ověří, co na Mac dorazilo. Bez něj se
/// přeskočí.
@MainActor
final class SessionUITests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    private func snapshot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    func testMacSession() throws {
        let environment = ProcessInfo.processInfo.environment
        guard let password = environment["REMOTEAPPS_STANDIN_PASSWORD"], let serverPort = environment["REMOTEAPPS_STANDIN_PORT"]
        else { throw XCTSkip("zkušební Mac neběží") }
        let app = XCUIApplication()
        app.launch()
        app.buttons["Přidat Mac"].firstMatch.tap()
        for (field, text) in [("Adresa", "127.0.0.1"), ("Uživatel na Macu", "tester")] {
            app.textFields[field].tap()
            app.textFields[field].typeText(text)
        }
        let port = app.textFields["Port"].firstMatch
        XCTAssertEqual(port.value as? String, "5900")
        /// Ťuknutí dá kurzor jednou před číslo a jednou za něj, proto se maže, dokud v poli nějaké je.
        func enter(port text: String) {
            for attempt in 0..<6 where (port.value as? String ?? "").contains(where: \.isNumber) {
                if attempt > 0 { port.coordinate(withNormalizedOffset: CGVector(dx: attempt % 2 == 0 ? 0.5 : 0.99, dy: 0.5)).tap() }
                port.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 6))
            }
            port.typeText(text)
            XCTAssertEqual(port.value as? String, text)
        }
        port.tap()
        enter(port: "70000")
        XCTAssertFalse(app.buttons["Uložit"].isEnabled, "neplatný port nesmí jít uložit")
        enter(port: serverPort)
        snapshot("0-port")
        app.buttons["Uložit"].tap()
        // Neobvyklý port je vidět i v seznamu.
        let row = app.staticTexts["tester na 127.0.0.1:\(serverPort)"].firstMatch
        XCTAssertTrue(row.waitForExistence(timeout: 10))
        row.tap()
        let secret = app.secureTextFields["Heslo"]
        XCTAssertTrue(secret.waitForExistence(timeout: 20))
        secret.tap()
        secret.typeText(password)
        let save = app.switches["Uložit do Klíčenky"].firstMatch
        if save.value as? String == "1" { save.switches.firstMatch.tap() }
        app.buttons["Připojit"].tap()
        let screen = app.descendants(matching: .any)["Obrazovka vzdáleného počítače"].firstMatch
        XCTAssertTrue(screen.waitForExistence(timeout: 20))
        let keyboardButton = app.buttons["Klávesnice"].firstMatch
        XCTAssertTrue(keyboardButton.waitForExistence(timeout: 20))
        snapshot("1-relace")

        screen.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.6)).tap()
        keyboardButton.tap()
        XCTAssertTrue(app.buttons["lista.Command"].waitForExistence(timeout: 10))
        // Nový iPhone místo kláves nejdřív ukáže nápovědu.
        let hint = app.buttons.matching(NSPredicate(format: "label IN {'Continue', 'Pokračovat'}")).firstMatch
        if hint.waitForExistence(timeout: 3) { hint.tap() }
        XCTAssertTrue(app.keyboards.keys["a"].waitForExistence(timeout: 5), "klávesnice se neukázala")
        for key in ["a", "h", "o"] { app.keyboards.keys[key].tap() }
        // Česká klávesnice iOS: háček se píše až za písmeno.
        if app.keyboards.keys["ˇ"].exists {
            app.keyboards.keys["c"].tap()
            app.keyboards.keys["ˇ"].tap()
        }
        app.buttons["lista.Command"].tap()
        XCTAssertEqual(app.buttons["lista.Command"].value as? String, "Pro další klávesu")
        snapshot("2-klavesnice")
        app.buttons["lista.Tabulátor"].tap()
        XCTAssertEqual(app.buttons["lista.Command"].value as? String, "Vypnuto")
        keyboardButton.tap()
        screen.pinch(withScale: 2.5, velocity: 2)
        snapshot("3-priblizeni")

        app.buttons["Odpojit"].firstMatch.tap()
        XCTAssertTrue(row.waitForExistence(timeout: 10))
    }

    func testAddingAMac() {
        let app = XCUIApplication()
        app.launch()
        XCTAssertTrue(app.staticTexts["Zatím žádné připojení"].waitForExistence(timeout: 10))
        snapshot("0-prazdna-knihovna")
        app.buttons["Přidat Mac"].firstMatch.tap()
        let save = app.buttons["Uložit"]
        XCTAssertTrue(save.waitForExistence(timeout: 10))
        XCTAssertFalse(save.isEnabled)
        snapshot("4-novy-mac")
        app.buttons["Zrušit"].tap()

        app.buttons["Přidat Windows"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Nové Windows"].waitForExistence(timeout: 10))
        snapshot("5-nove-windows")
        app.buttons["Zrušit"].tap()
    }
}

/// Skutečná relace RDP proti serveru z testing/rdp/app-test.sh serve. Bez něj se přeskočí.
@MainActor
final class WindowsUITests: XCTestCase {
    func testWindowsSession() throws {
        let environment = ProcessInfo.processInfo.environment
        guard let password = environment["RDP_TEST_PASSWORD"] else { throw XCTSkip("server neběží") }
        continueAfterFailure = false
        let app = XCUIApplication()
        app.launch()
        app.buttons["Přidat Windows"].firstMatch.tap()
        for (field, text) in [("Adresa", "127.0.0.1"), ("Uživatel", "tester")] {
            app.textFields[field].tap()
            app.textFields[field].typeText(text)
        }
        let port = app.textFields["Port"]
        port.doubleTap()
        port.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 5) + "13389")
        app.buttons["Uložit"].tap()

        app.staticTexts["127.0.0.1"].firstMatch.tap()
        let secret = app.secureTextFields["Heslo"]
        XCTAssertTrue(secret.waitForExistence(timeout: 20))
        secret.tap()
        secret.typeText(password)
        let save = app.switches["Uložit do Klíčenky"].firstMatch
        if save.value as? String == "1" { save.switches.firstMatch.tap() }
        app.buttons["Připojit"].tap()
        let trust = app.buttons["Otisk souhlasí, pokračovat"]
        XCTAssertTrue(trust.waitForExistence(timeout: 20))
        snapshot("6-certifikat")
        trust.tap()
        XCTAssertTrue(app.buttons["Klávesnice"].firstMatch.waitForExistence(timeout: 30))
        sleep(3)
        snapshot("7-windows")
        app.buttons["Klávesnice"].firstMatch.tap()
        XCTAssertTrue(app.buttons["lista.Klávesa Windows"].waitForExistence(timeout: 10))
        app.buttons["lista.Alt"].tap()
        app.buttons["lista.Tabulátor"].tap()
        XCTAssertEqual(app.buttons["lista.Alt"].value as? String, "Vypnuto")
        snapshot("8-klavesy")
        app.buttons["Odpojit"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["127.0.0.1"].firstMatch.waitForExistence(timeout: 10))
    }

    private func snapshot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}

/// Skutečný terminál proti serveru z testing/ssh/test.sh serve. Bez něj se přeskočí.
@MainActor
final class TerminalUITests: XCTestCase {
    func testTerminal() throws {
        guard let password = ProcessInfo.processInfo.environment["SSH_TEST_PASSWORD"] else { throw XCTSkip("server neběží") }
        continueAfterFailure = false
        let app = XCUIApplication()
        app.launch()
        addServer(in: app)
        for (field, text) in [("Adresa", "127.0.0.1"), ("Uživatel", "tester")] {
            app.textFields[field].tap()
            app.textFields[field].typeText(text)
        }
        let port = app.textFields["Port"]
        // V poli je 22. Ťuknutí dá kurzor na iPadu před číslo, na iPhonu za něj.
        port.coordinate(withNormalizedOffset: CGVector(dx: 0.99, dy: 0.5)).tap()
        port.typeText("122")
        if port.value as? String != "12222" {
            port.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 5) + "12222")
        }
        port.typeText("99")
        XCTAssertFalse(app.buttons["Uložit"].isEnabled, "neplatný port nesmí jít uložit")
        port.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 2))
        XCTAssertEqual(port.value as? String, "12222")
        XCTAssertTrue(app.buttons["Uložit"].isEnabled)
        snapshot("1-ssh")
        app.buttons["Uložit"].tap()

        app.staticTexts["127.0.0.1"].firstMatch.tap()
        let trust = app.buttons["Otisk souhlasí, pokračovat"]
        // Otisk už mohl schválit předchozí test.
        if trust.waitForExistence(timeout: 6) { trust.tap() }
        let secret = app.secureTextFields["Heslo"]
        XCTAssertTrue(secret.waitForExistence(timeout: 20))
        secret.tap()
        secret.typeText(password)
        app.buttons["Připojit"].tap()
        let notice = app.alerts.buttons["OK"]
        if notice.waitForExistence(timeout: 5) { notice.tap() }
        sleep(2)
        let hint = app.buttons["Continue"]
        if hint.exists { hint.tap() }
        app.typeText("clear; echo 'Příliš žluťoučký kůň'; stty size; ls -la --color /etc | tail -5\n")
        sleep(2)
        snapshot("2-terminal")
        app.typeText("htop\n")
        sleep(3)
        snapshot("3-htop")
        app.typeText("q")
        app.buttons["Zvětšit písmo"].tap()
        app.buttons["Zvětšit písmo"].tap()
        // Schovaná klávesnice se po změně písma nesmí sama vrátit, ťuknutí do terminálu ji vrátí.
        let toggle = app.buttons["Klávesnice"]
        toggle.tap()
        XCTAssertTrue(waitForKeys(false, in: app))
        app.buttons["Zmenšit písmo"].tap()
        sleep(1)
        XCTAssertFalse(keysAreShown(in: app))
        app.buttons["Zvětšit písmo"].tap()
        app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.6)).tap()
        XCTAssertTrue(waitForKeys(true, in: app), "klávesy se po ťuknutí nevrátily")
        toggle.tap()
        XCTAssertTrue(waitForKeys(false, in: app))
        toggle.tap()
        XCTAssertTrue(waitForKeys(true, in: app), "klávesy se po stisku tlačítka nevrátily")
        app.typeText("clear; stty size; vim -u DEFAULTS +'set number' /etc/passwd\n")
        sleep(3)
        snapshot("4-vim")
        app.typeText(":q!\n")
        sleep(1)
        app.typeText("exit\n")
        XCTAssertTrue(app.staticTexts["Terminál skončil"].waitForExistence(timeout: 10))
        XCTAssertTrue(waitForKeys(false, in: app))
        snapshot("5-konec")
        app.buttons["Připojit znovu"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Připojit znovu"].firstMatch.waitForNonExistence(timeout: 10))
        XCTAssertTrue(waitForKeys(true, in: app))
        app.buttons["Odpojit"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["127.0.0.1"].firstMatch.waitForExistence(timeout: 10))
    }

    /// Vloží zašifrovaný klíč ze schránky, uloží ho bez hesla, připojí se jím a zase ho smaže.
    func testImportedKey() throws {
        let environment = ProcessInfo.processInfo.environment
        guard let encoded = environment["SSH_TEST_KEY"], let data = Data(base64Encoded: encoded) else { throw XCTSkip("server neběží") }
        continueAfterFailure = false
        UIPasteboard.general.string = String(decoding: data, as: UTF8.self)
        let app = XCUIApplication()
        app.launch()
        addServer(in: app)
        for (field, text) in [("Adresa", "127.0.0.1"), ("Název", "Klíčem"), ("Uživatel", "tester")] {
            app.textFields[field].tap()
            app.textFields[field].typeText(text)
        }
        let port = app.textFields["Port"]
        port.coordinate(withNormalizedOffset: CGVector(dx: 0.99, dy: 0.5)).tap()
        port.typeText("122")
        if port.value as? String != "12222" {
            port.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 5) + "12222")
        }
        let importButton = app.buttons["Importovat klíč…"]
        if !importButton.isHittable { app.swipeUp() }
        importButton.tap()
        snapshot("1-import")
        let paste = app.buttons.matching(NSPredicate(format: "label IN {'Ze schránky', 'Vložit', 'Paste'}")).firstMatch
        XCTAssertTrue(paste.waitForExistence(timeout: 5))
        paste.coordinate(withNormalizedOffset: CGVector(dx: 0.9, dy: 0.5)).tap()
        // Pole Název má i editor pod tímto listem.
        let name = app.textFields.matching(NSPredicate(format: "placeholderValue == 'Třeba Domácí servery'")).firstMatch
        XCTAssertTrue(app.secureTextFields["Heslo ke klíči"].waitForExistence(timeout: 10))
        name.tap()
        name.typeText("Domov")
        let secret = app.secureTextFields["Heslo ke klíči"]
        secret.tap()
        secret.typeText("spatne")
        app.switches["Uložit heslo do Klíčenky"].switches.firstMatch.tap()
        app.buttons["Importovat"].tap()
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'Heslo ke klíči nesouhlasí'")).firstMatch.waitForExistence(timeout: 10))
        snapshot("2-spatne")
        secret.tap()
        secret.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 8) + "tajne")
        app.buttons["Importovat"].tap()
        XCTAssertTrue(app.buttons["Smazat klíč ze zařízení"].waitForExistence(timeout: 10))
        snapshot("3-vybrany")
        app.buttons["Uložit"].tap()

        app.staticTexts["Klíčem"].firstMatch.tap()
        let trust = app.buttons["Otisk souhlasí, pokračovat"]
        // Otisk už mohl schválit předchozí test.
        if trust.waitForExistence(timeout: 6) { trust.tap() }
        XCTAssertTrue(secret.waitForExistence(timeout: 20))
        snapshot("4-heslo")
        secret.tap()
        secret.typeText("tajne")
        app.buttons["Připojit"].tap()
        XCTAssertTrue(waitForKeys(true, in: app))
        XCTAssertTrue(secret.waitForNonExistence(timeout: 10))
        XCTAssertFalse(app.secureTextFields["Heslo"].exists)
        sleep(2)
        snapshot("5-terminal")
        app.buttons["Odpojit"].firstMatch.tap()

        let row = app.staticTexts["Klíčem"].firstMatch
        XCTAssertTrue(row.waitForExistence(timeout: 10))
        row.press(forDuration: 1.2)
        app.buttons["Upravit"].firstMatch.tap()
        let delete = app.buttons["Smazat klíč ze zařízení"]
        XCTAssertTrue(delete.waitForExistence(timeout: 10))
        if !delete.isHittable { app.swipeUp() }
        delete.tap()
        app.buttons["Smazat"].firstMatch.tap()
        XCTAssertTrue(delete.waitForNonExistence(timeout: 5))
        snapshot("6-smazany")
    }

    /// Vybere klíč v aplikaci Soubory. Soubor klic_ui tam musí být předem.
    func testImportFromFile() throws {
        guard ProcessInfo.processInfo.environment["SSH_TEST_FILE"] != nil else { throw XCTSkip("soubor není připravený") }
        continueAfterFailure = false
        let app = XCUIApplication()
        app.launch()
        addServer(in: app)
        app.buttons["Importovat klíč…"].tap()
        app.buttons["Vybrat soubor…"].tap()
        let file = app.cells.matching(NSPredicate(format: "label BEGINSWITH 'klic_ui' OR identifier BEGINSWITH 'klic_ui'")).firstMatch
        if !file.waitForExistence(timeout: 8) {
            // Nejdřív na seznam míst a do úložiště zařízení.
            let browse = app.buttons.matching(NSPredicate(format: "label IN {'Prohlížení', 'Procházet', 'Browse'}")).firstMatch
            if browse.exists { browse.tap() }
            let local = app.cells.matching(NSPredicate(format: "label CONTAINS 'iPhonu' OR label CONTAINS 'iPadu' OR label BEGINSWITH 'On My'")).firstMatch
            if local.waitForExistence(timeout: 5) { local.tap() }
        }
        snapshot("1-soubory")
        XCTAssertTrue(file.waitForExistence(timeout: 8))
        file.tap()
        let open = app.buttons.matching(NSPredicate(format: "label IN {'Otevřít', 'Open'}")).firstMatch
        if open.waitForExistence(timeout: 2), open.isHittable { open.tap() }
        let name = app.textFields.matching(NSPredicate(format: "placeholderValue == 'Třeba Domácí servery'")).firstMatch
        XCTAssertTrue(name.waitForExistence(timeout: 8))
        XCTAssertEqual(name.value as? String, "klic_ui")
        app.buttons["Importovat"].tap()
        let delete = app.buttons["Smazat klíč ze zařízení"]
        XCTAssertTrue(delete.waitForExistence(timeout: 10))
        snapshot("2-vybrany")
        if !delete.isHittable { app.swipeUp() }
        delete.tap()
        app.buttons["Smazat"].firstMatch.tap()
        XCTAssertTrue(delete.waitForNonExistence(timeout: 5))
    }

    /// Tlačítko na úvodní obrazovce, nebo nabídka, když už tu nějaké připojení je.
    private func addServer(in app: XCUIApplication) {
        let first = app.buttons["Přidat SSH server"].firstMatch
        if first.waitForExistence(timeout: 3) { return first.tap() }
        app.buttons["Přidat"].firstMatch.tap()
        app.buttons["SSH server"].firstMatch.tap()
    }

    /// S hardwarovou klávesnicí zbude na iPadu u okraje jen lišta s Esc a šipkami.
    private func keysAreShown(in app: XCUIApplication) -> Bool {
        let keyboard = app.keyboards.firstMatch
        return keyboard.exists && keyboard.frame.height > 120
    }

    private func waitForKeys(_ shown: Bool, in app: XCUIApplication) -> Bool {
        for _ in 0..<20 {
            if keysAreShown(in: app) == shown { return true }
            usleep(250_000)
        }
        return false
    }

    private func snapshot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }
}
