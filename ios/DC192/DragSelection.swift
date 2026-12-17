import SwiftUI
import UIKit

/// Where the scenes lie on the page "Alle Szenen". All rows are equally high and all tiles equally wide.
struct OverviewGrid {
    static let padding: CGFloat = 16, labelWidth: CGFloat = 110
    let regular: Bool
    var rowGap: CGFloat { regular ? 8 : 14 }
    var tileGap: CGFloat { regular ? 8 : 5 }

    /// The scene at a point of the page, or the nearest one.
    func scene(at p: CGPoint, in size: CGSize) -> Int {
        let pitch = (size.height - 2 * Self.padding + rowGap) / CGFloat(Dc192Image.banks)
        let left = Self.padding + (regular ? Self.labelWidth + tileGap : 0)
        let width = (size.width - Self.padding - left + tileGap) / CGFloat(Dc192Image.scenesPerBank)
        guard pitch > 0, width > 0 else { return 0 }
        func cell(_ v: CGFloat, _ n: Int) -> Int { min(max(Int(v.rounded(.down)), 0), n - 1) }
        return Dc192Image.sceneIndex(bank: cell((p.y - Self.padding + rowGap / 2) / pitch, Dc192Image.banks),
                                     scene: cell((p.x - left + tileGap / 2) / width, Dc192Image.scenesPerBank))
    }
}

/// Selecting by dragging, as in the Photos app: everything between the first and the current scene follows the finger.
/// Starting on a selected scene takes scenes out instead.
struct DragSelection {
    let start: Int
    let before: Set<Int>

    func selection(to end: Int) -> Set<Int> {
        let range = Set(min(start, end)...max(start, end))
        return before.contains(start) ? before.subtracting(range) : before.union(range)
    }
}

/// Keys held during the last touch or click.
final class HeldKeys { var flags: UIKeyModifierFlags = [] }

/// Never recognizes anything itself: as soon as a second finger is down, two fingers belong to the selection. Until all are up,
/// it switches off the other drags: scrolling, and swiping back to the previous page, which would win quick drags.
final class SecondFingerGate: UIGestureRecognizer {
    weak var scroll: UIScrollView?
    var mine: [UIGestureRecognizer] = []
    private var off: [UIGestureRecognizer] = []

    override init(target: Any?, action: Selector?) {
        super.init(target: target, action: action)
        cancelsTouchesInView = false
        delaysTouchesEnded = false
        allowedTouchTypes = [NSNumber(value: UITouch.TouchType.direct.rawValue)]
    }

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent) {
        guard numberOfTouches > 1, off.isEmpty else { return }
        var v: UIView? = scroll
        while let view = v {
            off += (view.gestureRecognizers ?? []).filter { g in g is UIPanGestureRecognizer && g.isEnabled && !mine.contains { $0 === g } }
            v = view.superview
        }
        off.forEach { $0.isEnabled = false }
    }

    override func touchesEnded(_ touches: Set<UITouch>, with event: UIEvent) { finish(event) }
    override func touchesCancelled(_ touches: Set<UITouch>, with event: UIEvent) { finish(event) }

    private func finish(_ event: UIEvent) {
        let down = event.touches(for: self)?.contains { $0.phase != .ended && $0.phase != .cancelled } ?? false
        if !down { state = .failed }
    }

    // Otherwise it would end as soon as the selection begins, and the page would move along with the fingers again.
    override func canBePrevented(by other: UIGestureRecognizer) -> Bool { false }

    override func reset() {
        super.reset()
        release()
    }

    func release() {
        off.forEach { $0.isEnabled = true }
        off = []
    }
}

/// Goes behind the content of a ScrollView and reports drags with two fingers, or with the button of a mouse or trackpad held.
/// One finger and the scroll wheel still scroll.
/// Near the upper or lower edge the page scrolls along.
struct SelectionDrag: UIViewRepresentable {
    var enabled: Bool
    let keys: HeldKeys
    /// Position and size of the content.
    let began: (CGPoint, CGSize) -> Void
    let moved: (CGPoint, CGSize) -> Void

    func makeUIView(context: Context) -> Probe { Probe() }

    func updateUIView(_ v: Probe, context: Context) {
        v.began = began
        v.moved = moved
        v.keys = keys
        v.pans.forEach { $0.isEnabled = enabled }
        v.gate.isEnabled = enabled
    }

    static func dismantleUIView(_ v: Probe, coordinator: ()) { v.detach() }

    final class Probe: UIView, UIGestureRecognizerDelegate {
        var keys: HeldKeys?
        var began: ((CGPoint, CGSize) -> Void)?
        var moved: ((CGPoint, CGSize) -> Void)?
        /// Two fingers; mouse or trackpad.
        let pans = [UIPanGestureRecognizer(), UIPanGestureRecognizer()]
        let gate = SecondFingerGate(target: nil, action: nil)
        private weak var scroll: UIScrollView?
        private var link: CADisplayLink?
        /// Last position in the window: while the page scrolls, the fingers may rest.
        private var finger = CGPoint.zero

