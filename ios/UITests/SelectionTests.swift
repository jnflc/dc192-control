import XCTest

/// Selecting scenes on the page "Alle Szenen": two fingers, and on the iPad also mouse and keyboard.
final class SelectionTests: XCTestCase {
    private var app: XCUIApplication!

    override func setUp() {
        continueAfterFailure = false
        app = XCUIApplication()
        app.launchEnvironment["DC192_PAGE"] = "overview"
        app.launch()
        XCTAssert(tile(1, 1).waitForExistence(timeout: 30))
    }

    private func tile(_ bank: Int, _ scene: Int) -> XCUIElement {
        app.buttons.matching(NSPredicate(format: "label == %@ OR label == %@", "Bank \(bank) · Szene \(scene)", "Bank \(bank) · Szene \(scene), leer")).firstMatch
    }

    private func middle(_ e: XCUIElement) -> CGPoint { CGPoint(x: e.frame.midX, y: e.frame.midY) }

    private func drag(_ points: CGPoint..., rest: Double = 0.1) {
        var error: NSError?
        XCTAssert(DragTwoFingers(points.map { NSValue(cgPoint: $0) }, rest, &error), "\(String(describing: error))")
        Thread.sleep(forTimeInterval: 0.5)
    }

    private func selected(_ n: Int, _ step: String) {
        let shot = XCTAttachment(screenshot: app.screenshot())
        shot.name = step
        shot.lifetime = .keepAlways
        add(shot)
        XCTAssert(app.staticTexts["\(n) ausgewählt"].waitForExistence(timeout: 3), "\(step): \(app.staticTexts.allElementsBoundByIndex.map(\.label).filter { $0.contains("ausgewählt") })")
    }

    /// Runs first: right after the simulator has started, the first look at the screen sometimes times out.
    func testAWarmUp() {
        let options = XCTExpectedFailure.Options()
        options.isStrict = false
        XCTExpectFailure("slow simulator", options: options)
        _ = middle(tile(1, 2))
    }

    func testTwoFingers() {
        drag(middle(tile(1, 2)), middle(tile(2, 4)))
        selected(11, "1-from-nothing")
        drag(middle(tile(4, 1)), middle(tile(4, 6)), middle(tile(4, 3)))
        selected(14, "2-second-drag-turned-back")
        drag(middle(tile(1, 3)), middle(tile(1, 8)))
        selected(8, "3-taken-out")
        tile(1, 1).tap()
        selected(9, "4-one-tap")

        // one finger scrolls and selects nothing
        let before = tile(4, 1).frame.minY
        app.scrollViews.firstMatch.swipeUp(velocity: .slow)
        XCTAssertLessThan(tile(4, 1).exists ? tile(4, 1).frame.minY : -1000, before - 50)
        selected(9, "5-one-finger-scrolls")
        app.scrollViews.firstMatch.swipeDown(velocity: .fast)
        Thread.sleep(forTimeInterval: 1)
        app.buttons["Fertig"].tap()

        // held at the lower edge, the page scrolls along
        let area = app.scrollViews.firstMatch.frame
        drag(middle(tile(1, 1)), CGPoint(x: area.midX, y: area.maxY - 70), rest: 4)
        let text = app.staticTexts.matching(NSPredicate(format: "label ENDSWITH 'ausgewählt'")).firstMatch
        XCTAssert(text.waitForExistence(timeout: 3))
        let n = Int(text.label.split(separator: " ")[0]) ?? 0
        selected(n, "6-scrolled-along")
        XCTAssertGreaterThan(n, 150)
        XCTAssertFalse(tile(1, 1).isHittable)
    }

    func testMouse() throws {
        try XCTSkipUnless(XCUIDevice.shared.supportsPointerInteraction, "no pointer on the iPhone")
        tile(1, 2).click(forDuration: 0.1, thenDragTo: tile(2, 4))
        selected(11, "m1-mouse-drag")
        app.buttons["Fertig"].tap()
        XCUIElement.perform(withKeyModifiers: .command) { tile(2, 1).click() }
        selected(1, "m2-cmd-click")
        XCUIElement.perform(withKeyModifiers: .shift) { tile(3, 3).click() }
        selected(11, "m3-shift-click")
    }

    func testKeyboard() throws {
        try XCTSkipUnless(XCUIDevice.shared.supportsPointerInteraction, "iPad only")
        continueAfterFailure = true   // one report about all keys
        // XCTest sends no real key press for Esc and Delete (only the keys with Cmd arrive), so these two need a real keyboard.
        let options = XCTExpectedFailure.Options()
        options.isStrict = false
        options.issueMatcher = { $0.compactDescription.contains("Esc ") || $0.compactDescription.contains("Delete") }
        XCTExpectFailure("Esc and Delete cannot be tested here", options: options)
        drag(middle(tile(1, 2)), middle(tile(1, 4)))
        selected(3, "k1-selected")
        app.typeKey("c", modifierFlags: .command)
        XCTAssert(app.staticTexts["Tippe auf die Szene, ab der die 3 Szenen eingefügt werden."].waitForExistence(timeout: 3), "Cmd+C")
        app.typeKey(.escape, modifierFlags: [])
        XCTAssert(app.buttons["Auswählen"].waitForExistence(timeout: 3), "Esc after copying")
        if app.buttons["Abbrechen"].exists { app.buttons["Abbrechen"].tap() }
        app.typeKey("v", modifierFlags: .command)
        XCTAssert(app.buttons["Abbrechen"].waitForExistence(timeout: 3), "Cmd+V")
        if app.buttons["Abbrechen"].exists { app.buttons["Abbrechen"].tap() }
        app.typeKey("a", modifierFlags: .command)
        XCTAssert(app.buttons["Fertig"].waitForExistence(timeout: 3), "Cmd+A")
        app.typeKey(.escape, modifierFlags: [])
        XCTAssert(app.buttons["Auswählen"].waitForExistence(timeout: 3), "Esc while selecting")
        if app.buttons["Fertig"].exists { app.buttons["Fertig"].tap() }
        drag(middle(tile(9, 2)), middle(tile(9, 4)))
        app.typeKey(.delete, modifierFlags: [])
        XCTAssert(app.staticTexts["Schon leer."].waitForExistence(timeout: 3), "Delete")
    }

    /// As fast as possible: scrolling must never win against two fingers.
    func testQuickDrags() {
        for round in 1...6 {
            drag(middle(tile(1, 1)), middle(tile(4, 8)))
            selected(32, "q\(round)-quick")
            app.buttons["Fertig"].tap()
        }
    }
}
