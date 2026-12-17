import Foundation
import Network
import SwiftUI

/// MCP server of the iPad app: an AI program on a computer in the same WLAN can edit scenes here.
/// It runs only while the app is open and needs a secret key. Same protocol as windows/Dc192Control/Core/McpServer.cs:
/// plain HTTP, JSON answers, the stateless revision 2026-07-28 and the older ones that begin with "initialize".
@MainActor
final class McpAccess: ObservableObject, McpHost {
    static let port: UInt16 = 19210
    private static let bridgeImageLoaded = "Abbild aus der Bridge geladen"
    private static let modern = "2026-07-28"
    private static let legacy = ["2025-11-25", "2025-06-18", "2025-03-26"]
    private static let metaVersion = "io.modelcontextprotocol/protocolVersion"
    private static let metaCaps = "io.modelcontextprotocol/clientCapabilities"

    struct Change { let what: String; let image: Dc192Image; let devices: [Device]; let imageAfter: Dc192Image; let devicesAfter: [Device]; let liveChannel: Int }

    @Published var enabled: Bool { didSet { UserDefaults.standard.set(enabled, forKey: "mcpEnabled"); update() } }
    @Published var live: Bool { didSet { UserDefaults.standard.set(live, forKey: "mcpLive") } }
    @Published private(set) var token: String
    @Published private(set) var running = false
    @Published private(set) var problem: String?
    @Published private(set) var log: [String] = []
    @Published private(set) var changes: [Change] = []

    private weak var state: AppState?
    private weak var midi: MidiManager?
    private var listener: NWListener?
    private var active = false

    init() {
        let d = UserDefaults.standard
        // only settable from a simulator start, used by the automatic test
        let test = ProcessInfo.processInfo.environment["DC192_MCP_TOKEN"]
        token = test ?? d.string(forKey: "mcpToken") ?? ""
        enabled = test != nil || d.bool(forKey: "mcpEnabled")
        live = d.bool(forKey: "mcpLive")
        if token.isEmpty { newToken() }
    }

    func attach(_ state: AppState, _ midi: MidiManager) { self.state = state; self.midi = midi }

    /// iOS stops network servers in the background, so the server follows the app.
    func setActive(_ on: Bool) { active = on; update() }

    func newToken() {
        token = (0..<24).map { _ in String(format: "%02x", UInt8.random(in: 0...255)) }.joined()
        UserDefaults.standard.set(token, forKey: "mcpToken")
    }

    var url: String { "http://\(McpAccess.wifiAddress ?? "IP-ADRESSE"):\(McpAccess.port)/mcp" }

    static var wifiAddress: String? {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return nil }
        defer { freeifaddrs(list) }
        var p = list
        while let i = p {
            defer { p = i.pointee.ifa_next }
            guard let a = i.pointee.ifa_addr, a.pointee.sa_family == UInt8(AF_INET), String(cString: i.pointee.ifa_name) == "en0" else { continue }
            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            if getnameinfo(a, socklen_t(a.pointee.sa_len), &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0 { return String(cString: host) }
        }
        return nil
    }

    // MARK: server

    private func update() {
        let want = enabled && active
        UIApplication.shared.isIdleTimerDisabled = want
        if !want { listener?.cancel(); listener = nil; running = false; return }
        guard listener == nil else { return }
        do {
            let params = NWParameters.tcp
            params.allowLocalEndpointReuse = true
            let l = try NWListener(using: params, on: NWEndpoint.Port(rawValue: McpAccess.port)!)
            l.stateUpdateHandler = { [weak self, weak l] s in
                MainActor.assumeIsolated {
                    guard let self, let l, self.listener === l else { return }
                    switch s {
                    case .ready: self.running = true; self.problem = nil
                    case .failed(let e): self.running = false; self.problem = e.localizedDescription; l.cancel(); self.listener = nil
                    default: break
                    }
                }
            }
            l.newConnectionHandler = { [weak self] c in
                MainActor.assumeIsolated {
                    guard let self else { c.cancel(); return }
                    c.start(queue: .main)
                    self.receive(c, Data())
                }
            }
            l.start(queue: .main)
            listener = l
        } catch { problem = error.localizedDescription }
    }

