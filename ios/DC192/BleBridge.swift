import Foundation
import CoreBluetooth

/// Bridge over Bluetooth LE: the same text line protocol as the USB console, carried by two GATT
/// characteristics (see firmware/src/ble.h). All CoreBluetooth work and all mutable state live on `q`.
final class BleBridge: NSObject, ObservableObject, BridgeTransport, CBCentralManagerDelegate, CBPeripheralDelegate {
    static let serviceUUID = CBUUID(string: "0D1C0001-8B8E-4F6A-9C2B-3F1D2C192000")
    static let rxUUID = CBUUID(string: "0D1C0002-8B8E-4F6A-9C2B-3F1D2C192000")
    static let txUUID = CBUUID(string: "0D1C0003-8B8E-4F6A-9C2B-3F1D2C192000")
    static let midiUUID = CBUUID(string: "03B80E5A-EDE8-4B33-A751-6CE34EC4C700")
    /// Firmware 3.1+ advertises manufacturer data FF FF 'D' 'C' (plus BLE-MIDI); 3.0 advertised the command service.
    static let marker = Data([0xFF, 0xFF, 0x44, 0x43])

    struct Found: Identifiable, Equatable {
        let id: UUID
        var name: String
        var rssi: Int
    }

    // UI state (main thread)
    @Published private(set) var found: [Found] = []
    @Published private(set) var scanning = false
    @Published private(set) var connected = false
    @Published private(set) var connectedName = ""
    @Published private(set) var problem: String?

    private let q = DispatchQueue(label: "dc192.ble")
    private var central: CBCentralManager?
    private var stateWaiters: [CheckedContinuation<Void, Error>] = []
    private var peripheral: CBPeripheral?
    private var rx: CBCharacteristic?
    private var connectCont: CheckedContinuation<Void, Error>?
    private var wantScan = false
    private var rxBuffer = Data()
    private var outQueue = Data()
    private var waiters: [Int: (match: (String) -> Bool, cont: CheckedContinuation<String, Error>)] = [:]
    private var nextId = 0
    private var collector: ((String) -> Void)?
    private let gate = Gate()
    private var bridgeIds = Set<UUID>()
    private var userClosing = false
    private var rttMs = 0
    /// Called on the main thread when the link drops without the user asking for it.
    var onUnexpectedDisconnect: (() -> Void)?

    // MARK: central

    private func onMain(_ f: @escaping () -> Void) { DispatchQueue.main.async(execute: f) }

    /// Creates the central on first use (this shows the Bluetooth permission prompt) and waits until it is powered on.
    private func ensureCentral() async throws {
        try await withCheckedThrowingContinuation { (c: CheckedContinuation<Void, Error>) in
            q.async {
                if let cm = self.central, cm.state != .unknown && cm.state != .resetting {
                    if let e = Self.stateError(cm.state) { c.resume(throwing: e) } else { c.resume() }
                    return
                }
                self.stateWaiters.append(c)
                if self.central == nil { self.central = CBCentralManager(delegate: self, queue: self.q) }
            }
        }
    }

    private static func stateError(_ s: CBManagerState) -> Error? {
        switch s {
        case .poweredOn: return nil
        case .poweredOff: return BridgeError.ble("Bluetooth ist ausgeschaltet (Kontrollzentrum oder Einstellungen).")
        case .unauthorized: return BridgeError.ble("Die App darf Bluetooth nicht verwenden – in den Einstellungen unter DC-192 erlauben.")
        case .unsupported: return BridgeError.ble("Dieses Gerät unterstützt kein Bluetooth LE.")
        default: return BridgeError.ble("Bluetooth ist nicht bereit.")
        }
    }

    func centralManagerDidUpdateState(_ cm: CBCentralManager) {
        if cm.state == .unknown || cm.state == .resetting { return }
        let err = Self.stateError(cm.state)
        let w = stateWaiters
        stateWaiters = []
        for c in w { if let e = err { c.resume(throwing: e) } else { c.resume() } }
        onMain { self.problem = err?.localizedDescription }
        if err == nil && wantScan { startScanOnQueue() }
        if err != nil { dropConnection(BridgeError.ble("Bluetooth wurde ausgeschaltet.")) }
    }

