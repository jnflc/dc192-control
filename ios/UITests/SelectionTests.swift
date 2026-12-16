import XCTest

/// Selecting scenes on the page "Alle Szenen" by dragging with two fingers.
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
}
