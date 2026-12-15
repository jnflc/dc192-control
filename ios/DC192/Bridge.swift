import Foundation
import Network

struct BridgeStatus: Decodable {
    var fw: String = ""
    var image_valid: Bool = false
    var rx_packets: Int = 0
    var rx_complete: Bool = false
    var rx_idle_ms: Int = 0
    var tx_state: Int = 0
    var tx_pos: Int = 0
    var tx_total: Int = 513
    var wifi: String = ""
    var ip: String = ""
    var ssid: String = ""
    // firmware 3+
    var board: String?
    var host: String?
    var ble: String?
    var ble_name: String?
    // firmware 3.2+
    var wifi_error: String?
    var rssi: Int?
    var uptime_s: Int?
    var heap: Int?
    var reset: String?
    var ap_ip: String?
    // firmware 3.3+: can update itself (OTA)
    var board_key: String?
    var ota: Bool?

    /// "c3" or "s3" (firmware files dc192-bridge-<key>-*.bin).
    var boardKey: String {
        if let k = board_key, !k.isEmpty { return k }
        if board?.contains("C3") == true { return "c3" }
        if board?.contains("S3") == true { return "s3" }
        return ""
    }

    /// Why the home network does not work (empty when connected or none configured).
    var wifiProblem: String? {
        guard wifi != "sta", let e = wifi_error, !e.isEmpty else { return nil }
        return e
    }

    var wifiText: String {
        switch wifi {
        case "off": return "aus"
        case "ap": return "eigenes Netz \(ssid) (\(ip))"
        case "sta": return "\(ssid) (\(ip)\(host.map { ", \($0).local" } ?? "")\(rssi.map { $0 != 0 ? ", \($0) dBm" : "" } ?? ""))"
        case "connecting": return "verbinde mit \(ssid) …"
        case "paused": return "pausiert (Live-Modus über Bluetooth)"
        default: return "\(wifi) \(ssid) \(ip)"
        }
    }
}

struct WifiNetwork: Decodable, Identifiable, Hashable {
    var ssid: String
    var rssi: Int
    var ch: Int
    var open: Bool
    var id: String { ssid }
    var label: String { "\(ssid)  (\(rssi) dBm\(open ? ", offen" : ""))" }
}

/// All bridge settings (firmware 3+), see firmware/src/config.cpp.
struct BridgeConfig: Decodable {
    var board: String
    var host: String
    var ble_name: String
    var wifi: Int
    var ble: Int
    var ssid: String
    var pass_set: Bool
    var ap: Int
    var ap_ssid: String
    var ap_pass_set: Bool
    var tx_gap: Int
    var baud: Int
    var midi_pin: Int
    var midi_pin_default: Int
}

enum BridgeError: LocalizedError {
    case http(String)
    case badImage(Int)
    case aborted
    case rejected([String])
    case oldFirmware
    case ble(String)
    case timeout(String)

    var errorDescription: String? {
        switch self {
        case .http(let s): return "Bridge: \(s)"
        case .badImage(let n): return "Falsche Abbildgröße (\(n) Byte)"
        case .aborted: return "Senden abgebrochen"
        case .rejected(let e): return e.joined(separator: "\n")
        case .oldFirmware: return "Die Firmware der Bridge ist zu alt für Einstellungen (Version 3 nötig)."
        case .ble(let s): return s
        case .timeout(let c): return "Bridge antwortet nicht auf „\(c)“."
        }
    }
}

/// State of the low-latency mode, a text for the user and when to call keepLive() again.
struct LiveInfo {
    var active = false
    var text = ""
    var next = 1.0
}

/// Connection to the bridge, over WLAN (HTTP) or Bluetooth LE (line protocol).
protocol BridgeTransport {
    func status() async throws -> BridgeStatus
    func resetReceive() async throws
    func getImage() async throws -> [UInt8]
    func putImage(_ bytes: [UInt8]) async throws
    /// nil = the pause configured in the bridge
    func startSend(gapMs: Int?) async throws
    func abort() async throws
    func midi(_ bytes: [UInt8]) async throws
    /// Call every few seconds while the live page is open: holds the low-latency mode (WLAN, firmware 3.4+). True while active.
    func keepLive() async -> LiveInfo
    /// The live page was left.
    func endLive() async
    func getConfig() async throws -> BridgeConfig
    /// Stores settings; throws `.rejected` with the bridge's messages.
    func setConfig(_ values: [(String, String)]) async throws
    func restart() async throws
    /// Event log of the bridge (firmware 3.2+).
    func log() async throws -> String
    /// WLAN networks the bridge can see (firmware 3.2+).
    func scanWifi() async throws -> [WifiNetwork]
    /// Writes new firmware (firmware 3.3+); the bridge restarts afterwards. `progress` is called with 0…1.
    func updateFirmware(_ data: [UInt8], progress: @escaping (Double) -> Void) async throws
}

