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
        let screen = app.descendants(matching: .any)["Obrazovka vzdáleného Macu"].firstMatch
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
    }
}
