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
    func getConfig() async throws -> BridgeConfig
    /// Stores settings; throws `.rejected` with the bridge's messages.
    func setConfig(_ values: [(String, String)]) async throws
    func restart() async throws
    /// Event log of the bridge (firmware 3.2+).
    func log() async throws -> String
    /// WLAN networks the bridge can see (firmware 3.2+).
    func scanWifi() async throws -> [WifiNetwork]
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

    func midi(_ bytes: [UInt8]) async throws {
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
