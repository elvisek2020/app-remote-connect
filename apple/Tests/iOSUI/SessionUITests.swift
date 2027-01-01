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
        app.launchArguments += ["-showsPictureMeter", "<true/>"]
        app.launch()
        // Když tu z dřívějška nějaké připojení je, přidává se z nabídky.
        let first = app.buttons["VNC / Apple Sharing"].firstMatch
        if first.waitForExistence(timeout: 3) { first.tap() } else {
            app.buttons["Přidat"].firstMatch.tap()
            app.buttons["VNC / Apple Sharing"].firstMatch.tap()
        }
        for (field, text) in [("Adresa", "127.0.0.1"), ("Uživatel", "tester")] {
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
        let meter = app.staticTexts["měření"].firstMatch
        XCTAssertTrue(meter.waitForExistence(timeout: 10), "měření obrazu chybí")
        XCTAssertTrue(meter.label.contains("celkem") && meter.label.contains(" × "), meter.label)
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
        // Ať je na snímku klávesa až po doznění stisku.
        sleep(1)
        snapshot("2-klavesnice")
        app.buttons["lista.Tabulátor"].tap()
        XCTAssertEqual(app.buttons["lista.Command"].value as? String, "Vypnuto")
        // Na šířku na iPhonu převezme zavření i skrytí klávesnice lišta kláves, aby z obrazu něco zbylo.
        addTeardownBlock { @MainActor in XCUIDevice.shared.orientation = .portrait }
        XCUIDevice.shared.orientation = .landscapeLeft
        sleep(2)
        XCTAssertTrue(app.buttons.matching(NSPredicate(format: "label == 'Odpojit'")).firstMatch.isHittable)
        XCTAssertLessThanOrEqual(app.descendants(matching: .any)["lista"].firstMatch.frame.maxY, app.keyboards.firstMatch.frame.minY + 0.5)
        snapshot("2-klavesnice-na-sirku")
        app.buttons["lista.Skrýt klávesnici"].tap()
        XCTAssertTrue(app.buttons["lista.Command"].waitForNonExistence(timeout: 5))
        XCUIDevice.shared.orientation = .portrait
        sleep(2)
        screen.pinch(withScale: 2.5, velocity: 2)
        snapshot("3-priblizeni")

        app.buttons["Odpojit"].firstMatch.tap()
        XCTAssertTrue(row.waitForExistence(timeout: 10))
    }

    func testAddingAMac() {
        let app = XCUIApplication()
        app.launch()
        XCTAssertTrue(app.staticTexts["Přidej první připojení"].waitForExistence(timeout: 10))
        snapshot("0-prazdna-knihovna")
        app.buttons["VNC / Apple Sharing"].firstMatch.tap()
        let save = app.buttons["Uložit"]
        XCTAssertTrue(save.waitForExistence(timeout: 10))
        XCTAssertFalse(save.isEnabled)
        snapshot("4-novy-mac")
        app.buttons["Zrušit"].tap()

        app.buttons["Remote Desktop"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Nové připojení"].waitForExistence(timeout: 10))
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
        app.buttons["Remote Desktop"].firstMatch.tap()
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
        enter(port: "70000", in: app)
        XCTAssertFalse(app.buttons["Uložit"].isEnabled, "neplatný port nesmí jít uložit")
        enter(port: serverPort, in: app)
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
        checkStatusButtons("Připojit znovu", in: app)
        app.buttons["Připojit znovu"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Připojit znovu"].firstMatch.waitForNonExistence(timeout: 10))
        XCTAssertTrue(waitForKeys(true, in: app))
        app.buttons["Odpojit"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["127.0.0.1"].firstMatch.waitForExistence(timeout: 10))
    }

    /// Lišta kláves ani klávesnice nesmí zakrýt text, na výšku ani na šířku, a její klávesy musí dojít na server.
    func testKeyBar() throws {
        guard let password = ProcessInfo.processInfo.environment["SSH_TEST_PASSWORD"] else { throw XCTSkip("server neběží") }
        continueAfterFailure = false
        // Vlastní data: v delším seznamu by na šířku nebylo připojení po zavření relace vidět.
        let data = FileManager.default.temporaryDirectory.appending(path: "data-\(UUID().uuidString)")
        addTeardownBlock { @MainActor in
            XCUIDevice.shared.orientation = .portrait
            try? FileManager.default.removeItem(at: data)
        }
        let app = XCUIApplication()
        app.launchEnvironment["REMOTEAPPS_DATA"] = data.path
        app.launch()
        addServer(in: app)
        for (field, text) in [("Adresa", "127.0.0.1"), ("Název", "Lišta"), ("Uživatel", "tester")] {
            app.textFields[field].tap()
            app.textFields[field].typeText(text)
        }
        enter(port: serverPort, in: app)
        app.buttons["Uložit"].tap()
        app.staticTexts["Lišta"].firstMatch.tap()
        let trust = app.buttons["Otisk souhlasí, pokračovat"]
        if trust.waitForExistence(timeout: 6) { trust.tap() }
        let secret = app.secureTextFields["Heslo"]
        XCTAssertTrue(secret.waitForExistence(timeout: 20))
        secret.tap()
        secret.typeText(password)
        let save = app.switches["Uložit do Klíčenky"].firstMatch
        if save.value as? String == "1" { save.switches.firstMatch.tap() }
        app.buttons["Připojit"].tap()
        XCTAssertTrue(key("Control", in: app).waitForExistence(timeout: 20))
        let hint = app.buttons.matching(NSPredicate(format: "label IN {'Continue', 'Pokračovat'}")).firstMatch
        if hint.waitForExistence(timeout: 3) { hint.tap() }
        XCTAssertTrue(waitForKeys(true, in: app))

        // Odpovědi serveru se čtou z názvu okna v záhlaví. Vlastní výzva ho nepřepisuje.
        app.typeText("PS1='$ '; clear\n")
        func reports(_ text: String) -> Bool { app.staticTexts[text].firstMatch.waitForExistence(timeout: 10) }

        // Ctrl z lišty platí pro písmeno ze softwarové klávesnice, zamčený drží dál.
        app.typeText(#"bash -c 'trap "printf \"\\e]0;preruseno\\a\"; exit" INT; while :; do sleep 0.1; done'"# + "\n")
        sleep(1)
        key("Control", in: app).tap()
        XCTAssertEqual(key("Control", in: app).value as? String, "Pro další klávesu")
        app.keyboards.keys["c"].tap()
        XCTAssertTrue(reports("preruseno"), "Ctrl+C na server nedošlo")
        XCTAssertEqual(key("Control", in: app).value as? String, "Vypnuto")
        for _ in 0..<2 { key("Control", in: app).tap() }
        for _ in 0..<2 { app.keyboards.keys["c"].tap() }
        XCTAssertEqual(key("Control", in: app).value as? String, "Zamčeno")
        key("Control", in: app).tap()

        // Šipky podle režimu programu, s Ctrl a při držení opakovaně.
        func answers(_ title: String, _ press: () -> Void) {
            app.typeText(#"IFS= read -rsn 200 -t 4 k; printf '\e]0;%q\a' "$k""# + "\n")
            usleep(500_000)
            press()
            XCTAssertTrue(reports(title), "čekal jsem \(title)")
        }
        answers(#"$'\E[A'"#) { key("Šipka nahoru", in: app).tap() }
        app.typeText(#"printf '\e[?1h'"# + "\n")
        answers(#"$'\EOA'"#) { key("Šipka nahoru", in: app).tap() }
        app.typeText(#"printf '\e[?1l'"# + "\n")
        answers(#"$'\E[1;5D'"#) {
            key("Control", in: app).tap()
            key("Šipka vlevo", in: app).tap()
        }
        app.typeText(#"IFS= read -rsn 200 -t 5 k; [ ${#k} -ge 12 ] && printf '\e]0;opakuje\a'"# + "\n")
        usleep(500_000)
        key("Šipka dolů", in: app).press(forDuration: 2)
        XCTAssertTrue(reports("opakuje"), "držená šipka se neopakuje")

        // Když prst z držené klávesy sjede, další ťuknutí se nesmí ztratit.
        app.typeText("IFS= read -rsn 900 -t 5 k\n")
        usleep(500_000)
        key("Šipka nahoru", in: app).press(forDuration: 1.2, thenDragTo: app.descendants(matching: .any)["terminál"].firstMatch)
        sleep(5)
        answers(#"$'\E[A'"#) { key("Šipka nahoru", in: app).tap() }
        // Ctrl pro další klávesu platí po celou dobu, co ji uživatel drží.
        app.typeText(#"IFS= read -rsn 900 -t 5 k; e=$'\e[1;5D'; k=${k//"$e"/x}; [[ $k == xxx* && -z ${k//x/} ]] && printf '\e]0;drzi ctrl\a'"# + "\n")
        usleep(500_000)
        key("Control", in: app).tap()
        key("Šipka vlevo", in: app).press(forDuration: 1.5)
        XCTAssertTrue(reports("drzi ctrl"), "držená šipka ztratila Ctrl")
        XCTAssertEqual(key("Control", in: app).value as? String, "Vypnuto")
        // Mazání ho spotřebuje, takže další písmeno už je obyčejné.
        answers(#"$'\177d'"#) {
            key("Control", in: app).tap()
            app.keyboards.descendants(matching: .any).matching(NSPredicate(format: "identifier ==[c] 'delete' OR label IN[c] {'delete', 'smazat', 'vymazat'}")).firstMatch.tap()
            XCTAssertEqual(key("Control", in: app).value as? String, "Vypnuto")
            app.keyboards.keys["d"].tap()
        }

        app.typeText("clear; ls -la --color /etc | tail -40; echo 'Příliš žluťoučký kůň'\n")
        sleep(1)
        checkLayout(in: app)
        if UIDevice.current.userInterfaceIdiom == .phone, app.frame.width >= 390 {
            // Všechny běžné klávesy jsou vidět bez posouvání.
            XCTAssertLessThanOrEqual(key("Pomlčka", in: app).frame.maxX, key("Skrýt klávesnici", in: app).frame.minX + 0.5)
        }
        snapshot("1-lista-na-vysku")
        // Dlouhé podržení pořád nabízí výběr a vložení.
        app.descendants(matching: .any)["terminál"].firstMatch.press(forDuration: 1)
        XCTAssertTrue(app.menuItems.firstMatch.waitForExistence(timeout: 5), "nabídka s výběrem a vložením se neukázala")
        snapshot("2-nabidka")
        app.typeText("\n")

        XCUIDevice.shared.orientation = .landscapeLeft
        sleep(2)
        app.typeText("echo posledni radek\n")
        sleep(1)
        checkLayout(in: app)
        snapshot("3-lista-na-sirku")
        app.typeText(#"set -- $(stty size); printf '\e]0;radku %s\a' $(($1 >= 8))"# + "\n")
        sleep(1)
        XCTAssertTrue(app.buttons.matching(NSPredicate(format: "label == 'Odpojit'")).firstMatch.isHittable)
        app.buttons["lista.Skrýt klávesnici"].tap()
        XCTAssertTrue(waitForKeys(false, in: app))
        XCTAssertTrue(reports("radku 1"), "na šířku je vidět méně než 8 řádků")
        XCTAssertFalse(app.descendants(matching: .any)["lista"].exists)
        snapshot("4-bez-klavesnice")
        app.buttons["Klávesnice"].firstMatch.tap()
        XCTAssertTrue(waitForKeys(true, in: app))
        app.typeText("exit\n")
        XCTAssertTrue(app.staticTexts["Terminál skončil"].waitForExistence(timeout: 10))
        XCTAssertTrue(waitForKeys(false, in: app))
        checkStatusButtons("Připojit znovu", in: app)
        snapshot("5-konec-na-sirku")
        app.buttons["Zavřít"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Lišta"].firstMatch.waitForExistence(timeout: 10))
    }

    /// Adresu připojení změnilo během relace jiné zařízení. Relace doběhne se starou, ale „Připojit znovu“ už jde na novou.
    func testReconnectingUsesTheCurrentAddress() throws {
        guard let password = ProcessInfo.processInfo.environment["SSH_TEST_PASSWORD"] else { throw XCTSkip("server neběží") }
        continueAfterFailure = false
        let data = FileManager.default.temporaryDirectory.appending(path: "data-\(UUID().uuidString)")
        addTeardownBlock { try? FileManager.default.removeItem(at: data) }
        let app = XCUIApplication()
        app.launchEnvironment = ["REMOTEAPPS_DATA": data.path, "REMOTEAPPS_REMOTE_HOST": "localhost"]
        app.launch()
        addServer(in: app)
        for (field, text) in [("Adresa", "127.0.0.1"), ("Název", "Přestěhovaný"), ("Uživatel", "tester")] {
            app.textFields[field].tap()
            app.textFields[field].typeText(text)
        }
        enter(port: serverPort, in: app)
        app.buttons["Uložit"].tap()
        app.staticTexts["Přestěhovaný"].firstMatch.tap()
        let trust = app.buttons["Otisk souhlasí, pokračovat"]
        XCTAssertTrue(trust.waitForExistence(timeout: 20))
        func names(_ server: String) -> Bool { app.staticTexts.matching(NSPredicate(format: "label CONTAINS %@", server)).firstMatch.exists }
        XCTAssertTrue(names("127.0.0.1:\(serverPort)"))
        trust.tap()
        let secret = app.secureTextFields["Heslo"]
        XCTAssertTrue(secret.waitForExistence(timeout: 20))
        secret.tap()
        secret.typeText(password)
        app.buttons["Připojit"].tap()
        XCTAssertTrue(waitForKeys(true, in: app))
        // „Jiné zařízení“ zapíše změnu dvě vteřiny po připojení a aplikace si ji přečte při návratu do popředí.
        sleep(4)
        XCUIDevice.shared.press(.home)
        sleep(1)
        app.activate()
        XCTAssertTrue(waitForKeys(true, in: app), "změna odjinud nesmí běžící relaci přerušit")
        app.typeText("exit\n")
        XCTAssertTrue(app.staticTexts["Terminál skončil"].waitForExistence(timeout: 10))
        app.buttons["Připojit znovu"].firstMatch.tap()
        // Pod novou adresou aplikace server ještě nezná.
        XCTAssertTrue(trust.waitForExistence(timeout: 20), "připojuje se dál na starou adresu")
        XCTAssertTrue(names("localhost:\(serverPort)"))
        snapshot("nová adresa")
        // Stejné tlačítko má i karta pod listem.
        app.navigationBars.buttons["Zrušit"].firstMatch.tap()
        XCTAssertTrue(app.buttons["Zavřít"].firstMatch.waitForExistence(timeout: 10))
        app.buttons["Zavřít"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["tester na localhost:\(serverPort)"].firstMatch.waitForExistence(timeout: 10))
    }

    /// Neúspěšné připojení má dlouhý text, tlačítka se přesto musí vejít i na šířku. Server nepotřebuje.
    func testFailureCard() {
        continueAfterFailure = false
        addTeardownBlock { @MainActor in XCUIDevice.shared.orientation = .portrait }
        let app = XCUIApplication()
        app.launch()
        addServer(in: app)
        for (field, text) in [("Adresa", "127.0.0.1"), ("Název", "Nikdo"), ("Uživatel", "tester")] {
            app.textFields[field].tap()
            app.textFields[field].typeText(text)
        }
        enter(port: "1", in: app)
        app.buttons["Uložit"].tap()
        app.staticTexts["Nikdo"].firstMatch.tap()
        checkStatusButtons("Zkusit znovu", in: app)
        snapshot("1-chyba-na-vysku")
        XCUIDevice.shared.orientation = .landscapeLeft
        sleep(2)
        app.staticTexts["Podrobnosti"].firstMatch.tap()
        sleep(1)
        checkStatusButtons("Zkusit znovu", in: app)
        snapshot("2-chyba-na-sirku")
        app.buttons["Zavřít"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Nikdo"].firstMatch.waitForExistence(timeout: 10))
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
        enter(port: serverPort, in: app)
        openKeyImport(in: app)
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
        XCTAssertTrue(app.buttons["Možnosti klíče Domov"].waitForExistence(timeout: 10))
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
        deleteKey("Domov", in: app)
        snapshot("6-smazany")
    }

    /// Heslo zadané u jednoho připojení se uloží ke společným údajům a druhé se už neptá. Okno to řekne předem.
    func testSharedLogin() throws {
        guard let password = ProcessInfo.processInfo.environment["SSH_TEST_PASSWORD"], let port = Int(serverPort) else { throw XCTSkip("server neběží") }
        continueAfterFailure = false
        let data = FileManager.default.temporaryDirectory.appending(path: "data-\(UUID().uuidString)")
        addTeardownBlock { try? FileManager.default.removeItem(at: data) }
        func save(_ item: [String: Any], in folder: String) throws {
            let folder = data.appending(path: folder)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            try JSONSerialization.data(withJSONObject: item).write(to: folder.appending(path: "\(item["id"] as? String ?? "").json"))
        }
        let login = UUID().uuidString
        try save(["schema": 1, "id": login, "name": "Zkušební účet", "username": "tester"], in: "Logins")
        for name in ["První", "Druhý"] {
            try save([
                "schema": 2, "id": UUID().uuidString, "kind": "ssh", "name": name, "host": "127.0.0.1", "port": port, "username": "", "login": login,
                "pictureMode": "standard", "sharesClipboard": true,
            ], in: "Profiles")
        }
        let app = XCUIApplication()
        app.launchEnvironment = ["REMOTEAPPS_DATA": data.path]
        app.launch()
        app.staticTexts["První"].firstMatch.tap()
        let trust = app.buttons["Otisk souhlasí, pokračovat"]
        XCTAssertTrue(trust.waitForExistence(timeout: 20))
        trust.tap()
        let secret = app.secureTextFields["Heslo"]
        XCTAssertTrue(secret.waitForExistence(timeout: 20))
        XCTAssertFalse(app.textFields["Uživatel"].exists, "jméno patří údajům a tady se nemění")
        XCTAssertTrue(app.staticTexts["Heslo se uloží do údajů „Zkušební účet“. Platit bude i jinde, používá je ještě 1 připojení."].exists)
        XCTAssertEqual(app.switches["Uložit k přístupovým údajům"].firstMatch.value as? String, "1")
        snapshot("heslo ke společným údajům")
        secret.tap()
        secret.typeText(password)
        app.buttons["Připojit"].tap()
        XCTAssertTrue(waitForKeys(true, in: app))
        app.buttons["Odpojit"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Druhý"].firstMatch.waitForExistence(timeout: 10))
        app.staticTexts["Druhý"].firstMatch.tap()
        XCTAssertTrue(waitForKeys(true, in: app), "druhé připojení se má přihlásit samo")
        XCTAssertFalse(secret.exists)
        app.buttons["Odpojit"].firstMatch.tap()
    }

    /// Vybere klíč v aplikaci Soubory. Soubor klic_ui tam musí být předem.
    func testImportFromFile() throws {
        guard ProcessInfo.processInfo.environment["SSH_TEST_FILE"] != nil else { throw XCTSkip("soubor není připravený") }
        continueAfterFailure = false
        let app = XCUIApplication()
        app.launch()
        addServer(in: app)
        openKeyImport(in: app)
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
        XCTAssertTrue(app.buttons["Možnosti klíče klic_ui"].waitForExistence(timeout: 10))
        snapshot("2-vybrany")
        deleteKey("klic_ui", in: app)
    }

    /// Port z testing/ssh/test.sh serve, pokud běh neřekne jinak.
    private var serverPort: String { ProcessInfo.processInfo.environment["SSH_TEST_PORT"] ?? "12222" }

    private func key(_ name: String, in app: XCUIApplication) -> XCUIElement { app.buttons["lista.\(name)"] }

    /// Terminál, lišta kláves a klávesnice stojí pod sebou a nepřekrývají se.
    private func checkLayout(in app: XCUIApplication) {
        let terminal = app.descendants(matching: .any)["terminál"].firstMatch.frame
        let bar = app.descendants(matching: .any)["lista"].firstMatch.frame
        let keyboard = app.keyboards.firstMatch.frame
        XCTAssertGreaterThan(terminal.height, 100)
        XCTAssertLessThanOrEqual(terminal.maxY, bar.minY + 0.5, "lišta leží přes text")
        XCTAssertLessThanOrEqual(bar.maxY, keyboard.minY + 0.5, "klávesnice leží přes lištu")
        XCTAssertLessThanOrEqual(bar.height, UIDevice.current.userInterfaceIdiom == .phone ? 36.5 : 44.5)
    }

    /// Tlačítka karty jsou stejně velká, hlavní nahoře, a obě se dají stisknout.
    private func checkStatusButtons(_ primary: String, in app: XCUIApplication) {
        let first = app.buttons[primary].firstMatch, second = app.buttons["Zavřít"].firstMatch
        XCTAssertTrue(first.waitForExistence(timeout: 20))
        XCTAssertTrue(first.isHittable && second.isHittable)
        XCTAssertEqual(first.frame.width, second.frame.width, accuracy: 0.5)
        XCTAssertEqual(first.frame.height, second.frame.height, accuracy: 0.5)
        XCTAssertLessThan(first.frame.maxY, second.frame.minY)
    }

    /// Dvojité ťuknutí u pravého okraje číslo označí a psaní ho nahradí. Kurzor po jednom ťuknutí skončí pokaždé jinde.
    private func enter(port text: String, in app: XCUIApplication) {
        let port = app.textFields["Port"].firstMatch
        for _ in 0..<3 where port.value as? String != text {
            port.coordinate(withNormalizedOffset: CGVector(dx: 0.97, dy: 0.5)).doubleTap()
            port.typeText(XCUIKeyboardKey.delete.rawValue + text)
        }
        XCTAssertEqual(port.value as? String, text)
    }

    /// Tlačítko na úvodní obrazovce, nebo nabídka, když už tu nějaké připojení je.
    private func addServer(in app: XCUIApplication) {
        let first = app.buttons["Terminal / SSH"].firstMatch
        if first.waitForExistence(timeout: 3) { return first.tap() }
        app.buttons["Přidat"].firstMatch.tap()
        app.buttons["Terminal / SSH"].firstMatch.tap()
    }

    /// Import je poslední položka výběru, čím se přihlásit.
    private func openKeyImport(in app: XCUIApplication) {
        let picker = app.buttons.matching(NSPredicate(format: "label BEGINSWITH 'Přihlásit se'")).firstMatch
        XCTAssertTrue(picker.waitForExistence(timeout: 5))
        if !picker.isHittable { app.swipeUp() }
        picker.tap()
        app.buttons["Importovat klíč…"].firstMatch.tap()
    }

    private func deleteKey(_ name: String, in app: XCUIApplication) {
        let options = app.buttons["Možnosti klíče \(name)"].firstMatch
        XCTAssertTrue(options.waitForExistence(timeout: 10))
        if !options.isHittable { app.swipeUp() }
        options.tap()
        app.buttons["Smazat klíč…"].firstMatch.tap()
        XCTAssertTrue(app.staticTexts["Smazat klíč \(name)?"].waitForExistence(timeout: 5))
        app.buttons["Smazat"].firstMatch.tap()
        XCTAssertTrue(options.waitForNonExistence(timeout: 5))
    }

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