    private func receive(_ c: NWConnection, _ data: Data) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] chunk, _, done, error in
            MainActor.assumeIsolated {
                guard let self else { c.cancel(); return }
                var data = data
                if let chunk { data.append(chunk) }
                if let end = data.range(of: Data("\r\n\r\n".utf8)) {
                    let lines = String(decoding: data[..<end.lowerBound], as: UTF8.self).components(separatedBy: "\r\n")
                    var headers: [String: String] = [:]
                    for l in lines.dropFirst() {
                        guard let i = l.firstIndex(of: ":") else { continue }
                        headers[l[..<i].lowercased()] = l[l.index(after: i)...].trimmingCharacters(in: .whitespaces)
                    }
                    let first = lines[0].split(separator: " ").map(String.init)
                    let length = Int(headers["content-length"] ?? "")
                    if first.count < 3 { self.respond(c, 400, nil); return }
                    if let refuse = self.refusal(method: first[0], path: first[1], headers: headers, length: length) { self.respond(c, refuse, nil); return }
                    let body = data[end.upperBound...]
                    if body.count >= length ?? 0 {
                        let request = Data(body.prefix(length ?? 0))
                        Task { @MainActor in
                            let (status, answer) = await self.handle(request, headers)
                            self.respond(c, status, answer)
                        }
                        return
                    }
                } else if data.count > 32768 { self.respond(c, 431, nil); return }
                if done || error != nil { c.cancel() } else { self.receive(c, data) }
            }
        }
    }

    /// Everything that is decided before the body is read.
    private func refusal(method: String, path: String, headers: [String: String], length: Int?) -> Int? {
        // Web pages must not reach the server.
        if let o = headers["origin"], !["localhost", "127.0.0.1"].contains(URL(string: o)?.host() ?? "") { return 403 }
        if path != "/mcp" { return 404 }
        let sent = Array((headers["authorization"] ?? "").utf8), want = Array("Bearer \(token)".utf8)
        if sent.count != want.count || zip(sent, want).reduce(UInt8(0), { $0 | ($1.0 ^ $1.1) }) != 0 { return 401 }
        if method != "POST" { return 405 }
        guard let length, length >= 0 else { return 411 }
        return length > 4_000_000 ? 413 : nil
    }

    private func respond(_ c: NWConnection, _ status: Int, _ body: Any?) {
        let json = body.flatMap { try? JSONSerialization.data(withJSONObject: $0, options: [.withoutEscapingSlashes]) } ?? Data()
        var head = "HTTP/1.1 \(status) \(HTTPURLResponse.localizedString(forStatusCode: status))\r\nContent-Length: \(json.count)\r\nConnection: close\r\n"
        if body != nil { head += "Content-Type: application/json\r\n" }
        if status == 401 { head += "WWW-Authenticate: Bearer\r\n" }
        if status == 405 { head += "Allow: POST\r\n" }
        c.send(content: Data((head + "\r\n").utf8) + json, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
    }

    // MARK: protocol

    private typealias Json = McpTools.Json

    private func fail(_ id: Any?, _ code: Int, _ message: String, _ data: Json? = nil) -> Json {
        var e: Json = ["code": code, "message": message]
        if let data { e["data"] = data }
        return ["jsonrpc": "2.0", "id": id ?? NSNull(), "error": e]
    }

    private func handle(_ body: Data, _ headers: [String: String]) async -> (Int, Any?) {
        guard let n = try? JSONSerialization.jsonObject(with: body) else { return (400, fail(nil, -32700, "Parse error")) }
        if let o = n as? Json { return await one(o, headers) }
        guard let batch = n as? [Json], !batch.isEmpty else { return (400, fail(nil, -32600, "Invalid request")) }
        var out: [Any] = []   // only revision 2025-03-26 has batches
        for m in batch { if let r = await one(m, nil).1 { out.append(r) } }
        return out.isEmpty ? (202, nil) : (200, out)
    }

    private static func decodeHeader(_ v: String?) -> String? {
        guard let v, v.hasPrefix("=?base64?"), v.hasSuffix("?="), v.count >= 11 else { return v }
        return Data(base64Encoded: String(v.dropFirst(9).dropLast(2))).map { String(decoding: $0, as: UTF8.self) }
    }

    private func one(_ m: Json, _ headers: [String: String]?) async -> (Int, Any?) {
        let id = m["id"]
        guard let method = m["method"] as? String else {
            return m["result"] != nil || m["error"] != nil ? (202, nil) : (400, fail(id, -32600, "Invalid request"))
        }
        guard let id, !(id is NSNull) else { return (202, nil) }   // notifications: none of them needs an action here
        let p = m["params"] as? Json ?? [:]
        let meta = p["_meta"] as? Json ?? [:]
        let hv = headers?["mcp-protocol-version"]
        let name = p["name"] as? String
        let modern = meta[McpAccess.metaVersion] != nil || hv == McpAccess.modern || method == "server/discover"
        if modern {
            guard let ver = meta[McpAccess.metaVersion] as? String, meta[McpAccess.metaCaps] is Json else {
                return (400, fail(id, -32602, "_meta needs \(McpAccess.metaVersion) and \(McpAccess.metaCaps)"))
            }
            if let headers {
                let wrong = hv != ver ? "MCP-Protocol-Version" : headers["mcp-method"] != method ? "Mcp-Method"
                    : method == "tools/call" && McpAccess.decodeHeader(headers["mcp-name"]) != name ? "Mcp-Name" : nil
                if let wrong { return (400, fail(id, -32020, "Header mismatch: \(wrong) is missing or differs from the body")) }
            }
            if ver != McpAccess.modern { return (400, fail(id, -32022, "Unsupported protocol version", ["supported": [McpAccess.modern], "requested": ver])) }
        } else if let hv, method != "initialize", !McpAccess.legacy.contains(hv) {
            return (400, fail(id, -32000, "Unsupported protocol version \(hv)"))
        }

        let info: Json = ["name": "dc192-control-ipad", "title": "DC-192 Control (iPad)",
                          "version": Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "?"]
        func result(_ r: Json, cacheable: Bool = false) -> (Int, Any?) {
            var r = r
            if modern {
                r["resultType"] = "complete"
                if cacheable { r["ttlMs"] = 60_000; r["cacheScope"] = "private" }
                r["_meta"] = ["io.modelcontextprotocol/serverInfo": info]
            }
            return (200, ["jsonrpc": "2.0", "id": id, "result": r] as Json)
        }
        let caps: Json = ["tools": Json()]
        let instructions = McpTools.definitions["instructions"] ?? ""
        switch method {
        case "server/discover":
            return result(["supportedVersions": [McpAccess.modern], "capabilities": caps, "instructions": instructions], cacheable: true)
        case "initialize" where !modern:
            let want = p["protocolVersion"] as? String ?? ""
            return result(["protocolVersion": McpAccess.legacy.contains(want) ? want : McpAccess.legacy[0], "capabilities": caps, "serverInfo": info, "instructions": instructions])
        case "ping" where !modern: return result([:])
        case "tools/list": return result(["tools": McpTools.definitions["tools"] ?? []], cacheable: true)
        case "tools/call":
            guard let name, p["arguments"] == nil || p["arguments"] is Json else { return (400, fail(id, -32602, "name or arguments are invalid")) }
            var text: String, failed = false
            do {
                guard let r = try await McpTools.call(name, p["arguments"] as? Json ?? [:], self) else {
                    return (modern ? 400 : 200, fail(id, -32602, "Unknown tool: \(name)"))
                }
                text = String(decoding: try JSONSerialization.data(withJSONObject: r, options: [.sortedKeys, .withoutEscapingSlashes]), as: UTF8.self)
            } catch { text = error.localizedDescription; failed = true }
            return result(["content": [["type": "text", "text": text]], "isError": failed])
        default: return (modern ? 404 : 200, fail(id, -32601, "Method not found: \(method)"))
        }
    }

    // MARK: McpHost

    private func note(_ text: String) {
        log.insert("\(Date().formatted(date: .omitted, time: .standard))  \(text)", at: 0)
        if log.count > 100 { log.removeLast() }
        state?.log("KI: \(text)")
    }

    /// The app's state, unless a transfer is running.
    private func idle() throws -> AppState {
        guard let state else { throw McpToolError("The app is not ready yet") }
        if state.transferRunning || state.firmwareUpdating { throw McpToolError("The app is transferring data right now. Try again when that is finished") }
        return state
    }

    var toolImage: Dc192Image { state?.image ?? Dc192Image() }
    var toolDevices: [Device] { state?.devices ?? [] }
    var bridgeText: String { state?.status == nil ? "not connected" : "connected (\(state?.mode.rawValue ?? ""))" }
    var liveAllowed: Bool { live }

    func commit(_ what: String, image: Dc192Image?, devices: [Device]?) throws {
        let s = try idle()
        let before = (s.image, s.devices)
        s.newUndoStep()
        if let image { s.image = image }
        if let devices { s.devices = devices }
        changes.append(Change(what: what, image: before.0, devices: before.1, imageAfter: s.image, devicesAfter: s.devices, liveChannel: UserDefaults.standard.integer(forKey: "midiChannel")))
        if changes.count > 50 { changes.removeFirst() }
        note(what)
        s.notice = Notice(text: "KI: \(what).", canUndo: true)
    }

    /// The user has edited something since the last change of the AI.
    var editedSince: Bool {
        guard let c = changes.last, let state else { return false }
        return state.image != c.imageAfter || state.devices != c.devicesAfter
    }

    @discardableResult func undo(force: Bool) throws -> String {
        let s = try idle()
        guard let c = changes.last else { throw McpToolError("There is no change to undo") }
        if !force && editedSince {
            throw McpToolError("The user has edited something since the last AI change; undoing would discard that as well. Ask the user, then use force")
        }
        changes.removeLast()
        s.newUndoStep()
        s.image = c.image
        if c.what == McpAccess.bridgeImageLoaded { UserDefaults.standard.set(max(c.liveChannel, 1), forKey: "midiChannel") }
        if s.devices != c.devices { s.devices = c.devices }
        note("Zurückgenommen: \(c.what)")
        return c.what
    }

    func loadFromBridge() async throws -> String {
        let b = try idle().bridge
        guard try await b.status().image_valid else { throw McpToolError("The bridge has no stored image yet. The user has to read the console first") }
        guard let img = Dc192Image(bytes: try await b.getImage()), img.looksValid else { throw McpToolError("The image in the bridge is incomplete") }
        try commit(McpAccess.bridgeImageLoaded, image: img, devices: nil)
        UserDefaults.standard.set(img.midiChannel, forKey: "midiChannel")
        return "Loaded: \(img.recordedSceneCount) recorded scenes, MIDI channel \(img.midiChannel)"
    }

    func askToSend() throws {
        let s = try idle()
        if s.status == nil { throw McpToolError("No bridge is connected") }
        note("Senden angefragt")
        s.confirmSend = true
    }

    func play(note n: Int) throws {
        let s = try idle()
        let dest = UserDefaults.standard.string(forKey: "midiDest") ?? ""
        guard let midi else { throw McpToolError("The app is not ready yet") }
        let endpoint = midi.destinations.first { $0.name == dest }
        if endpoint == nil && s.status == nil { throw McpToolError("No bridge is connected") }
        let channel = UserDefaults.standard.integer(forKey: "midiChannel")
        note("Live: \(Dc192Midi.describe(n))")
        s.sendNote(n, channel: max(channel, 1), midi: midi, destination: endpoint)
    }
}