/// A bridge firmware file (the "app" image). Version and board come from the marker "DC192-FW:<version>:<board>;"
/// that firmware 3.3+ carries. The app ships the firmware it was built with.
struct FirmwareFile {
    var data: [UInt8]
    var version: String
    var board: String
    var source: String

    static let tooOld = "Die Firmware der Bridge kann sich noch nicht selbst aktualisieren (ab Version 3.3). Einmal per USB-Kabel flashen, siehe Hilfe."

    static func parse(_ data: [UInt8], source: String) throws -> FirmwareFile {
        guard data.count >= 4096, data[0] == 0xE9 else { throw BridgeError.http("Das ist keine ESP32-Firmware.") }
        if data.count > 0x9000 && data[0x8000] == 0xAA && data[0x8001] == 0x50 {
            throw BridgeError.http("Das ist das komplette Abbild für den USB-Flash („…-merged.bin“). Für das Update über die App die Datei „…-app.bin“ nehmen.")
        }
        let marker = Array("DC192-FW:".utf8)
        guard let i = find(marker, in: data) else { throw BridgeError.http("Das ist keine DC-192-Bridge-Firmware ab Version 3.3.") }
        let start = i + marker.count
        guard let end = data[start..<min(data.count, start + 64)].firstIndex(of: UInt8(ascii: ";")) else {
            throw BridgeError.http("Versionskennung der Firmware unvollständig.")
        }
        let parts = String(decoding: data[start..<end], as: UTF8.self).split(separator: ":").map(String.init)
        guard parts.count == 2 else { throw BridgeError.http("Versionskennung der Firmware unlesbar.") }
        return FirmwareFile(data: data, version: parts[0], board: parts[1], source: source)
    }

    private static func find(_ needle: [UInt8], in hay: [UInt8]) -> Int? {
        guard hay.count >= needle.count else { return nil }
        let first = needle[0]
        var i = 0
        while i <= hay.count - needle.count {
            if hay[i] == first && Array(hay[i..<i + needle.count]) == needle { return i }
            i += 1
        }
        return nil
    }

    private static var cache: [String: FirmwareFile?] = [:]

    /// Firmware shipped with the app for "c3" or "s3".
    static func bundled(_ board: String) -> FirmwareFile? {
        if let c = cache[board] { return c }
        let f = loadBundled(board)
        cache[board] = f
        return f
    }

    private static func loadBundled(_ board: String) -> FirmwareFile? {
        guard !board.isEmpty, let url = Bundle.main.url(forResource: "dc192-bridge-\(board)", withExtension: "bin"),
              let d = try? Data(contentsOf: url) else { return nil }
        return try? parse([UInt8](d), source: "in der App enthalten")
    }

    static func boardName(_ key: String) -> String { key == "c3" ? "ESP32-C3" : key == "s3" ? "ESP32-S3" : key }

    /// Compares "3.2.0"-style versions numerically.
    static func compare(_ a: String, _ b: String) -> Int {
        let x = a.split(separator: ".").map { Int($0) ?? 0 }, y = b.split(separator: ".").map { Int($0) ?? 0 }
        for k in 0..<max(x.count, y.count) {
            let p = k < x.count ? x[k] : 0, q = k < y.count ? y[k] : 0
            if p != q { return p < q ? -1 : 1 }
        }
        return 0
    }
}

/// Fast uppercase hex for the line protocol.
enum Hex {
    private static let digits = Array("0123456789ABCDEF".utf8)
    static func encode(_ b: ArraySlice<UInt8>) -> String {
        var out = [UInt8]()
        out.reserveCapacity(b.count * 2)
        for v in b { out.append(digits[Int(v >> 4)]); out.append(digits[Int(v & 15)]) }
        return String(decoding: out, as: UTF8.self)
    }
}

/// Reports how much of an upload has been sent.
private final class UploadProgress: NSObject, URLSessionTaskDelegate {
    let report: (Double) -> Void
    init(_ report: @escaping (Double) -> Void) { self.report = report }
    func urlSession(_ session: URLSession, task: URLSessionTask, didSendBodyData bytesSent: Int64, totalBytesSent: Int64, totalBytesExpectedToSend: Int64) {
        if totalBytesExpectedToSend > 0 { report(0.98 * Double(totalBytesSent) / Double(totalBytesExpectedToSend)) }
    }
}