    // MARK: scanning

    func startScan() {
        Task {
            do {
                try await ensureCentral()
                q.async { self.wantScan = true; self.startScanOnQueue() }
            } catch {
                onMain { self.problem = error.localizedDescription }
            }
        }
    }

    private func startScanOnQueue() {
        guard let cm = central, cm.state == .poweredOn else { return }
        cm.scanForPeripherals(withServices: [Self.serviceUUID, Self.midiUUID], options: nil)
        onMain { self.scanning = true; self.problem = nil }
    }

    func stopScan() {
        q.async {
            self.wantScan = false
            self.central?.stopScan()
            self.onMain { self.scanning = false }
        }
    }

    func centralManager(_ cm: CBCentralManager, didDiscover p: CBPeripheral, advertisementData: [String: Any], rssi: NSNumber) {
        let uuids = (advertisementData[CBAdvertisementDataServiceUUIDsKey] as? [CBUUID]) ?? []
        let mfg = advertisementData[CBAdvertisementDataManufacturerDataKey] as? Data
        if uuids.contains(Self.serviceUUID) || mfg == Self.marker { bridgeIds.insert(p.identifier) }
        guard bridgeIds.contains(p.identifier) else { return }  // some other BLE-MIDI device
        let name = (advertisementData[CBAdvertisementDataLocalNameKey] as? String) ?? p.name ?? "DC192-Bridge"
        let f = Found(id: p.identifier, name: name, rssi: rssi.intValue)
        onMain {
            if let i = self.found.firstIndex(where: { $0.id == f.id }) { self.found[i] = f } else { self.found.append(f) }
            self.found.sort { $0.rssi > $1.rssi }
        }
    }

    // MARK: connecting

    func connect(_ id: UUID) async throws {
        try await ensureCentral()
        try await withCheckedThrowingContinuation { (c: CheckedContinuation<Void, Error>) in
            q.async {
                guard let cm = self.central else { c.resume(throwing: BridgeError.ble("Bluetooth ist nicht bereit.")); return }
                self.userClosing = false
                if let old = self.peripheral { cm.cancelPeripheralConnection(old) }
                self.dropConnection(nil)
                guard let p = cm.retrievePeripherals(withIdentifiers: [id]).first else {
                    c.resume(throwing: BridgeError.ble("Bridge nicht gefunden – bitte neu suchen."))
                    return
                }
                self.peripheral = p
                self.connectCont = c
                p.delegate = self
                cm.connect(p, options: nil)
                self.q.asyncAfter(deadline: .now() + 12) {
                    if let cc = self.connectCont, self.peripheral === p {
                        self.connectCont = nil
                        cm.cancelPeripheralConnection(p)
                        self.peripheral = nil
                        cc.resume(throwing: BridgeError.ble("Bridge per Bluetooth nicht erreichbar. Steckt sie im Pult, und ist Bluetooth in der Bridge an?"))
                    }
                }
            }
        }
        let name = ((try? await status().ble_name) ?? nil) ?? "DC192-Bridge"
        onMain {
            self.connected = true
            self.connectedName = name
            if let i = self.found.firstIndex(where: { $0.id == id }) { self.found[i].name = name }
        }
    }

    func disconnect() {
        q.async {
            self.userClosing = true
            if let p = self.peripheral { self.central?.cancelPeripheralConnection(p) }
            self.dropConnection(BridgeError.ble("Getrennt."))
        }
    }

    private func finishConnect(_ error: Error?) {
        guard let c = connectCont else { return }
        connectCont = nil
        if let e = error {
            if let p = peripheral { central?.cancelPeripheralConnection(p) }
            peripheral = nil
            c.resume(throwing: e)
        } else {
            c.resume()
        }
    }

