import Foundation

/// A tool failed for a reason the AI can fix or explain.
struct McpToolError: LocalizedError {
    let text: String
    init(_ text: String) { self.text = text }
    var errorDescription: String? { text }
}

/// What the AI tools need from the app.
@MainActor
protocol McpHost: AnyObject {
    var toolImage: Dc192Image { get }
    var toolDevices: [Device] { get }
    var bridgeText: String { get }
    var liveAllowed: Bool { get }
    /// Takes over the edited copies (nil = unchanged); the previous state stays available for undo.
    func commit(_ what: String, image: Dc192Image?, devices: [Device]?) throws
    func undo(force: Bool) throws -> String
    func loadFromBridge() async throws -> String
    /// Opens the app's own confirmation; nothing is sent before the user confirms there.
    func askToSend() throws
    func play(note: Int) throws
}

/// The tools an AI can call, same behaviour as windows/Dc192Control/Core/McpTools.cs.
/// Names, descriptions and schemas of both apps come from shared/mcp-tools.json.
@MainActor
enum McpTools {
    typealias Json = [String: Any]

    /// {"instructions": …, "tools": […]}
    static let definitions: Json = {
        guard let url = Bundle.main.url(forResource: "mcp-tools", withExtension: "json"), let d = try? Data(contentsOf: url),
              let o = try? JSONSerialization.jsonObject(with: d) as? Json else { return [:] }
        return o
    }()

    /// Runs a tool; nil if there is no tool with that name.
    static func call(_ name: String, _ a: Json, _ h: McpHost) async throws -> Json? {
        switch name {
        case "get_overview": return overview(h)
        case "get_scenes": return ["scenes": try items(a, "scenes").map { readScene(h, try sceneOf($0)) }]
        case "set_scenes": return try setScenes(a, h)
        case "set_chase": return try setChase(a, h)
        case "save_device": return try saveDevice(a, h)
        case "delete_device":
            guard let n = a["name"] as? String else { throw McpToolError("name is missing") }
            let d = try find(h.toolDevices, n)
            try h.commit("Gerät „\(d.name)“ gelöscht", image: nil, devices: h.toolDevices.filter { $0.id != d.id })
            return ok("Deleted device '\(d.name)'.")
        case "set_console_settings": return try setSettings(a, h)
        case "undo": return ok("Undone: " + (try h.undo(force: flag(a, "force"))))
        case "load_from_bridge": return ok(try await h.loadFromBridge())
        case "send_to_console":
            try h.askToSend()
            return ok("The app now shows the send dialog. Nothing has been sent yet: the user has to prepare the console and confirm in the app.")
        case "play_live": return try play(a, h)
        default: return nil
        }
    }

    // MARK: arguments

    private static func ok(_ m: String) -> Json { ["message": m] }
    private static func has(_ o: Json, _ k: String) -> Bool { o[k] != nil && !(o[k] is NSNull) }
    private static func flag(_ o: Json, _ k: String) -> Bool { o[k] as? Bool ?? false }

    private static func num(_ v: Any?) -> Double? {
        if let n = v as? NSNumber { return n.doubleValue }
        return (v as? String).flatMap(Double.init)
    }

    private static func int(_ v: Any?) -> Int? {
        guard let d = num(v), d == d.rounded(), abs(d) < 1e6 else { return nil }
        return Int(d)
    }

    private static func int(_ o: Json, _ k: String, _ r: ClosedRange<Int>) throws -> Int {
        guard let i = int(o[k]), r.contains(i) else { throw McpToolError("\(k) must be a whole number from \(r.lowerBound) to \(r.upperBound)") }
        return i
    }

    private static func items(_ o: Json, _ k: String, required: Bool = true) throws -> [Json] {
        guard has(o, k) else { if required { throw McpToolError("\(k) is missing") }; return [] }
        guard let l = o[k] as? [Json] else { throw McpToolError("\(k) must be a list of objects") }
        return l
    }

    private static func sceneOf(_ o: Json) throws -> Int {
        Dc192Image.sceneIndex(bank: try int(o, "bank", 1...Dc192Image.banks) - 1, scene: try int(o, "scene", 1...Dc192Image.scenesPerBank) - 1)
    }

    private static func sceneJson(_ i: Int) -> Json { ["bank": i / Dc192Image.scenesPerBank + 1, "scene": i % Dc192Image.scenesPerBank + 1] }
    private static func sceneText(_ i: Int) -> String { "bank \(i / Dc192Image.scenesPerBank + 1) scene \(i % Dc192Image.scenesPerBank + 1)" }

