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

/// Goes behind the content of a ScrollView and reports drags with two fingers; one finger still scrolls.
/// Near the upper or lower edge the page scrolls along.
struct TwoFingerDrag: UIViewRepresentable {
    var enabled: Bool
    /// Position and size of the content.
    let began: (CGPoint, CGSize) -> Void
    let moved: (CGPoint, CGSize) -> Void

    func makeUIView(context: Context) -> Probe { Probe() }

    func updateUIView(_ v: Probe, context: Context) {
        v.began = began
        v.moved = moved
        v.pan.isEnabled = enabled
    }

    static func dismantleUIView(_ v: Probe, coordinator: ()) { v.detach() }

    final class Probe: UIView {
        var began: ((CGPoint, CGSize) -> Void)?
        var moved: ((CGPoint, CGSize) -> Void)?
        private(set) lazy var pan = UIPanGestureRecognizer(target: self, action: #selector(panned))
        private weak var scroll: UIScrollView?
        private var link: CADisplayLink?
        /// Last position in the window: while the page scrolls, the fingers may rest.
        private var finger = CGPoint.zero

        override init(frame: CGRect) {
            super.init(frame: frame)
            isUserInteractionEnabled = false
            pan.minimumNumberOfTouches = 2
            pan.maximumNumberOfTouches = 2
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
            found.addGestureRecognizer(pan)
        }

        func detach() {
            stop()
            scroll?.removeGestureRecognizer(pan)
            scroll = nil
        }

        private func stop() {
            link?.invalidate()
            link = nil
        }

        @objc private func panned() {
            switch pan.state {
            case .began:
                finger = pan.location(in: nil)
                let p = pan.location(in: self), t = pan.translation(in: self)
                began?(CGPoint(x: p.x - t.x, y: p.y - t.y), bounds.size)   // where the fingers came down
                report()
                link = CADisplayLink(target: self, selector: #selector(tick))
                link?.add(to: .main, forMode: .common)
            case .changed:
                guard pan.numberOfTouches == 2 else { return }   // lifting one finger moves the middle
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