        override init(frame: CGRect) {
            super.init(frame: frame)
            isUserInteractionEnabled = false
            for (pan, touches, type) in [(pans[0], 2, UITouch.TouchType.direct), (pans[1], 1, .indirectPointer)] {
                pan.minimumNumberOfTouches = touches
                pan.maximumNumberOfTouches = touches
                pan.allowedTouchTypes = [NSNumber(value: type.rawValue)]
                pan.addTarget(self, action: #selector(panned))
                pan.delegate = self
            }
        }

        required init?(coder: NSCoder) { fatalError() }

        override func didMoveToWindow() {
            super.didMoveToWindow()
            detach()
            guard window != nil else { return }
            var v = superview
            while let s = v, !(s is UIScrollView) { v = s.superview }
            guard let found = v as? UIScrollView else { return }
            scroll = found
            found.panGestureRecognizer.maximumNumberOfTouches = 1
            found.panGestureRecognizer.allowedTouchTypes = [UITouch.TouchType.direct, .pencil].map { NSNumber(value: $0.rawValue) }
            pans.forEach(found.addGestureRecognizer)
            gate.scroll = found
            gate.mine = pans
            found.addGestureRecognizer(gate)
        }

        func detach() {
            stop()
            pans.forEach { scroll?.removeGestureRecognizer($0) }
            gate.release()
            scroll?.removeGestureRecognizer(gate)
            scroll = nil
        }

        private func stop() {
            link?.invalidate()
            link = nil
        }

        func gestureRecognizer(_ g: UIGestureRecognizer, shouldReceive event: UIEvent) -> Bool {
            keys?.flags = event.modifierFlags
            return true
        }

        // A scroll that the first finger has already begun must not rule the selection out; the gate ends it.
        func gestureRecognizer(_ g: UIGestureRecognizer, shouldRecognizeSimultaneouslyWith other: UIGestureRecognizer) -> Bool {
            g === pans[0] && other === scroll?.panGestureRecognizer
        }

        @objc private func panned(_ pan: UIPanGestureRecognizer) {
            switch pan.state {
            case .began:
                finger = pan.location(in: nil)
                let p = pan.location(in: self), t = pan.translation(in: self)
                began?(CGPoint(x: p.x - t.x, y: p.y - t.y), bounds.size)   // where the fingers came down
                report()
                link = CADisplayLink(target: self, selector: #selector(tick))
                link?.add(to: .main, forMode: .common)
            case .changed:
                guard pan.numberOfTouches == pan.minimumNumberOfTouches else { return }   // lifting one finger moves the middle
                finger = pan.location(in: nil)
                report()
            default:
                stop()
            }
        }

        private func report() { moved?(convert(finger, from: nil), bounds.size) }

        @objc private func tick(_ l: CADisplayLink) {
            guard let s = scroll else { return stop() }
            let y = s.convert(finger, from: nil).y - s.bounds.minY, edge: CGFloat = 70
            let top = s.adjustedContentInset.top, bottom = s.bounds.height - s.adjustedContentInset.bottom
            let push = y < top + edge ? y - top - edge : y > bottom - edge ? y - bottom + edge : 0
            guard push != 0 else { return }
            let step = min(max(push / edge, -1), 1) * 900 * CGFloat(l.targetTimestamp - l.timestamp)
            let last = max(-top, s.contentSize.height + s.adjustedContentInset.bottom - s.bounds.height)
            let to = min(max(s.contentOffset.y + step, -top), last)
            guard to != s.contentOffset.y else { return }
            s.contentOffset.y = to
            report()
        }
    }
}

/// Esc and Delete. SwiftUI does not deliver these two to its buttons, so a view of its own listens for them.
struct SelectionKeys: UIViewRepresentable {
    let escape: () -> Void
    let delete: () -> Void

    func makeUIView(context: Context) -> Listener { Listener() }

    func updateUIView(_ v: Listener, context: Context) {
        v.escape = escape
        v.delete = delete
        v.listen()
    }

    final class Listener: UIView {
        var escape: (() -> Void)?
        var delete: (() -> Void)?

        override var canBecomeFirstResponder: Bool { true }

        override func didMoveToWindow() {
            super.didMoveToWindow()
            listen()
        }

        func listen() {
            DispatchQueue.main.async { [weak self] in
                guard let self, let window, !isFirstResponder, window.rootViewController?.presentedViewController == nil else { return }
                becomeFirstResponder()
            }
        }

        override func pressesBegan(_ presses: Set<UIPress>, with event: UIPressesEvent?) {
            switch presses.first?.key?.keyCode {
            case .keyboardEscape: escape?()
            case .keyboardDeleteOrBackspace, .keyboardDeleteForward: delete?()
            default: super.pressesBegan(presses, with: event)
            }
        }
    }
}