    private static func color(_ v: Any?) throws -> (r: UInt8, g: UInt8, b: UInt8) {
        let s = v as? String ?? ""
        var t = s.trimmingCharacters(in: .whitespaces)
        if t.hasPrefix("#") { t.removeFirst() }
        guard t.count == 6, let n = Int(t, radix: 16), n >= 0 else { throw McpToolError("'\(s)' is not a colour, use #RRGGBB") }
        return (UInt8(n >> 16), UInt8(n >> 8 & 255), UInt8(n & 255))
    }

    private static func hex(_ c: (r: Double, g: Double, b: Double)) -> String {
        func b(_ x: Double) -> Int { Int((min(max(x, 0), 1) * 255).rounded()) }
        return String(format: "#%02X%02X%02X", b(c.r), b(c.g), b(c.b))
    }

    private static func same(_ a: String?, _ b: String?) -> Bool {
        (a ?? "").trimmingCharacters(in: .whitespaces).lowercased() == (b ?? "").trimmingCharacters(in: .whitespaces).lowercased()
    }

    private static func find(_ list: [Device], _ name: String) throws -> Device {
        guard let d = list.first(where: { same($0.name, name) }) else {
            throw McpToolError("There is no device '\(name)'. Devices: \(list.map(\.name).joined(separator: ", "))")
        }
        return d
    }

    private static func findAll(_ list: [Device], _ name: String) throws -> [Device] {
        if list.isEmpty { throw McpToolError("No devices are set up yet. Create them with save_device or use raw channels") }
        if same(name, "all") { return list }
        let exact = list.filter { same($0.name, name) }
        if !exact.isEmpty { return exact }
        let group = list.filter { $0.group != nil && same($0.group, name) }
        return group.isEmpty ? [try find(list, name)] : group
    }

    // MARK: reading

    private static func overview(_ h: McpHost) -> Json {
        let img = h.toolImage
        let devices: [Json] = h.toolDevices.sorted { $0.address < $1.address }.map { d in
            let roles = d.roles
            var o: Json = ["name": d.name, "address": d.address, "channels": d.channels, "layout": roles.map(\.rawValue).joined(),
                           "color_segments": FixtureProfile.segments(roles).count, "has_dimmer": roles.contains(.dimmer)]
            if let g = d.group { o["group"] = g }
            let values: [Json] = (0..<d.channels).filter { !roles[$0].isColor }.map { c in
                var v: Json = ["channel": c + 1, "name": d.label(c, roles[c])]
                if roles[c] == .toggle { v["type"] = "switch" }
                if roles[c] == .select { v["type"] = "selection"; v["options"] = (d.extra(c)?.options ?? []).map(\.name) }
                return v
            }
            if !values.isEmpty { o["values"] = values }
            return o
        }
        var recorded: Json = [:]
        for b in 0..<Dc192Image.banks {
            let l = (0..<Dc192Image.scenesPerBank).filter { img.isRecorded(Dc192Image.sceneIndex(bank: b, scene: $0)) }.map { $0 + 1 }
            if !l.isEmpty { recorded["\(b + 1)"] = l }
        }
        var chases: Json = [:]
        for c in 0..<Dc192Image.chases {
            let s = img.chaseSteps(c)
            if !s.isEmpty { chases["\(c + 1)"] = s.map(sceneJson) }
        }
        var joystick: [Json] = []
        for f in 0..<Dc192Image.fixtures {
            for axis in Dc192Image.JoystickAxis.allCases {
                let j = img.joystick(f, axis)
                if j.coarse != 0 || j.fine != 0 {
                    joystick.append(["fixture": f + 1, "axis": axis == .pan ? "pan" : "tilt", "channel": j.coarse, "fine_channel": j.fine, "reverse": j.reverse])
                }
            }
        }
        return ["devices": devices, "recorded_scenes_by_bank": recorded, "chases": chases,
                "console_settings": ["midi_channel": img.midiChannel, "fade": img.fadeAll ? "all" : "pan_tilt", "joystick": joystick] as Json,
                "bridge": h.bridgeText, "live_allowed": h.liveAllowed]
    }

