import SwiftUI
import UIKit

enum ChannelRole: String, CaseIterable, Identifiable, Codable {
    case none = "-", red = "R", green = "G", blue = "B", white = "W", amber = "A", uv = "U", dimmer = "D", strobe = "S"
    /// On/off switch with configurable DMX values (e.g. fog), and a selection of named fixed values.
    case toggle = "X", select = "L"

    var id: String { rawValue }

    var name: String {
        switch self {
        case .none: return "Regler"
        case .red: return "Rot"
        case .green: return "Grün"
        case .blue: return "Blau"
        case .white: return "Weiß"
        case .amber: return "Amber"
        case .uv: return "UV"
        case .dimmer: return "Helligkeit"
        case .strobe: return "Strobe"
        case .toggle: return "Schalter (an/aus)"
        case .select: return "Auswahl (feste Werte)"
        }
    }

    var isColor: Bool { [.red, .green, .blue, .white, .amber, .uv].contains(self) }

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
        case .none, .toggle, .select: return ""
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
/// Code: one letter per channel from channel 1: R G B W A(mber) U(V) D(immer) S(trobe), X = switch,
/// L = selection, "-" = plain 0–255 control. Names and values are in Device.extras.
enum FixtureProfile {
    private static func named(_ names: String...) -> [ChannelExtra] { names.enumerated().map { ChannelExtra(ch: $0.offset, name: $0.element) } }
    private static let fog = [ChannelExtra(ch: 0, name: "Nebel", on: 255, off: 0)]

    /// Whole device types for the "Typ" menu.
    static let presets: [Block] = [
        Block("Nur Kanäle", ""),
        Block("Dimmer", "D"),
        Block("RGB", "RGB"),
        Block("RGBW", "RGBW"),
        Block("RGBA", "RGBA"),
        Block("RGBWA + UV", "RGBWAU"),
        Block("Dimmer + RGB", "DRGB"),
        Block("Dimmer + RGB + Strobe", "DRGBS"),
        Block("Dimmer + Strobe + RGB", "DSRGB"),
        Block("RGB + Dimmer + Strobe", "RGBDS"),
        Block("Dimmer + RGBW + Strobe", "DRGBWS"),
        Block("RGBW + Dimmer + Strobe", "RGBWDS"),
        Block("Nebelmaschine", "X", fog),
        Block("Nebelmaschine + RGB", "XRGB", fog),
        Block("Nebelmaschine + Dimmer + RGB", "XDRGB", fog),
        Block("Moving Head (Pan, Tilt, Dimmer, RGB)", "--DRGB", named("Pan", "Tilt")),
    ]

    /// Building blocks appended to a device, so types can be combined (e.g. fog machine with light).
    static let blocks: [Block] = [
        Block("Helligkeit (Dimmer)", "D"),
        Block("RGB", "RGB"),
        Block("RGBW", "RGBW"),
        Block("RGBA", "RGBA"),
        Block("Weiß", "W"),
        Block("UV", "U"),
        Block("Strobe", "S"),
        Block("Nebel (an/aus)", "X", fog),
        Block("Schalter (an/aus)", "X", [ChannelExtra(ch: 0, name: "Schalter", on: 255, off: 0)]),
        Block("Regler mit eigenem Namen", "-", named("Regler")),
        Block("Auswahl (feste Werte)", "L", [ChannelExtra(ch: 0, name: "Modus", options: [ChannelOption(name: "Aus", value: 0), ChannelOption(name: "An", value: 255)])]),
        Block("Pan + Tilt", "--", named("Pan", "Tilt")),
    ]

    static let quickColors: [(name: String, r: UInt8, g: UInt8, b: UInt8)] = [
        ("Rot", 255, 0, 0), ("Orange", 255, 100, 0), ("Gelb", 255, 200, 0), ("Grün", 0, 255, 0),
        ("Cyan", 0, 255, 255), ("Blau", 0, 0, 255), ("Lila", 140, 0, 255), ("Magenta", 255, 0, 200),
        ("Pink", 255, 80, 140), ("Warmweiß", 255, 190, 120), ("Weiß", 255, 255, 255), ("Aus", 0, 0, 0),
    ]

    static func normalize(_ code: String) -> String {
        String(code.uppercased().compactMap { c -> Character? in
            if c == "." { return "-" }
            return "RGBWAUDSXL-".contains(c) ? c : nil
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
            case "X": roles[i] = .toggle
            case "L": roles[i] = .select
            default: roles[i] = .none
            }
        }
        return roles
    }

    private static func trimmed(_ code: String) -> String {
        var s = normalize(code)
        while s.hasSuffix("-") { s.removeLast() }
        return s
    }

    /// The matching preset, if any (same channels and the same channel names).
    static func preset(of d: Device) -> Block? {
        let n = trimmed(d.code)
        let named = d.extras.filter { !($0.name ?? "").trimmingCharacters(in: .whitespaces).isEmpty }.count
        return presets.first { p in
            trimmed(p.code) == n && p.extras.count == named
                && p.extras.allSatisfy { e in d.extra(e.ch)?.name?.caseInsensitiveCompare(e.name ?? "") == .orderedSame }
        }
    }

    /// Preset name or a generated description such as "Nebel + RGB" or "4× RGBW".
    static func typeName(_ d: Device) -> String { preset(of: d)?.name ?? describe(d) }

    static func describe(_ d: Device) -> String {
        let roles = d.roles
        var parts: [String] = []
        var plain = 0
        func flush() { if plain > 0 { parts.append(plain == 1 ? "1 Kanal" : "\(plain) Kanäle"); plain = 0 } }
        var c = 0
        while c < roles.count {
            let r = roles[c]
            let name = d.extra(c)?.name.flatMap { $0.trimmingCharacters(in: .whitespaces).isEmpty ? nil : $0 }
            if r == .none && name == nil { plain += 1; c += 1; continue }
            flush()
            if r.isColor {
                var t = "", seen = Set<ChannelRole>()
                while c < roles.count && roles[c].isColor && !seen.contains(roles[c]) { seen.insert(roles[c]); t += roles[c].label; c += 1 }
                parts.append(t)
                continue
            }
            switch r {
            case .dimmer: parts.append(name ?? "Dimmer")
            case .strobe: parts.append(name ?? "Strobe")
            case .toggle: parts.append(name ?? "Schalter")
            case .select: parts.append(name ?? "Auswahl")
            default: parts.append(name ?? "Kanal")
            }
            c += 1
        }
        flush()
        if parts.isEmpty { return "Nur Kanäle" }
        var out: [String] = []
        var i = 0
        while i < parts.count {
            var j = i
            while j < parts.count && parts[j] == parts[i] { j += 1 }
            out.append(j - i > 1 ? "\(j - i)× \(parts[i])" : parts[i])
            i = j
        }
        return out.joined(separator: " + ")
    }

    static func hasColor(_ r: [ChannelRole]) -> Bool { !segments(r).isEmpty }

    private static func isColorRole(_ r: ChannelRole) -> Bool { r.isColor }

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
