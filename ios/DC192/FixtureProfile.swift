import SwiftUI
import UIKit

enum ChannelRole: String, CaseIterable, Identifiable, Codable {
    case none = "-", red = "R", green = "G", blue = "B", white = "W", amber = "A", uv = "U", dimmer = "D", strobe = "S"

    var id: String { rawValue }

    var name: String {
        switch self {
        case .none: return "Allgemein"
        case .red: return "Rot"
        case .green: return "Grün"
        case .blue: return "Blau"
        case .white: return "Weiß"
        case .amber: return "Amber"
        case .uv: return "UV"
        case .dimmer: return "Helligkeit"
        case .strobe: return "Strobe"
        }
    }

    var label: String {
        switch self {
        case .red: return "R"
        case .green: return "G"
        case .blue: return "B"
        case .white: return "W"
        case .amber: return "A"
        case .uv: return "UV"
        case .dimmer: return "Dim"
        case .strobe: return "Str"
        case .none: return ""
        }
    }

    var color: Color {
        switch self {
        case .red: return Color(red: 1, green: 0.31, blue: 0.31)
        case .green: return Color(red: 0.31, green: 0.82, blue: 0.39)
        case .blue: return Color(red: 0.35, green: 0.55, blue: 1)
        case .white: return .primary
        case .amber: return Color(red: 1, green: 0.69, blue: 0)
        case .uv: return Color(red: 0.67, green: 0.43, blue: 1)
        default: return .secondary
        }
    }
}

/// Channel layout of a device (app-side only; the console knows nothing about colours).
/// Code: one letter per channel from channel 1: R G B W A(mber) U(V) D(immer) S(trobe), "-" = other.
enum FixtureProfile {
    static let presets: [(name: String, code: String)] = [
        ("Nur Kanäle", ""),
        ("Dimmer", "D"),
        ("RGB", "RGB"),
        ("RGBW", "RGBW"),
        ("RGBA", "RGBA"),
        ("RGBWA + UV", "RGBWAU"),
        ("Dimmer + RGB", "DRGB"),
        ("Dimmer + RGB + Strobe", "DRGBS"),
        ("Dimmer + Strobe + RGB", "DSRGB"),
        ("RGB + Dimmer + Strobe", "RGBDS"),
        ("Dimmer + RGBW + Strobe", "DRGBWS"),
        ("RGBW + Dimmer + Strobe", "RGBWDS"),
    ]

    static let quickColors: [(name: String, r: UInt8, g: UInt8, b: UInt8)] = [
        ("Rot", 255, 0, 0), ("Orange", 255, 100, 0), ("Gelb", 255, 200, 0), ("Grün", 0, 255, 0),
        ("Cyan", 0, 255, 255), ("Blau", 0, 0, 255), ("Lila", 140, 0, 255), ("Magenta", 255, 0, 200),
        ("Pink", 255, 80, 140), ("Warmweiß", 255, 190, 120), ("Weiß", 255, 255, 255), ("Aus", 0, 0, 0),
    ]

    static func normalize(_ code: String) -> String {
        String(code.uppercased().compactMap { c -> Character? in
            if c == "." { return "-" }
            return "RGBWAUDS-".contains(c) ? c : nil
        }.prefix(Device.maxChannels))
    }

    /// Code for a role list, without trailing "other" channels.
    static func code(_ roles: [ChannelRole]) -> String {
        var s = roles.map(\.rawValue).joined()
        while s.hasSuffix("-") { s.removeLast() }
        return s
    }

    static func parse(_ code: String, count: Int = 16) -> [ChannelRole] {
        var roles = [ChannelRole](repeating: .none, count: count)
        for (i, c) in normalize(code).enumerated() where i < count {
            switch c {
            case "R": roles[i] = .red
            case "G": roles[i] = .green
            case "B": roles[i] = .blue
            case "W": roles[i] = .white
            case "A": roles[i] = .amber
            case "U": roles[i] = .uv
            case "D": roles[i] = .dimmer
            case "S": roles[i] = .strobe
            default: roles[i] = .none
            }
        }
        return roles
    }