    private static func readScene(_ h: McpHost, _ idx: Int) -> Json {
        var o = sceneJson(idx)
        o["recorded"] = h.toolImage.isRecorded(idx)
        guard h.toolImage.isRecorded(idx) else { return o }
        let v = h.toolImage.scene(idx)
        var used = Set<Int>()
        o["devices"] = h.toolDevices.sorted { $0.address < $1.address }.map { d -> Json in
            let roles = d.roles
            var e: Json = ["device": d.name]
            let segs = FixtureProfile.segments(roles)
            let colors = segs.map { hex(FixtureProfile.color(v, base: d.base, roles: roles, segment: $0)) }
            if colors.count == 1 { e["color"] = colors[0] } else if colors.count > 1 { e["segment_colors"] = colors }
            let inSegment = Set(segs.joined())
            var values: Json = [:]
            for c in 0..<d.channels where d.base + c < v.count {
                used.insert(d.base + c)
                if inSegment.contains(c) && roles[c] != .uv { continue }
                var key = d.label(c, roles[c])
                if values[key] != nil { key = "\(c + 1)" }
                let x = d.extra(c), val = Int(v[d.base + c])
                var option: String?
                if roles[c] == .select { option = x?.options?.first { $0.value == val }?.name }
                if roles[c] == .toggle { option = val == (x?.onValue ?? 255) ? "on" : val == (x?.offValue ?? 0) ? "off" : nil }
                if let option { values[key] = option } else { values[key] = val }
            }
            if !values.isEmpty { e["values"] = values }
            return e
        }
        var raw: Json = [:]
        for c in v.indices where v[c] != 0 && !used.contains(c) { raw["\(c + 1)"] = Int(v[c]) }
        if !raw.isEmpty { o["channels_without_device"] = raw }
        return o
    }

    // MARK: writing

    private static func setScenes(_ a: Json, _ h: McpHost) throws -> Json {
        let old = h.toolImage
        var img = old
        var done: [Int] = []
        for s in try items(a, "scenes") {
            let idx = try sceneOf(s)
            do {
                var v = img.scene(idx)
                if let from = s["copy_from"] as? Json {
                    let src = try sceneOf(from)
                    guard img.isRecorded(src) else { throw McpToolError("copy_from: \(sceneText(src)) is empty") }
                    v = img.scene(src)
                } else if has(s, "start") {
                    switch s["start"] as? String {
                    case "keep": break
                    case "black": v = [UInt8](repeating: 0, count: Dc192Image.channels)
                    default: throw McpToolError("start must be keep or black")
                    }
                }
                for d in try items(s, "devices", required: false) { try apply(&v, d, h.toolDevices) }
                for (k, val) in s["channels"] as? Json ?? [:] {
                    guard let ch = Int(k), (1...Dc192Image.channels).contains(ch) else { throw McpToolError("channels: '\(k)' is not a DMX channel from 1 to 192") }
                    v[ch - 1] = try byte(val, "DMX \(k)")
                }
                img.setScene(idx, v)
            } catch let e as McpToolError { throw McpToolError("\(sceneText(idx)): \(e.text). Nothing was changed.") }
            if !done.contains(idx) { done.append(idx) }
        }
        if done.isEmpty { throw McpToolError("scenes is empty") }
        try h.commit(done.count == 1 ? "\(Dc192Image.sceneName(done[0])) geändert" : "\(done.count) Szenen geändert", image: img, devices: nil)
        return ["message": "\(done.count) scene(s) saved in the app, not yet at the console.",
                "changed_existing": done.filter(old.isRecorded).map(sceneJson), "new": done.filter { !old.isRecorded($0) }.map(sceneJson)]
    }

    private static func byte(_ v: Any?, _ what: String) throws -> UInt8 {
        guard let i = int(v), (0...255).contains(i) else { throw McpToolError("\(what): value must be 0 to 255") }
        return UInt8(i)
    }

