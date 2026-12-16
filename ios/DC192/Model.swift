import Foundation
import SwiftUI
import UniformTypeIdentifiers

/// 64 KiB memory image of the Botex DC-192. Layout: see docs/PROTOCOL.md.
struct Dc192Image: Equatable {
    static let size = 65536
    static let banks = 30
    static let scenesPerBank = 8
    static let sceneCount = banks * scenesPerBank
    static let fixtures = 12
    static let channelsPerFixture = 16
    static let channels = fixtures * channelsPerFixture
    static let chases = 12
    static let sceneBase = 0x0E00
    static let chaseBase = 0x0200
    static let blockSize = 0x100

    var data: [UInt8]

    init() {
        var d = [UInt8](repeating: 0xFF, count: Dc192Image.size)
        Dc192Image.writeDefaultSettings(&d)
        for c in 0..<Dc192Image.chases { d[Dc192Image.chaseBase + c * Dc192Image.blockSize] = 0 }
        data = d
    }

    init?(bytes: [UInt8]) {
        guard bytes.count == Dc192Image.size else { return nil }
        data = bytes
        // Blank images of app versions up to 1.15 had no valid settings block.
        if looksValid && (data[Dc192Image.settingsEnd] != 0x99 || data[Dc192Image.settingsEnd + 1] != 0x66) {
            Dc192Image.writeDefaultSettings(&data)
        }
    }

    var looksValid: Bool { data[0x100] == 0xAA && data[0x101] == 0x55 && data[0x102] == 0xAA && data[0x103] == 0x55 }

    // MARK: settings block (0x0100)

    private static let joystickBase = 0x0106
    private static let settingsEnd = 0x01C6

    /// Channel 1, fade on all channels, no joystick channels; filler bytes as the console writes them.
    private static func writeDefaultSettings(_ d: inout [UInt8]) {
        for i in 0x100..<0x200 { d[i] = 0 }
        d[0x100] = 0xAA; d[0x101] = 0x55; d[0x102] = 0xAA; d[0x103] = 0x55
        d[settingsEnd] = 0x99; d[settingsEnd + 1] = 0x66
        for i in 0x1CC..<0x1FF { d[i] = 0xFF }
    }

    /// MIDI channel the console listens on (1...16).
    var midiChannel: Int {
        get { data[0x104] < 16 ? Int(data[0x104]) + 1 : 1 }
        set { data[0x104] = UInt8(min(max(newValue, 1), 16) - 1) }
    }

    /// True: the FADE TIME fader affects all channels; false: only pan/tilt.
    var fadeAll: Bool {
        get { data[0x105] == 0 }
        set { data[0x105] = newValue ? 0 : 0xFF }
    }

    enum JoystickAxis: String, CaseIterable, Identifiable {
        case pan = "Pan", tilt = "Tilt"
        var id: String { rawValue }
    }

    /// Channels within the fixture (1...16, 0 = none) that the joystick moves.
    struct JoystickAssignment: Equatable {
        var coarse = 0
        var fine = 0
        var reverse = false
    }

    // Per fixture: pan fine, pan coarse, the same reversed, tilt fine, tilt coarse, the same reversed.
    private static func joystickOffset(_ fixture: Int, _ axis: JoystickAxis) -> Int {
        joystickBase + fixture * 8 + (axis == .tilt ? 4 : 0)
    }

    private func joystickByte(_ o: Int) -> Int { Int(data[o]) <= Dc192Image.channelsPerFixture ? Int(data[o]) : 0 }

    func joystick(_ fixture: Int, _ axis: JoystickAxis) -> JoystickAssignment {
        var o = Dc192Image.joystickOffset(fixture, axis)
        let normal = joystickByte(o) != 0 || joystickByte(o + 1) != 0
        let reversed = joystickByte(o + 2) != 0 || joystickByte(o + 3) != 0
        if !normal && reversed { o += 2 }
        return JoystickAssignment(coarse: joystickByte(o + 1), fine: joystickByte(o), reverse: !normal && reversed)
    }

    /// The console can hold a normal and a reversed assignment at once; the editor shows only one.
    func hasBothDirections(_ fixture: Int, _ axis: JoystickAxis) -> Bool {
        let o = Dc192Image.joystickOffset(fixture, axis)
        return joystickByte(o) + joystickByte(o + 1) > 0 && joystickByte(o + 2) + joystickByte(o + 3) > 0
    }

    mutating func setJoystick(_ fixture: Int, _ axis: JoystickAxis, _ a: JoystickAssignment) {
        var o = Dc192Image.joystickOffset(fixture, axis)
        for i in 0..<4 { data[o + i] = 0 }
        if a.reverse { o += 2 }
        data[o] = UInt8(min(max(a.fine, 0), Dc192Image.channelsPerFixture))
        data[o + 1] = UInt8(min(max(a.coarse, 0), Dc192Image.channelsPerFixture))
    }

    mutating func clearJoystick(_ fixture: Int) {
        for i in 0..<8 { data[Dc192Image.joystickBase + fixture * 8 + i] = 0 }
    }

    static func sceneIndex(bank: Int, scene: Int) -> Int { bank * scenesPerBank + scene }
    static func offset(_ index: Int) -> Int { sceneBase + index * blockSize }

    func isRecorded(_ index: Int) -> Bool {
        let o = Dc192Image.offset(index)
        return data[o] == 0x99 && data[o + 1] == 0x66 && data[o + 0xC2] == 0x99 && data[o + 0xC3] == 0x66
    }