extension BridgeTransport {
    /// Waits for the console dump (user holds SCENE 7+8 in "rEAd" mode) and returns the image.
    func receiveFromConsole(progress: @escaping (String, Double) -> Void) async throws -> [UInt8] {
        var last = -1
        while true {
            try Task.checkCancellation()
            let st = try await status()
            if st.rx_complete {
                progress("Übertrage Abbild …", 1)
                return try await getImage()
            }
            if st.rx_packets != last {
                last = st.rx_packets
                progress(st.rx_packets == 0 ? "Warte auf Daten vom Pult …" : "Empfange … \(st.rx_packets)/512", Double(st.rx_packets) / 512)
            }
            try await Task.sleep(nanoseconds: 400_000_000)
        }
    }

    func sendToConsole(_ bytes: [UInt8], progress: @escaping (String, Double) -> Void) async throws {
        progress("Lade Abbild in die Bridge …", 0)
        try await putImage(bytes)
        try await startSend(gapMs: nil)
        do {
            while true {
                try await Task.sleep(nanoseconds: 500_000_000)
                let st = try await status()
                progress("Sende an Pult … \(st.tx_pos)/\(st.tx_total)", st.tx_total == 0 ? 0 : Double(st.tx_pos) / Double(st.tx_total))
                if st.tx_state == 2 { return }
                if st.tx_state == 3 { throw BridgeError.aborted }
            }
        } catch is CancellationError {
            try? await abort()
            throw CancellationError()
        }
    }
}

/// HTTP client for the bridge (WLAN).
struct BridgeClient: BridgeTransport {
    var host: String

    private var base: URL {
        var h = host.trimmingCharacters(in: .whitespaces)
        if !h.hasPrefix("http") { h = "http://" + h }
        return URL(string: h.hasSuffix("/") ? h : h + "/") ?? URL(string: "http://dc192.local/")!
    }

