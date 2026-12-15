import Foundation
import Network

/// Low-latency MIDI to the bridge over UDP (firmware 3.4+, see firmware/src/live.h). Every datagram is repeated until
/// the bridge acknowledges it; the bridge plays repeated ones only once. While packets arrive the bridge pauses
/// Bluetooth and WLAN power saving, which otherwise delays each packet by up to some 100 ms.
@MainActor
final class LiveLink {
    static let port: NWEndpoint.Port = 1920
    /// One link per bridge address (BridgeClient itself is a value created per call).
    private static var current: LiveLink?

    static func link(host: String) -> LiveLink {
        if let c = current, c.host == host, !c.failed { return c }
        current?.connection.cancel()
        let l = LiveLink(host: host)
        current = l
        return l
    }

    static func close() { current?.connection.cancel(); current = nil }

    let host: String
    private let connection: NWConnection
    private var seq = UInt16.random(in: 0...UInt16.max)
    private var acked = Set<UInt16>()
    private var failed = false
    /// The bridge has answered at least once, so its firmware supports live mode.
    private(set) var available = false
    /// Bluetooth and power saving are paused in the bridge.
    private(set) var lowLatency = false

    private init(host: String) {
        self.host = host
        let params = NWParameters.udp
        params.serviceClass = .interactiveVoice
        connection = NWConnection(host: NWEndpoint.Host(host), port: LiveLink.port, using: params)
        connection.stateUpdateHandler = { [weak self] s in
            if case .failed = s { MainActor.assumeIsolated { self?.failed = true } }
        }
        connection.start(queue: .main)
        receive()
    }

    private func receive() {
        connection.receiveMessage { [weak self] data, _, _, error in
            MainActor.assumeIsolated {
                guard let self else { return }
                if let d = data.map({ [UInt8]($0) }), d.count == 6, d[0] == 0x44, d[1] == 0x4C, d[2] == 0x41 {
                    self.available = true
                    self.lowLatency = d[5] != 0
                    self.acked.insert(UInt16(d[3]) | UInt16(d[4]) << 8)
                }
                if error == nil { self.receive() } else { self.failed = true }
            }
        }
    }

    private func exchange(_ type: UInt8, _ bytes: [UInt8]) async throws -> Bool {
        seq &+= 1
        let n = seq
        let packet = Data([0x44, 0x4C, type, UInt8(n & 0xFF), UInt8(n >> 8)] + bytes)
        defer { acked.remove(n) }
        let start = ContinuousClock.now
        var wait = 15
        while ContinuousClock.now - start < .milliseconds(1500), !failed {
            connection.send(content: packet, completion: .idempotent)
            let until = ContinuousClock.now + .milliseconds(wait)
            while ContinuousClock.now < until {
                try await Task.sleep(for: .milliseconds(3))
                if acked.contains(n) { return true }
            }
            wait = min(wait * 2, 120)
        }
        return false
    }

    /// Prepares and holds the low-latency mode; true while it is active.
    func keepAlive() async throws -> Bool { try await exchange(0x4B, []) && lowLatency }

    func send(_ midi: [UInt8]) async throws {
        guard try await exchange(0x4D, midi) else { throw BridgeError.http("Die Bridge hat den MIDI-Befehl nicht bestätigt.") }
    }
}
