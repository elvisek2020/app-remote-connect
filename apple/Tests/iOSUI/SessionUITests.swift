import XCTest

/// Projde ukázkovou relaci tak, jak by ji ovládal člověk, a uloží snímky obrazovky.
@MainActor
final class SessionUITests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    private func snapshot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    func testDemoSession() {
        let app = XCUIApplication()
        app.launchArguments = ["-demo"]
        app.launch()
        let screen = app.descendants(matching: .any)["Obrazovka vzdáleného počítače"].firstMatch
        XCTAssertTrue(screen.waitForExistence(timeout: 20))
        let keyboardButton = app.buttons["Klávesnice"].firstMatch
        XCTAssertTrue(keyboardButton.waitForExistence(timeout: 20))
        snapshot("1-relace")

        screen.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.6)).tap()
        keyboardButton.tap()
        XCTAssertTrue(app.buttons["lista.Command"].waitForExistence(timeout: 10))
        if app.keyboards.keys["a"].waitForExistence(timeout: 5) {
            app.keyboards.keys["a"].tap()
            app.keyboards.keys["h"].tap()
            app.keyboards.keys["o"].tap()
        }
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
        XCTAssertTrue(app.staticTexts["Zatím žádné připojení"].waitForExistence(timeout: 10))
    }

    func testAddingAMac() {
        let app = XCUIApplication()
        app.launch()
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
        app.buttons["Přidat SSH server"].firstMatch.tap()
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
        XCTAssertTrue(trust.waitForExistence(timeout: 20))
        trust.tap()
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