    private static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.timeoutIntervalForRequest = 15
        c.waitsForConnectivity = false
        return URLSession(configuration: c)
    }()

    private func request(_ path: String, method: String = "GET", body: Data? = nil, contentType: String? = nil, allowError: Bool = false) async throws -> Data {
        guard let url = URL(string: base.absoluteString + path) else { throw BridgeError.http("Ungültige Adresse") }
        var r = URLRequest(url: url)
        r.httpMethod = method
        r.httpBody = body
        if let ct = contentType { r.setValue(ct, forHTTPHeaderField: "Content-Type") }
        let pair: (Data, URLResponse)
        do { pair = try await BridgeClient.session.data(for: r) }
        catch let e as URLError { throw BridgeError.http(explain(e)) }
        let (data, resp) = pair
        if !allowError, let h = resp as? HTTPURLResponse, !(200..<300).contains(h.statusCode) {
            if h.statusCode == 404 && path.hasPrefix("api/config") { throw BridgeError.oldFirmware }
            throw BridgeError.http(String(data: data, encoding: .utf8) ?? "HTTP \(h.statusCode)")
        }
        return data
    }

    private static func form(_ values: [(String, String)]) -> Data {
        var c = URLComponents()
        c.queryItems = values.map { URLQueryItem(name: $0.0, value: $0.1) }
        // URLComponents leaves '+' alone, but form decoding treats it as a space.
        return Data((c.percentEncodedQuery ?? "").replacingOccurrences(of: "+", with: "%2B").utf8)
    }

    func status() async throws -> BridgeStatus {
        try JSONDecoder().decode(BridgeStatus.self, from: try await request("api/status"))
    }

    func resetReceive() async throws { _ = try await request("api/receive", method: "POST") }

    func getImage() async throws -> [UInt8] {
        let d = try await request("api/image")
        guard d.count == Dc192Image.size else { throw BridgeError.badImage(d.count) }
        return [UInt8](d)
    }

    func putImage(_ bytes: [UInt8]) async throws {
        _ = try await request("api/image", method: "PUT", body: Data(bytes), contentType: "application/octet-stream")
    }

    func startSend(gapMs: Int?) async throws {
        _ = try await request(gapMs.map { "api/send?gap=\($0)" } ?? "api/send", method: "POST")
    }

    func abort() async throws { _ = try await request("api/abort", method: "POST") }

    func keepLive() async -> LiveInfo {
        guard let h = base.host else { return LiveInfo() }
        if (try? await LiveLink.link(host: h).keepAlive()) ?? false {
            return LiveInfo(active: true, text: "Live-Modus aktiv: kurze Verzögerung, Bluetooth der Bridge pausiert.", next: 5)
        }
        return LiveInfo(text: "Live-Modus nicht aktiv (braucht Bridge-Firmware 3.4 und keine verbundene Bluetooth-App).")
    }

    func endLive() async { await LiveLink.close() }

    func midi(_ bytes: [UInt8]) async throws {
        if bytes.count <= 64, let h = base.host {
            let l = await LiveLink.link(host: h)
            if await l.available { return try await l.send(bytes) }
        }
        let hex = bytes.map { String(format: "%02X", $0) }.joined()
        _ = try await request("api/midi", method: "POST", body: Data(hex.utf8), contentType: "text/plain")
    }

    func getConfig() async throws -> BridgeConfig {
        try JSONDecoder().decode(BridgeConfig.self, from: try await request("api/config"))
    }

    private struct SetResult: Decodable { var ok: Bool; var errors: [String] }

    func setConfig(_ values: [(String, String)]) async throws {
        let d = try await request("api/config", method: "POST", body: BridgeClient.form(values),
                                  contentType: "application/x-www-form-urlencoded", allowError: true)
        guard let r = try? JSONDecoder().decode(SetResult.self, from: d) else {
            throw BridgeError.http(String(data: d, encoding: .utf8) ?? "unerwartete Antwort")
        }
        if !r.ok { throw BridgeError.rejected(r.errors) }
    }

    func restart() async throws {
        do { _ = try await request("api/restart", method: "POST") }
        catch { /* the bridge may restart before answering */ }
    }

    func log() async throws -> String {
        do { return String(decoding: try await request("api/log"), as: UTF8.self) }
        catch BridgeError.http(let m) where m.contains("not found") { throw BridgeError.http("Die Firmware der Bridge hat noch kein Protokoll (Version 3.2 nötig).") }
    }

    func scanWifi() async throws -> [WifiNetwork] {
        let d: Data
        do { d = try await request("api/scan") }
        catch BridgeError.http(let m) where m.contains("not found") { throw BridgeError.http("Die Firmware der Bridge kann noch keine Netze suchen (Version 3.2 nötig).") }
        return try JSONDecoder().decode([WifiNetwork].self, from: d)
    }

    private static let uploadSession: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.timeoutIntervalForRequest = 240
        c.waitsForConnectivity = false
        return URLSession(configuration: c)
    }()

    func updateFirmware(_ data: [UInt8], progress: @escaping (Double) -> Void) async throws {
        guard let url = URL(string: base.absoluteString + "api/update") else { throw BridgeError.http("Ungültige Adresse") }
        var r = URLRequest(url: url)
        r.httpMethod = "POST"
        r.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        let pair: (Data, URLResponse)
        do { pair = try await BridgeClient.uploadSession.upload(for: r, from: Data(data), delegate: UploadProgress(progress)) }
        catch let e as URLError { throw BridgeError.http(explain(e)) }
        let (body, resp) = pair
        if let h = resp as? HTTPURLResponse, !(200..<300).contains(h.statusCode) {
            if h.statusCode == 404 { throw BridgeError.http(FirmwareFile.tooOld) }
            throw BridgeError.http(String(data: body, encoding: .utf8) ?? "HTTP \(h.statusCode)")
        }
        progress(1)
    }

    /// Network errors as a hint what to check.
    private func explain(_ e: URLError) -> String {
        let h = base.host ?? host
        switch e.code {
        case .cannotFindHost, .dnsLookupFailed:
            return h.hasSuffix(".local")
                ? "„\(h)“ wurde im Netz nicht gefunden. Ist das iPad im selben WLAN wie die Bridge, und ist die Bridge mit dem Heimnetz verbunden (Status per Bluetooth prüfen)? Hat die App Zugriff aufs lokale Netzwerk (Einstellungen → Datenschutz → Lokales Netzwerk)?"
                : "„\(h)“ wurde nicht gefunden – Adresse prüfen."
        case .cannotConnectToHost: return "\(h) lehnt die Verbindung ab – das ist vermutlich nicht die Bridge."
        case .timedOut: return "Die Bridge unter \(h) antwortet nicht. Ist sie eingeschaltet und im selben Netz? Im eigenen Netz der Bridge lautet die Adresse 192.168.4.1."
        case .notConnectedToInternet, .networkConnectionLost: return "Das iPad ist mit keinem WLAN verbunden oder die Verbindung ist abgerissen."
        default: return "WLAN-Verbindung zur Bridge fehlgeschlagen: \(e.localizedDescription)"
        }
    }
}

/// Finds bridges via Bonjour (_dc192._tcp).
final class BridgeBrowser: ObservableObject {
    @Published var found: [String] = []
    private var browser: NWBrowser?

    func start() {
        stop()
        let b = NWBrowser(for: .bonjour(type: "_dc192._tcp", domain: nil), using: .tcp)
        b.browseResultsChangedHandler = { [weak self] results, _ in
            let names = results.compactMap { r -> String? in
                if case let .service(name, _, _, _) = r.endpoint { return name + ".local" }
                return nil
            }
            DispatchQueue.main.async { self?.found = Array(Set(names)).sorted() }
        }
        b.start(queue: .main)
        browser = b
    }

    func stop() { browser?.cancel(); browser = nil }
}