    private static func apply(_ v: inout [UInt8], _ o: Json, _ list: [Device]) throws {
        guard let name = o["device"] as? String else { throw McpToolError("device is missing") }
        let targets = try findAll(list, name)
        let many = targets.count > 1   // a group may contain devices that lack a colour or a named value
        let whole = has(o, "color") ? try color(o["color"]) : nil
        let segColors = try (o["segment_colors"] as? [Any])?.map { try color($0) }
        var bright: Double?
        if has(o, "brightness") {
            guard let p = num(o["brightness"]), (0...100).contains(p) else { throw McpToolError("brightness must be 0 to 100") }
            bright = p / 100
        }
        let values = o["values"] as? Json ?? [:]
        var unknown = Set(values.keys)
        var applied = false
        for d in targets {
            let roles = d.roles
            let segs = FixtureProfile.segments(roles)
            let dimmer = roles.contains(.dimmer)
            if flag(o, "off") { d.setAll(&v, on: false); applied = true }
            let f = dimmer ? 1 : bright ?? 1
            func scaled(_ x: UInt8) -> UInt8 { UInt8((Double(x) * f).rounded()) }
            if segs.isEmpty && !many && (whole != nil || segColors != nil) { throw McpToolError("'\(d.name)' has no colour channels") }
            if let c = whole, !segs.isEmpty {
                FixtureProfile.apply(&v, base: d.base, roles: roles, r: scaled(c.r), g: scaled(c.g), b: scaled(c.b))
                applied = true
            }
            if let sc = segColors, !segs.isEmpty {
                if sc.count > segs.count && !many { throw McpToolError("'\(d.name)' has \(segs.count) colour segment(s), \(sc.count) colours given") }
                for (seg, c) in zip(segs, sc) {
                    FixtureProfile.apply(&v, base: d.base, roles: roles, segments: [seg], r: scaled(c.r), g: scaled(c.g), b: scaled(c.b))
                    applied = true
                }
            }
            if let b = bright {
                if dimmer {
                    for c in roles.indices where roles[c] == .dimmer { v[d.base + c] = UInt8((b * 255).rounded()) }
                    applied = true
                } else if whole == nil && segColors == nil && !many {
                    throw McpToolError("'\(d.name)' has no dimmer channel; give a color together with brightness")
                }
            }
            for (key, val) in values {
                var c = (0..<d.channels).first { same(d.label($0, roles[$0]), key) }
                if c == nil, let n = Int(key), (1...d.channels).contains(n) { c = n - 1 }
                guard let c else { continue }
                unknown.remove(key)
                v[d.base + c] = try channelValue(d, c, roles[c], val)
                applied = true
            }
        }
        if let u = unknown.sorted().first {
            var names: [String] = []
            for d in targets { for c in 0..<d.channels { let l = d.label(c, d.roles[c]); if !names.contains(l) { names.append(l) } } }
            throw McpToolError("'\(name)' has no value '\(u)'. Available: \(names.joined(separator: ", "))")
        }
        if !applied { throw McpToolError("nothing to apply for '\(name)': give color, segment_colors, brightness, off or values that this device has") }
    }

    private static func channelValue(_ d: Device, _ c: Int, _ role: ChannelRole, _ val: Any) throws -> UInt8 {
        let x = d.extra(c)
        guard let s = val as? String, int(s) == nil else { return try byte(val, d.label(c, role)) }
        if role == .toggle && same(s, "on") { return UInt8(x?.onValue ?? 255) }
        if role == .toggle && same(s, "off") { return UInt8(x?.offValue ?? 0) }
        if role == .select, let o = x?.options?.first(where: { same($0.name, s) }) { return UInt8(o.value) }
        let options = role == .select ? ". Options: \((x?.options ?? []).map(\.name).joined(separator: ", "))" : ""
        throw McpToolError("'\(s)' is not possible for '\(d.label(c, role))'\(options)")
    }

    private static func setChase(_ a: Json, _ h: McpHost) throws -> Json {
        let c = try int(a, "chase", 1...Dc192Image.chases) - 1
        let steps = try items(a, "steps").map(sceneOf)
        if steps.count > Dc192Image.maxChaseSteps { throw McpToolError("A chase has at most \(Dc192Image.maxChaseSteps) steps") }
        var img = h.toolImage
        img.setChaseSteps(c, steps)
        try h.commit("Chase \(c + 1) geändert", image: img, devices: nil)
        var r = ok("Chase \(c + 1) now has \(steps.count) step(s) in the app, not yet at the console.")
        let empty = Set(steps).filter { !img.isRecorded($0) }.sorted()
        if !empty.isEmpty { r["warning_empty_scenes"] = empty.map(sceneJson) }
        return r
    }