    /// Forgets the link; fails pending commands with `error`.
    private func dropConnection(_ error: Error?) {
        let w = waiters
        waiters = [:]
        for (_, x) in w { x.cont.resume(throwing: error ?? BridgeError.ble("Bluetooth-Verbindung verloren.")) }
        if peripheral != nil && connectCont == nil { peripheral = nil }
        rx = nil
        rxBuffer.removeAll()
        outQueue.removeAll()
        collector = nil
        onMain { self.connected = false }
    }

    func centralManager(_ cm: CBCentralManager, didConnect p: CBPeripheral) {
        p.discoverServices([Self.serviceUUID])
    }

    func centralManager(_ cm: CBCentralManager, didFailToConnect p: CBPeripheral, error: Error?) {
        finishConnect(BridgeError.ble("Verbindung fehlgeschlagen: \(error?.localizedDescription ?? "unbekannt")"))
    }

    func centralManager(_ cm: CBCentralManager, didDisconnectPeripheral p: CBPeripheral, error: Error?) {
        guard p === peripheral else { return }
        let wasUp = connectCont == nil && rx != nil
        finishConnect(BridgeError.ble("Bridge hat die Verbindung getrennt."))
        peripheral = nil
        dropConnection(BridgeError.ble("Bluetooth-Verbindung zur Bridge verloren."))
        let expected = userClosing
        userClosing = false
        if wasUp && !expected { onMain { self.onUnexpectedDisconnect?() } }
    }

    func peripheral(_ p: CBPeripheral, didDiscoverServices error: Error?) {
        guard let s = p.services?.first(where: { $0.uuid == Self.serviceUUID }) else {
            finishConnect(BridgeError.ble("Unerwartetes Bluetooth-Gerät (Dienst fehlt)."))
            return
        }
        p.discoverCharacteristics([Self.rxUUID, Self.txUUID], for: s)
    }

    func peripheral(_ p: CBPeripheral, didDiscoverCharacteristicsFor s: CBService, error: Error?) {
        let chars = s.characteristics ?? []
        guard let r = chars.first(where: { $0.uuid == Self.rxUUID }), let t = chars.first(where: { $0.uuid == Self.txUUID }) else {
            finishConnect(BridgeError.ble("Unerwarteter Bluetooth-Dienst (alte Firmware?)."))
            return
        }
        rx = r
        p.setNotifyValue(true, for: t)
    }

    func peripheral(_ p: CBPeripheral, didUpdateNotificationStateFor c: CBCharacteristic, error: Error?) {
        if let e = error { finishConnect(BridgeError.ble("Benachrichtigungen der Bridge: \(e.localizedDescription)")) }
        else { finishConnect(nil) }
    }

    // MARK: line protocol

    func peripheral(_ p: CBPeripheral, didUpdateValueFor c: CBCharacteristic, error: Error?) {
        guard c.uuid == Self.txUUID, let v = c.value else { return }
        rxBuffer.append(v)
        while let nl = rxBuffer.firstIndex(of: 0x0A) {
            var lineData = rxBuffer[rxBuffer.startIndex..<nl]
            if lineData.last == 0x0D { lineData = lineData.dropLast() }
            rxBuffer.removeSubrange(rxBuffer.startIndex...nl)
            dispatch(String(decoding: lineData, as: UTF8.self))
        }
    }

    private func dispatch(_ line: String) {
        collector?(line)
        for (id, w) in waiters where w.match(line) {
            waiters.removeValue(forKey: id)
            w.cont.resume(returning: line)
        }
    }

    private func pump() {
        guard let p = peripheral, let r = rx else { return }
        let chunk = max(20, min(p.maximumWriteValueLength(for: .withoutResponse), 512))
        while !outQueue.isEmpty && p.canSendWriteWithoutResponse {
            let n = min(chunk, outQueue.count)
            p.writeValue(outQueue.prefix(n), for: r, type: .withoutResponse)
            outQueue.removeFirst(n)
        }
    }

    func peripheralIsReady(toSendWriteWithoutResponse p: CBPeripheral) { pump() }

