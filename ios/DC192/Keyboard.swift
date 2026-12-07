import SwiftUI
import UIKit

/// Hides the keyboard when the user taps anywhere outside a text field.
/// A window-level tap recogniser that never swallows the tap, so buttons keep working.
final class KeyboardDismisser: NSObject, UIGestureRecognizerDelegate {
    static let shared = KeyboardDismisser()
    private static let name = "dc192.dismissKeyboard"

    /// Installs the recogniser on every window of every scene (Stage Manager can open several).
    func install() {
        for scene in UIApplication.shared.connectedScenes {
            guard let ws = scene as? UIWindowScene else { continue }
            for w in ws.windows where !(w.gestureRecognizers ?? []).contains(where: { $0.name == Self.name }) {
                let t = UITapGestureRecognizer(target: self, action: #selector(tapped(_:)))
                t.name = Self.name
                t.cancelsTouchesInView = false
                t.delegate = self
                w.addGestureRecognizer(t)
            }
        }
    }

    @objc private func tapped(_ g: UITapGestureRecognizer) {
        g.view?.endEditing(true)
    }

    func gestureRecognizer(_ g: UIGestureRecognizer, shouldReceive touch: UITouch) -> Bool {
        var v = touch.view
        while let x = v {
            if x is UITextField || x is UITextView { return false }
            v = x.superview
        }
        return true
    }

    func gestureRecognizer(_ g: UIGestureRecognizer, shouldRecognizeSimultaneouslyWith other: UIGestureRecognizer) -> Bool { true }
}

func hideKeyboard() {
    UIApplication.shared.sendAction(#selector(UIResponder.resignFirstResponder), to: nil, from: nil, for: nil)
}

extension View {
    /// "Fertig" above the keyboard (number pads have no return key) and swipe-down to hide it.
    func keyboardDoneButton() -> some View {
        self
            .scrollDismissesKeyboard(.interactively)
            .toolbar {
                ToolbarItemGroup(placement: .keyboard) {
                    Spacer()
                    Button("Fertig") { hideKeyboard() }
                }
            }
    }
}