    private static func saveDevice(_ a: Json, _ h: McpHost) throws -> Json {
        let name = (a["name"] as? String ?? "").trimmingCharacters(in: .whitespaces)
        if name.isEmpty { throw McpToolError("name is missing") }
        var list = h.toolDevices
        let index = list.firstIndex { same($0.name, name) }
        if index == nil && !(a["layout"] is String) { throw McpToolError("A new device needs a layout, for example RGBW") }
        var d = index.map { list[$0] } ?? Device(name: name, address: 1, channels: 1, code: "")
        if let n = (a["new_name"] as? String)?.trimmingCharacters(in: .whitespaces), !n.isEmpty { d.name = n }
        if list.contains(where: { $0.id != d.id && same($0.name, d.name) }) { throw McpToolError("There is already a device '\(d.name)'") }
        if let layout = a["layout"] as? String {
            let code = FixtureProfile.normalize(layout)
            let wanted = layout.trimmingCharacters(in: .whitespaces)
            guard !code.isEmpty, code.count == wanted.count, code.count <= Device.maxChannels else {
                throw McpToolError("layout may contain only R G B W A U D S X L and -, at most 32 channels")
            }
            d.code = code; d.channels = code.count; d.extras = []
        }
        if has(a, "address") { d.address = try int(a, "address", 1...Dc192Image.channels) }
        else if index == nil { d.address = Device.freeAddress(in: list, channels: d.channels) }
        if d.lastAddress > Dc192Image.channels { throw McpToolError("The device would end at DMX \(d.lastAddress), the last channel is 192") }
        if let g = a["group"] as? String { d.group = g }
        for i in try items(a, "channel_info", required: false) {
            let c = try int(i, "channel", 1...d.channels) - 1
            let on = has(i, "on") ? try int(i, "on", 0...255) : nil, off = has(i, "off") ? try int(i, "off", 0...255) : nil
            let options = has(i, "options") ? try items(i, "options").map { ChannelOption(name: $0["name"] as? String ?? "", value: try int($0, "value", 0...255)) } : nil
            d.editExtra(c) { x in
                if let n = i["name"] as? String { x.name = n.trimmingCharacters(in: .whitespaces) }
                if let on { x.on = on }
                if let off { x.off = off }
                if let options { x.options = options }
            }
        }
        d.clamp()
        if let index { list[index] = d } else { list.append(d) }
        try h.commit(index == nil ? "Gerät „\(d.name)“ angelegt" : "Gerät „\(d.name)“ geändert", image: nil, devices: list)
        var r = ok("\(index == nil ? "Created" : "Changed") '\(d.name)': DMX \(d.address) to \(d.lastAddress), layout \(d.code).")
        let over = list.filter(d.overlaps).map(\.name)
        if !over.isEmpty { r["warning_overlaps_with"] = over }
        return r
    }

    private static func setSettings(_ a: Json, _ h: McpHost) throws -> Json {
        var img = h.toolImage
        let joystick = try items(a, "joystick", required: false)
        if !has(a, "midi_channel") && !has(a, "fade") && joystick.isEmpty { throw McpToolError("Nothing to change: give midi_channel, fade or joystick") }
        if has(a, "midi_channel") { img.midiChannel = try int(a, "midi_channel", 1...16) }
        if has(a, "fade") {
            guard let f = a["fade"] as? String, ["all", "pan_tilt"].contains(f) else { throw McpToolError("fade must be all or pan_tilt") }
            img.fadeAll = f == "all"
        }
        for j in joystick {
            guard let x = j["axis"] as? String, ["pan", "tilt"].contains(x) else { throw McpToolError("axis must be pan or tilt") }
            img.setJoystick(try int(j, "fixture", 1...Dc192Image.fixtures) - 1, x == "pan" ? .pan : .tilt,
                            .init(coarse: try int(j, "channel", 0...16), fine: has(j, "fine_channel") ? try int(j, "fine_channel", 0...16) : 0, reverse: flag(j, "reverse")))
        }
        try h.commit("Pult-Einstellungen geändert", image: img, devices: nil)
        return ok("Saved in the app. It takes effect at the console after sending.")
    }

    private static func play(_ a: Json, _ h: McpHost) throws -> Json {
        if !h.liveAllowed { throw McpToolError("Live control by the AI is switched off. The user can allow it in the app on the page 'KI-Zugriff'") }
        guard ["bank", "scene", "chase", "command"].filter({ has(a, $0) }).count == 1 else { throw McpToolError("Give exactly one of bank, scene, chase, command") }
        let note: Int
        if has(a, "bank") { note = Dc192Midi.bank(try int(a, "bank", 1...30) - 1) }
        else if has(a, "scene") { note = Dc192Midi.scene(try int(a, "scene", 1...8) - 1) }
        else if has(a, "chase") { note = Dc192Midi.chase(try int(a, "chase", 1...12) - 1) }
        else {
            switch a["command"] as? String {
            case "audio": note = Dc192Midi.audio
            case "auto": note = Dc192Midi.auto
            case "blackout": note = Dc192Midi.blackout
            default: throw McpToolError("command must be audio, auto or blackout")
            }
        }
        try h.play(note: note)
        return ok("Sent to the console: \(Dc192Midi.describe(note)). The console gives no feedback.")
    }
}