    /// Writes `line` (if any) and waits for the first reply line matching `match`.
    private func exchange(_ line: String?, timeout: Double, what: String, match: @escaping (String) -> Bool) async throws -> String {
        try await withCheckedThrowingContinuation { (c: CheckedContinuation<String, Error>) in
            q.async {
                guard self.peripheral != nil, self.rx != nil else {
                    c.resume(throwing: BridgeError.ble("Nicht per Bluetooth verbunden."))
                    return
                }
                let id = self.nextId
                self.nextId += 1
                self.waiters[id] = (match, c)
                self.q.asyncAfter(deadline: .now() + timeout) {
                    if let w = self.waiters.removeValue(forKey: id) { w.cont.resume(throwing: BridgeError.timeout(what)) }
                }
                if let l = line {
                    self.outQueue.append(Data((l + "\n").utf8))
                    self.pump()
                }
            }
        }
    }

    private func command(_ line: String, timeout: Double = 6, match: @escaping (String) -> Bool) async throws -> String {
        let what = String(line.prefix { $0 != " " })
        return try await exchange(line, timeout: timeout, what: what, match: match)
    }

    private func checked(_ reply: String) throws -> String {
        if reply.hasPrefix("# ERR") { throw BridgeError.http(String(reply.dropFirst(2))) }
        return reply
    }

    private func locked<T>(_ f: () async throws -> T) async throws -> T {
        await gate.enter()
        do { let r = try await f(); await gate.leave(); return r }
        catch { await gate.leave(); throw error }
    }

    private static func hexBytes<S: StringProtocol>(_ s: S) -> [UInt8]? {
        var out = [UInt8]()
        out.reserveCapacity(s.utf8.count / 2)
        var hi: UInt8?
        for ch in s.utf8 {
            let v: UInt8
            switch ch {
            case 48...57: v = ch - 48
            case 65...70: v = ch - 55
            case 97...102: v = ch - 87
            default: return nil
            }
            if let h = hi { out.append(h << 4 | v); hi = nil } else { hi = v }
        }
        return hi == nil ? out : nil
    }

    // MARK: BridgeTransport

    func status() async throws -> BridgeStatus {
        try await locked {
            let r = try await command("INFO") { $0.hasPrefix("# INFO ") }
            return try JSONDecoder().decode(BridgeStatus.self, from: Data(r.dropFirst(7).utf8))
        }
    }

    func resetReceive() async throws {
        _ = try await locked { try await command("RX") { $0.hasPrefix("# OK rx") } }
    }

    func getImage() async throws -> [UInt8] {
        try await locked {
            var img = [UInt8](repeating: 0, count: Dc192Image.size)
            var count = 0
            q.sync {
                collector = { l in
                    guard l.hasPrefix("P "), l.utf8.count >= 7 + 256 else { return }
                    let chars = Array(l.utf8)
                    guard let a = Self.hexBytes(String(decoding: chars[2..<6], as: UTF8.self)),
                          let d = Self.hexBytes(String(decoding: chars[7..<263], as: UTF8.self)), d.count == 128 else { return }
                    let addr = Int(a[0]) << 8 | Int(a[1])
                    guard addr + 128 <= img.count else { return }
                    img.replaceSubrange(addr..<addr + 128, with: d)
                    count += 1
                }
            }
            defer { q.sync { collector = nil } }
            _ = try await command("GET", timeout: 40) { $0 == "# IMG END" }
            let (got, data) = q.sync { (count, img) }
            if got != 512 { throw BridgeError.http("Unvollständige Übertragung (\(got)/512 Pakete).") }
            return data
        }
    }