// MARK: - Page

struct McpView: View {
    @EnvironmentObject var access: McpAccess
    @State private var confirmUndo = false
    @State private var confirmToken = false

    var body: some View {
        Form {
            Section {
                Toggle("Zugriff für KI-Programme", isOn: $access.enabled)
                if access.enabled {
                    Toggle("Live-Steuerung erlauben", isOn: $access.live)
                    if let p = access.problem { Text("Nicht gestartet: \(p)").foregroundStyle(.red) }
                }
            } footer: {
                Text("Ein KI-Programm auf einem Computer im selben WLAN kann hier Szenen, Chases und Geräte lesen und bearbeiten, wenn es MCP über HTTP unterstützt. Geändert wird nur der Stand in dieser App. An das Pult geht erst etwas, wenn du das Senden hier bestätigst. Mit „Live-Steuerung“ darf die KI außerdem Szenen und Chases am Pult abspielen.")
            }
            if access.enabled {
                Section {
                    LabeledContent("Adresse") { Text(access.url).textSelection(.enabled) }
                    Button("Adresse kopieren", systemImage: "doc.on.doc") { UIPasteboard.general.string = access.url }
                    Button("Schlüssel kopieren", systemImage: "key") { UIPasteboard.general.string = access.token }
                    Button("Befehl für Claude Code kopieren", systemImage: "terminal") {
                        UIPasteboard.general.string = "claude mcp add --scope user --transport http dc192-ipad \(access.url) --header \"Authorization: Bearer \(access.token)\""
                    }
                    Button("Neuen Schlüssel erzeugen", role: .destructive) { confirmToken = true }
                } header: {
                    Text("KI-Programm verbinden")
                } footer: {
                    Text("Der Schlüssel gehört in den Header „Authorization: Bearer …“. Die App muss dabei offen im Vordergrund sein; das iPad sperrt sich so lange nicht. Die Verbindung ist nicht verschlüsselt, nutze sie deshalb nur in deinem eigenen WLAN.")
                }
                Section("Änderungen durch die KI") {
                    Button(access.changes.last.map { "Zurücknehmen: \($0.what)" } ?? "Keine KI-Änderung zum Zurücknehmen", systemImage: "arrow.uturn.backward") {
                        if access.editedSince { confirmUndo = true } else { _ = try? access.undo(force: false) }
                    }
                    .disabled(access.changes.isEmpty)
                    ForEach(Array(access.log.enumerated()), id: \.offset) { Text($0.element).font(.footnote) }
                }
            }
        }
        .navigationTitle("KI-Zugriff")
        .alert("KI-Änderung zurücknehmen?", isPresented: $confirmUndo) {
            Button("Zurücknehmen", role: .destructive) { _ = try? access.undo(force: true) }
            Button("Abbrechen", role: .cancel) { }
        } message: { Text("Seit der letzten KI-Änderung wurde noch etwas bearbeitet. Das geht dabei auch verloren.") }
        .alert("Neuen Schlüssel erzeugen?", isPresented: $confirmToken) {
            Button("Erzeugen", role: .destructive) { access.newToken() }
            Button("Abbrechen", role: .cancel) { }
        } message: { Text("Verbundene Programme brauchen danach den neuen Schlüssel.") }
    }
}