    func channel(_ index: Int, _ ch: Int) -> UInt8 {
        isRecorded(index) ? data[Dc192Image.offset(index) + 2 + ch] : 0
    }

    func scene(_ index: Int) -> [UInt8] {
        guard isRecorded(index) else { return [UInt8](repeating: 0, count: Dc192Image.channels) }
        let o = Dc192Image.offset(index) + 2
        return Array(data[o..<(o + Dc192Image.channels)])
    }

    mutating func setChannel(_ index: Int, _ ch: Int, _ value: UInt8) {
        ensureRecorded(index)
        data[Dc192Image.offset(index) + 2 + ch] = value
    }

    mutating func setScene(_ index: Int, _ values: [UInt8]) {
        guard values.count == Dc192Image.channels else { return }
        ensureRecorded(index)
        let o = Dc192Image.offset(index) + 2
        for i in 0..<Dc192Image.channels { data[o + i] = values[i] }
    }

    mutating func clearScene(_ index: Int) {
        let o = Dc192Image.offset(index)
        for i in 0..<Dc192Image.blockSize { data[o + i] = 0 }
        writeMarkers(o)
    }

    /// Makes the scene empty, as if it had never been recorded.
    mutating func eraseScene(_ index: Int) {
        let o = Dc192Image.offset(index)
        for i in 0..<Dc192Image.blockSize { data[o + i] = 0xFF }
    }

    private mutating func ensureRecorded(_ index: Int) {
        if isRecorded(index) { return }
        clearScene(index)
    }

    private mutating func writeMarkers(_ o: Int) {
        data[o] = 0x99; data[o + 1] = 0x66
        data[o + 0xC2] = 0x99; data[o + 0xC3] = 0x66
    }

    // Chase block: N, N step bytes, ~N, "99 66"; rest is stale. Step byte = scene << 5 | bank.
    static let maxChaseSteps = 240
    static func stepToScene(_ b: UInt8) -> Int { Int(b & 0x1F) * scenesPerBank + Int(b >> 5) }
    static func sceneToStep(_ i: Int) -> UInt8 { UInt8((i % scenesPerBank) << 5 | i / scenesPerBank) }

    /// Scene indices (bank*8 + scene) of the chase steps, in playback order.
    func chaseSteps(_ chase: Int) -> [Int] {
        let o = Dc192Image.chaseBase + chase * Dc192Image.blockSize
        let n = Int(data[o])
        if n == 0 || n > Dc192Image.maxChaseSteps { return [] }
        return (0..<n).map { Dc192Image.stepToScene(data[o + 1 + $0]) }.filter { $0 < Dc192Image.sceneCount }
    }

    mutating func setChaseSteps(_ chase: Int, _ scenes: [Int]) {
        let o = Dc192Image.chaseBase + chase * Dc192Image.blockSize
        let n = min(scenes.count, Dc192Image.maxChaseSteps)
        for i in 0..<Dc192Image.blockSize { data[o + i] = 0xFF }
        data[o] = UInt8(n)
        if n > 0 {
            for i in 0..<n { data[o + 1 + i] = Dc192Image.sceneToStep(scenes[i]) }
            data[o + 1 + n] = ~UInt8(n)
            data[o + 2 + n] = 0x99
            data[o + 3 + n] = 0x66
        }
    }

    /// Blank memory that keeps the console settings (MIDI channel, fade mode, joystick).
    func withoutScenesAndChases() -> Dc192Image {
        var img = Dc192Image()
        img.data.replaceSubrange(0x100..<0x200, with: data[0x100..<0x200])
        return img
    }

    var isEmpty: Bool { recordedSceneCount == 0 && (0..<Dc192Image.chases).allSatisfy { chaseSteps($0).isEmpty } }

    var recordedSceneCount: Int { (0..<Dc192Image.sceneCount).filter { isRecorded($0) }.count }

    static func sceneName(_ index: Int) -> String { "Bank \(index / scenesPerBank + 1) · Szene \(index % scenesPerBank + 1)" }
}

/// MIDI note map of the DC-192 (DIN MIDI IN, DMX mode).
enum Dc192Midi {
    static let audio = 50, auto = 51, blackout = 52
    static func chase(_ i: Int) -> Int { i }
    static func scene(_ i: Int) -> Int { 12 + i }
    static func bank(_ i: Int) -> Int { 20 + i }

    static func describe(_ note: Int) -> String {
        switch note {
        case 0..<12: return "Chase \(note + 1)"
        case 12..<20: return "Szene \(note - 11)"
        case 20..<50: return "Bank \(note - 19)"
        case 50: return "Audio"
        case 51: return "Auto"
        case 52: return "Blackout"
        default: return "Note \(note)"
        }
    }
}

struct BinDocument: FileDocument {
    static var readableContentTypes: [UTType] { [.data] }
    var bytes: [UInt8]

    init(bytes: [UInt8]) { self.bytes = bytes }

    init(configuration: ReadConfiguration) throws {
        guard let d = configuration.file.regularFileContents else { throw CocoaError(.fileReadCorruptFile) }
        bytes = [UInt8](d)
    }

    func fileWrapper(configuration: WriteConfiguration) throws -> FileWrapper {
        FileWrapper(regularFileWithContents: Data(bytes))
    }
}