    func putImage(_ bytes: [UInt8]) async throws {
        guard bytes.count == Dc192Image.size else { throw BridgeError.badImage(bytes.count) }
        try await locked {
            try await withThrowingTaskGroup(of: String.self) { group in
                var inFlight = 0
                for a in stride(from: 0, to: Dc192Image.size, by: 128) {
                    let addr = String(format: "%04X", a)
                    let hex = bytes[a..<a + 128].map { String(format: "%02X", $0) }.joined()
                    group.addTask {
                        try await self.command("PUT \(addr) \(hex)", timeout: 10) { $0 == "# OK \(addr)" || $0.hasPrefix("# ERR") }
                    }
                    inFlight += 1
                    if inFlight >= 8, let r = try await group.next() { _ = try checked(r); inFlight -= 1 }
                }
                for try await r in group { _ = try checked(r) }
            }
        }
    }

    /// OTA BEGIN, then 512-byte "OTA W" lines (4 in flight, the bridge's Bluetooth buffer is 8 KB), then OTA END.
    func updateFirmware(_ data: [UInt8], progress: @escaping (Double) -> Void) async throws {
        func otaChecked(_ r: String) throws {
            if r.hasPrefix("# ERR ota: ") { throw BridgeError.http(String(r.dropFirst(11))) }
            _ = try checked(r)
        }
        try await locked {
            let begin = try await command("OTA BEGIN \(data.count)", timeout: 20) { $0.hasPrefix("# OK ota begin") || $0.hasPrefix("# ERR") }
            if begin.hasPrefix("# ERR") && !begin.hasPrefix("# ERR ota") { throw BridgeError.http(FirmwareFile.tooOld) }
            try otaChecked(begin)
            do {
                try await withThrowingTaskGroup(of: String.self) { group in
                    var inFlight = 0
                    for off in stride(from: 0, to: data.count, by: 512) {
                        let a = String(off, radix: 16, uppercase: true)
                        let line = "OTA W \(a) " + Hex.encode(data[off..<min(off + 512, data.count)])
                        group.addTask {
                            try await self.command(line, timeout: 30) { $0 == "# OK ota \(a)" || $0.hasPrefix("# ERR") }
                        }
                        inFlight += 1
                        if inFlight >= 4, let r = try await group.next() { try otaChecked(r); inFlight -= 1 }
                        if off % 16384 == 0 { progress(Double(off) / Double(data.count)) }
                    }
                    for try await r in group { try otaChecked(r) }
                }
            } catch {
                _ = try? await command("OTA ABORT", timeout: 5) { $0.hasPrefix("# OK ota abort") || $0.hasPrefix("# ERR") }
                throw error
            }
            try otaChecked(try await command("OTA END", timeout: 30) { $0.hasPrefix("# OK ota end") || $0.hasPrefix("# ERR") })
            progress(1)
        }
    }

    func startSend(gapMs: Int?) async throws {
        let line = gapMs.map { "SEND \($0)" } ?? "SEND"
        _ = try await locked { () async throws -> String in
            let r = try await command(line) { $0.hasPrefix("# OK send") || $0.hasPrefix("# ERR") }
            return try checked(r)
        }
    }

    func abort() async throws {
        _ = try await locked { try await command("ABORT") { $0.hasPrefix("# OK abort") } }
    }

    /// Live mode over Bluetooth (firmware 3.5+, see firmware/src/live.h): short interval (Apple devices: 15 ms at best),
    /// WLAN of the bridge paused.
    func keepLive() async -> LiveInfo {
        let last = q.sync { rttMs }
        let r: (reply: String, ms: Int)? = try? await locked {
            let t0 = DispatchTime.now().uptimeNanoseconds
            let reply = try await command("LIVE 12 \(last)", timeout: 4) { $0.hasPrefix("# OK live") || $0.hasPrefix("# ERR unknown") }
            return (reply, Int((DispatchTime.now().uptimeNanoseconds - t0 + 999_999) / 1_000_000))
        }
        guard let r else { return LiveInfo() }
        let p = r.reply.split(separator: " ")
        guard p.count >= 5, let mode = Int(p[3]), let us = Int(p[4]) else {
            return LiveInfo(text: "Bluetooth ohne Live-Modus (braucht Bridge-Firmware 3.5).", next: 5)
        }
        q.sync { rttMs = r.ms }
        let t = "Takt \((Double(us) / 1000).formatted(.number.precision(.fractionLength(0...2)))) ms, Antwort nach \(r.ms) ms"
        switch mode {
        case 1: return LiveInfo(active: true, text: "Live-Modus über Bluetooth aktiv: \(t). WLAN der Bridge pausiert.")
        case 2: return LiveInfo(active: true, text: "Live-Modus über Bluetooth: \(t). WLAN bleibt an, solange es eine andere App benutzt.")
        default: return LiveInfo(text: "Live-Modus nicht aktiv.")
        }
    }

