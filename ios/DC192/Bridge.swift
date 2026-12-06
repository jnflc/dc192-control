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
}

enum BridgeError: LocalizedError {
    case http(String)
    case badImage(Int)
    case aborted

    var errorDescription: String? {
        switch self {
        case .http(let s): return "Bridge: \(s)"
        case .badImage(let n): return "Falsche Abbildgröße (\(n) Byte)"
        case .aborted: return "Senden abgebrochen"
        }
    }
}

/// HTTP client for the ESP32-S3 bridge (firmware v2).
struct BridgeClient {
    var host: String

    private var base: URL {
        var h = host.trimmingCharacters(in: .whitespaces)
        if !h.hasPrefix("http") { h = "http://" + h }
        return URL(string: h.hasSuffix("/") ? h : h + "/")!
    }

    private static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.timeoutIntervalForRequest = 15
        c.waitsForConnectivity = false
        return URLSession(configuration: c)
    }()

    private func request(_ path: String, method: String = "GET", body: Data? = nil, contentType: String? = nil) async throws -> Data {
        guard let url = URL(string: base.absoluteString + path) else { throw BridgeError.http("Ungültige Adresse") }
        var r = URLRequest(url: url)
        r.httpMethod = method
        r.httpBody = body
        if let ct = contentType { r.setValue(ct, forHTTPHeaderField: "Content-Type") }
        let (data, resp) = try await BridgeClient.session.data(for: r)
        if let h = resp as? HTTPURLResponse, !(200..<300).contains(h.statusCode) {
            throw BridgeError.http(String(data: data, encoding: .utf8) ?? "HTTP \(h.statusCode)")
        }
        return data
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

    func startSend(gapMs: Int = 50) async throws { _ = try await request("api/send?gap=\(gapMs)", method: "POST") }
    func abort() async throws { _ = try await request("api/abort", method: "POST") }

    func midi(_ bytes: [UInt8]) async throws {
        let hex = bytes.map { String(format: "%02X", $0) }.joined()
        _ = try await request("api/midi", method: "POST", body: Data(hex.utf8), contentType: "text/plain")
    }

    func setWifi(ssid: String, password: String) async throws {
        var c = URLComponents()
        c.queryItems = [URLQueryItem(name: "ssid", value: ssid), URLQueryItem(name: "pass", value: password)]
        let body = Data((c.percentEncodedQuery ?? "").utf8)
        do { _ = try await request("api/wifi", method: "POST", body: body, contentType: "application/x-www-form-urlencoded") }
        catch { /* the bridge restarts right after answering */ }
    }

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
        try await startSend()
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
