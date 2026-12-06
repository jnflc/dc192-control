import CoreMIDI
import Foundation

struct MidiEndpoint: Identifiable, Hashable {
    let id: MIDIUniqueID
    let ref: MIDIEndpointRef
    let name: String
}

/// CoreMIDI access. On the iPad the DC-192's rear USB port appears as "USB MIDI" (class compliant).
final class MidiManager: ObservableObject {
    @Published var destinations: [MidiEndpoint] = []
    @Published var sources: [MidiEndpoint] = []
    @Published var log: [String] = []

    private var client = MIDIClientRef()
    private var outPort = MIDIPortRef()
    private var inPort = MIDIPortRef()
    private var connected: MIDIEndpointRef = 0

    init() {
        MIDIClientCreateWithBlock("DC192" as CFString, &client) { [weak self] _ in
            DispatchQueue.main.async { self?.refresh() }
        }
        MIDIOutputPortCreate(client, "DC192 Out" as CFString, &outPort)
        MIDIInputPortCreateWithProtocol(client, "DC192 In" as CFString, ._1_0, &inPort) { [weak self] list, _ in
            self?.handle(list)
        }
        refresh()
    }

    private static func name(_ e: MIDIEndpointRef) -> String {
        var s: Unmanaged<CFString>?
        MIDIObjectGetStringProperty(e, kMIDIPropertyDisplayName, &s)
        return (s?.takeRetainedValue() as String?) ?? "MIDI"
    }

    private static func uid(_ e: MIDIEndpointRef) -> MIDIUniqueID {
        var u: MIDIUniqueID = 0
        MIDIObjectGetIntegerProperty(e, kMIDIPropertyUniqueID, &u)
        return u
    }

    func refresh() {
        destinations = (0..<MIDIGetNumberOfDestinations()).map {
            let e = MIDIGetDestination($0)
            return MidiEndpoint(id: MidiManager.uid(e), ref: e, name: MidiManager.name(e))
        }
        sources = (0..<MIDIGetNumberOfSources()).map {
            let e = MIDIGetSource($0)
            return MidiEndpoint(id: MidiManager.uid(e), ref: e, name: MidiManager.name(e))
        }
    }

    func listen(to source: MidiEndpoint?) {
        if connected != 0 { MIDIPortDisconnectSource(inPort, connected); connected = 0 }
        guard let s = source else { return }
        MIDIPortConnectSource(inPort, s.ref, nil)
        connected = s.ref
    }

    /// Sends 3-byte MIDI 1.0 channel messages as Universal MIDI Packets.
    func send(_ bytes: [UInt8], to dest: MidiEndpoint) {
        var i = 0
        while i + 2 < bytes.count {
            let word: UInt32 = 0x2000_0000 | (UInt32(bytes[i]) << 16) | (UInt32(bytes[i + 1]) << 8) | UInt32(bytes[i + 2])
            var list = MIDIEventList()
            let pkt = MIDIEventListInit(&list, ._1_0)
            var w = word
            _ = MIDIEventListAdd(&list, MemoryLayout<MIDIEventList>.size, pkt, 0, 1, &w)
            MIDISendEventList(outPort, dest.ref, &list)
            i += 3
        }
    }

    private func handle(_ listPtr: UnsafePointer<MIDIEventList>) {
        var lines: [String] = []
        for packet in listPtr.unsafeSequence() {
            let count = Int(packet.pointee.wordCount)
            let words = withUnsafeBytes(of: packet.pointee.words) { raw in
                Array(raw.bindMemory(to: UInt32.self).prefix(count))
            }
            for w in words where (w >> 28) == 0x2 {
                let status = UInt8((w >> 16) & 0xFF), d1 = Int((w >> 8) & 0x7F), d2 = Int(w & 0x7F)
                if status & 0xF0 == 0x90 && d2 > 0 {
                    lines.append("← Pult: \(Dc192Midi.describe(d1)) gedrückt (Kanal \(Int(status & 0x0F) + 1))")
                } else if status & 0xF0 != 0x80 && status & 0xF0 != 0x90 {
                    lines.append(String(format: "← %02X %02X %02X", status, d1, d2))
                }
            }
        }
        if !lines.isEmpty { DispatchQueue.main.async { self.append(lines) } }
    }

    func append(_ lines: [String]) {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss"
        let t = f.string(from: Date())
        log.insert(contentsOf: lines.map { "\(t)  \($0)" }, at: 0)
        if log.count > 200 { log.removeLast(log.count - 200) }
    }
}