    func endLive() async {
        _ = try? await locked { try await command("LIVE 0", timeout: 2) { $0.hasPrefix("# OK live") || $0.hasPrefix("# ERR unknown") } }
    }

    func midi(_ bytes: [UInt8]) async throws {
        let hex = bytes.map { String(format: "%02X", $0) }.joined()
        // Not behind other commands: every answer belongs to a "MIDI" line.
        _ = try await command("MIDI \(hex)") { $0.hasPrefix("# OK midi") }
    }

    func getConfig() async throws -> BridgeConfig {
        try await locked {
            let r = try await command("CFG") { $0.hasPrefix("# CFG ") || $0.hasPrefix("# ERR") }
            guard r.hasPrefix("# CFG ") else { throw BridgeError.oldFirmware }
            return try JSONDecoder().decode(BridgeConfig.self, from: Data(r.dropFirst(6).utf8))
        }
    }

    func setConfig(_ values: [(String, String)]) async throws {
        try await locked {
            var errors: [String] = []
            for (k, v) in values {
                if v.contains("\n") { errors.append("\(k): Zeilenumbruch nicht erlaubt"); continue }
                let r = try await command("SET \(k) \(v)") { $0.hasPrefix("# OK set \(k)") || $0.hasPrefix("# ERR") }
                if r.hasPrefix("# ERR set ") { errors.append(String(r.dropFirst(10))) }
                else if r.hasPrefix("# ERR") { errors.append(String(r.dropFirst(2))) }
            }
            if !errors.isEmpty { throw BridgeError.rejected(errors) }
        }
    }

    func restart() async throws {
        _ = try await locked { try await command("RESTART") { $0.hasPrefix("# OK restart") } }
    }

    func log() async throws -> String {
        try await locked { () async throws -> String in
            var lines: [String] = []
            q.sync { collector = { l in if l.hasPrefix("# L ") { lines.append(String(l.dropFirst(4))) } } }
            defer { q.sync { collector = nil } }
            let r = try await command("LOG", timeout: 10) { $0 == "# LOG END" || $0.hasPrefix("# ERR") }
            if r.hasPrefix("# ERR") { throw BridgeError.http("Die Firmware der Bridge hat noch kein Protokoll (Version 3.2 nötig).") }
            return q.sync { lines.joined(separator: "\n") }
        }
    }

    func scanWifi() async throws -> [WifiNetwork] {
        try await locked { () async throws -> [WifiNetwork] in
            let r = try await command("WIFISCAN", timeout: 20) { $0.hasPrefix("# SCAN ") || $0.hasPrefix("# ERR") }
            if r.hasPrefix("# ERR scan: ") { throw BridgeError.http(String(r.dropFirst(12))) }
            if r.hasPrefix("# ERR") { throw BridgeError.http("Die Firmware der Bridge kann noch keine Netze suchen (Version 3.2 nötig).") }
            return try JSONDecoder().decode([WifiNetwork].self, from: Data(r.dropFirst(7).utf8))
        }
    }
}

/// Serialises commands so replies are not mixed up.
private actor Gate {
    private var busy = false
    private var waiting: [CheckedContinuation<Void, Never>] = []

    func enter() async {
        if !busy { busy = true; return }
        await withCheckedContinuation { waiting.append($0) }
    }

    func leave() {
        if waiting.isEmpty { busy = false } else { waiting.removeFirst().resume() }
    }
}