    static func presetName(_ code: String) -> String {
        let n = normalize(code)
        return presets.first { $0.code == n }?.name ?? "Eigene Belegung"
    }

    static func hasColor(_ r: [ChannelRole]) -> Bool { !segments(r).isEmpty }

    private static func isColorRole(_ r: ChannelRole) -> Bool { [.red, .green, .blue, .white, .amber, .uv].contains(r) }

    /// Colour cells/segments (e.g. LED bar "RGBWRGBW…"): a new segment starts whenever a colour role repeats.
    /// Only segments with R, G and B are returned; dimmer/strobe act on the whole fixture.
    static func segments(_ roles: [ChannelRole]) -> [[Int]] {
        var segs: [[Int]] = []
        var seen: Set<Int> = []
        for c in 0..<roles.count where isColorRole(roles[c]) {
            let key = roleKey(roles[c])
            if segs.isEmpty || seen.contains(key) { segs.append([]); seen.removeAll() }
            segs[segs.count - 1].append(c)
            seen.insert(key)
        }
        return segs.filter { s in s.contains { roles[$0] == .red } && s.contains { roles[$0] == .green } && s.contains { roles[$0] == .blue } }
    }

    private static func roleKey(_ r: ChannelRole) -> Int {
        switch r {
        case .red: return 0
        case .green: return 1
        case .blue: return 2
        case .white: return 3
        case .amber: return 4
        case .uv: return 5
        default: return 9
        }
    }

    /// Sets a colour; `base` = first DMX channel of the device (0-based).
    static func apply(_ scene: inout [UInt8], base o: Int, roles: [ChannelRole], segments segs: [[Int]]? = nil, r: UInt8, g: UInt8, b: UInt8) {
        for seg in segs ?? segments(roles) {
            var rr = r, gg = g, bb = b, w: UInt8 = 0
            if seg.contains(where: { roles[$0] == .white }) {
                w = min(r, g, b)
                rr -= w; gg -= w; bb -= w
            }
            for c in seg where o + c < scene.count {
                switch roles[c] {
                case .red: scene[o + c] = rr
                case .green: scene[o + c] = gg
                case .blue: scene[o + c] = bb
                case .white: scene[o + c] = w
                case .amber: scene[o + c] = 0
                default: break
                }
            }
        }
        for c in roles.indices where roles[c] == .dimmer && o + c < scene.count && scene[o + c] == 0 { scene[o + c] = 255 }
    }

    /// Visible colour of one segment (default: first segment), without dimmer.
    static func color(_ scene: [UInt8], base o: Int, roles: [ChannelRole], segment: [Int]? = nil) -> (r: Double, g: Double, b: Double) {
        guard let seg = segment ?? segments(roles).first else { return (0, 0, 0) }
        var r = 0.0, g = 0.0, b = 0.0
        for c in seg where o + c < scene.count {
            let v = Double(scene[o + c])
            switch roles[c] {
            case .red: r += v
            case .green: g += v
            case .blue: b += v
            case .white: r += v; g += v; b += v
            case .amber: r += v; g += v * 0.75
            default: break
            }
        }
        return (min(r, 255) / 255, min(g, 255) / 255, min(b, 255) / 255)
    }

    static func dimmer(_ scene: [UInt8], base: Int, roles: [ChannelRole]) -> Double {
        guard let i = roles.firstIndex(of: .dimmer), base + i < scene.count else { return 1 }
        return Double(scene[base + i]) / 255
    }

    static func rgb(of color: Color) -> (UInt8, UInt8, UInt8) {
        var r: CGFloat = 0, g: CGFloat = 0, b: CGFloat = 0, a: CGFloat = 0
        UIColor(color).getRed(&r, green: &g, blue: &b, alpha: &a)
        func c(_ x: CGFloat) -> UInt8 { UInt8(max(0, min(255, (x * 255).rounded()))) }
        return (c(r), c(g), c(b))
    }
}
