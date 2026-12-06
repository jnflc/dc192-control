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
        let hdr: [UInt8] = [0xAA, 0x55, 0xAA, 0x55, 0x00, 0x00, 0x00, 0x01]
        for (i, b) in hdr.enumerated() { d[0x100 + i] = b }
        for c in 0..<Dc192Image.chases { d[Dc192Image.chaseBase + c * Dc192Image.blockSize] = 0 }
        data = d
    }

    init?(bytes: [UInt8]) {
        guard bytes.count == Dc192Image.size else { return nil }
        data = bytes
    }

    var looksValid: Bool { data[0x100] == 0xAA && data[0x101] == 0x55 && data[0x102] == 0xAA && data[0x103] == 0x55 }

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

    private mutating func ensureRecorded(_ index: Int) {
        if isRecorded(index) { return }
        clearScene(index)
    }

    private mutating func writeMarkers(_ o: Int) {
        data[o] = 0x99; data[o + 1] = 0x66
        data[o + 0xC2] = 0x99; data[o + 0xC3] = 0x66
    }

    func chaseSteps(_ chase: Int) -> [Int] {
        let o = Dc192Image.chaseBase + chase * Dc192Image.blockSize
        let n = Int(data[o])
        if n == 0xFF || n == 0 { return [] }
        return (0..<min(n, 255)).map { Int(data[o + 1 + $0]) }
    }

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
