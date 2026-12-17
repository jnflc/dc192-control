import Foundation
import SwiftUI

enum ConnMode: String, CaseIterable, Identifiable {
    case ble = "Bluetooth", wifi = "WLAN"
    var id: String { rawValue }
}

@MainActor
final class AppState: ObservableObject {
    @Published var mode: ConnMode { didSet { UserDefaults.standard.set(mode.rawValue, forKey: "mode"); status = nil; statusError = nil } }
    /// Last Bluetooth bridge (CoreBluetooth peripheral identifier).
    @Published var bleDevice: String? { didSet { UserDefaults.standard.set(bleDevice, forKey: "bleDevice") } }
    let ble = BleBridge()
    /// The user pressed "Trennen": no automatic reconnect until they connect again.
    @Published var userDisconnected = false
    @Published var reconnecting = false
    private var reconnectTask: Task<Void, Never>?
    private var watchTask: Task<Void, Never>?
    @Published var image: Dc192Image { didSet { scheduleSave(); record(oldValue, devices) } }
    @Published var bank = 0
    @Published var scene = 0
    /// Copied scenes in order; nil stands for an empty one.
    @Published var clipboard: [[UInt8]?] = []
    @Published var notice: Notice?
    @Published var host: String { didSet { UserDefaults.standard.set(host, forKey: "host") } }
    @Published var status: BridgeStatus?
    @Published var statusError: String?
    @Published var message: String? { didSet { if let m = message { log(m) } } }
    /// App-side event log for the diagnostics view.
    @Published private(set) var appLog: [String] = []

    func log(_ text: String) {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss"
        appLog.append("\(f.string(from: Date())) \(text.replacingOccurrences(of: "\n", with: " | "))")
        if appLog.count > 300 { appLog.removeFirst(appLog.count - 300) }
    }
    /// Devices (name, DMX start address, channel layout), stored in the app only.
    @Published var devices: [Device] { didSet { Device.save(devices); record(image, oldValue) } }

    var colorDevices: [Device] { devices.filter { FixtureProfile.hasColor($0.roles) } }

    func applyColor(_ devs: [Device], r: UInt8, g: UInt8, b: UInt8) {
        var s = image.scene(sceneIndex)
        for d in devs { FixtureProfile.apply(&s, base: d.base, roles: d.roles, r: r, g: g, b: b) }
        image.setScene(sceneIndex, s)
    }

    /// The same colour in several scenes at once.
    func applyColor(_ devs: [Device], scenes: [Int], r: UInt8, g: UInt8, b: UInt8) {
        var img = image
        for i in scenes {
            var s = img.scene(i)
            for d in devs { FixtureProfile.apply(&s, base: d.base, roles: d.roles, r: r, g: g, b: b) }
            img.setScene(i, s)
        }
        image = img
    }

    func applyColor(_ d: Device, segment: [Int], r: UInt8, g: UInt8, b: UInt8) {
        var s = image.scene(sceneIndex)
        FixtureProfile.apply(&s, base: d.base, roles: d.roles, segments: [segment], r: r, g: g, b: b)
        image.setScene(sceneIndex, s)
    }

    func setAll(_ devs: [Device], on: Bool) {
        var s = image.scene(sceneIndex)
        for d in devs { d.setAll(&s, on: on) }
        image.setScene(sceneIndex, s)
    }

    /// Scene cards: single devices, and one entry per group (in address order of its first member).
    var sceneUnits: [(id: String, name: String?, devices: [Device])] {
        var out: [(id: String, name: String?, devices: [Device])] = []
        var done = Set<String>()
        for d in devices.sorted(by: { $0.address < $1.address }) {
            guard let g = d.group else { out.append((d.id.uuidString, nil, [d])); continue }
            guard done.insert(g.lowercased()).inserted else { continue }
            let m = devices.filter { $0.group?.lowercased() == g.lowercased() }.sorted { $0.address < $1.address }
            out.append(m.count == 1 ? (d.id.uuidString, nil, m) : ("group:" + g.lowercased(), g, m))
        }
        return out
    }

    func setAll(_ d: Device, on: Bool) {
        var s = image.scene(sceneIndex)
        d.setAll(&s, on: on)
        image.setScene(sceneIndex, s)
    }

    /// Device that was edited last; a new device starts with its layout.
    var lastDeviceID: UUID?

    func newDevice() -> Device {
        Device.new(in: devices, like: devices.first { $0.id == lastDeviceID } ?? devices.last)
    }

    /// DMX channels (0-based) that belong to no device.
    var freeChannels: [Int] {
        let used = Set(devices.flatMap { $0.base..<($0.base + $0.channels) })
        return (0..<Dc192Image.channels).filter { !used.contains($0) }
    }

    // MARK: undo

    /// State before an edit, with the scene that was open.
    private struct Step { let image: Dc192Image, devices: [Device], bank: Int, scene: Int }
    @Published private var undoSteps: [Step] = []
    @Published private var redoSteps: [Step] = []
    private var lastEdit = Date.distantPast
    private var restoring = false
    var canUndo: Bool { !undoSteps.isEmpty }
    var canRedo: Bool { !redoSteps.isEmpty }

    /// The next edit becomes a step of its own, however quickly it follows the last one.
    func newUndoStep() { lastEdit = .distantPast }

    /// Edits in quick succession (dragging a slider) are one step.
    private func record(_ image: Dc192Image, _ devices: [Device]) {
        if restoring || (image == self.image && devices == self.devices) { return }
        defer { lastEdit = Date() }
        if Date().timeIntervalSince(lastEdit) < 1 { return }
        undoSteps.append(Step(image: image, devices: devices, bank: bank, scene: scene))
        if undoSteps.count > 50 { undoSteps.removeFirst() }
        if !redoSteps.isEmpty { redoSteps = [] }
    }

    func undo() { restore(from: \.undoSteps, to: \.redoSteps) }
    func redo() { restore(from: \.redoSteps, to: \.undoSteps) }

    private func restore(from: ReferenceWritableKeyPath<AppState, [Step]>, to: ReferenceWritableKeyPath<AppState, [Step]>) {
        guard !transferRunning, let step = self[keyPath: from].popLast() else { return }
        self[keyPath: to].append(Step(image: image, devices: devices, bank: step.bank, scene: step.scene))
        restoring = true
        if image != step.image { image = step.image }
        if devices != step.devices { devices = step.devices }
        restoring = false
        bank = step.bank
        scene = step.scene
        newUndoStep()
        notice = nil
    }

    func show(scene index: Int) {
        bank = index / Dc192Image.scenesPerBank
        scene = index % Dc192Image.scenesPerBank
    }

    // console menu (shown on every page, dialogs live in ContentView)
    @Published var importingFile = false
    @Published var exportingFile = false
    @Published var confirmSend = false
    @Published var confirmLoadBridge = false
    @Published var confirmRead = false
    @Published var confirmReset = false
    @Published var noBridge = false
    /// Asks ContentView to show the current scene.
    @Published var openScene = false
    /// Asks ContentView to show the bridge page.
    @Published var openConnection = false

    /// What the console holds as far as this app knows: the last image read or sent.
    enum SyncState { case unknown, same, changed }
    @Published private var consoleImage: [UInt8]?
    private static var consoleCopy: URL { URL.applicationSupportDirectory.appendingPathComponent("pultstand.bin") }
    var syncState: SyncState { consoleImage.map { $0 == image.data ? .same : .changed } ?? .unknown }

    func markSynced(_ bytes: [UInt8]) {
        consoleImage = bytes
        try? FileManager.default.createDirectory(at: URL.applicationSupportDirectory, withIntermediateDirectories: true)
        try? Data(bytes).write(to: AppState.consoleCopy, options: .atomic)
    }

    /// Without a bridge it says so at once, instead of starting a transfer that fails.
    private func withBridge(_ action: @escaping @MainActor () -> Void) {
        if status != nil { action(); return }
        if statusError != nil { noBridge = true; return }
        Task {
            await refreshStatus()
            if status != nil { action() } else { noBridge = true }
        }
    }

    func requestRead() {
        withBridge {
            let unsent = self.syncState != .same && !self.image.isEmpty
            if unsent { self.confirmRead = true } else { self.readFromConsole() }
        }
    }

    func requestSend() { withBridge { self.confirmSend = true } }
    func requestLoadBridge() { withBridge { self.confirmLoadBridge = true } }

    // transfer sheet
    @Published var transferTitle = ""
    @Published var transferSteps: [String] = []
    @Published var transferProgress = 0.0
    @Published var transferStatus = ""
    @Published var transferRunning = false
    @Published var firmwareUpdating = false
    @Published var firmwareProgress = 0.0
    @Published var firmwareText = ""
    private var transferTask: Task<Void, Never>?
    private var saveTask: Task<Void, Never>?

    var bridge: BridgeTransport { mode == .ble ? ble : BridgeClient(host: host) }
    var sceneIndex: Int { Dc192Image.sceneIndex(bank: bank, scene: scene) }

    static var documents: URL { FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0] }
    static var workingCopy: URL { documents.appendingPathComponent("arbeitskopie.bin") }

    init() {
        let d = UserDefaults.standard
        host = d.string(forKey: "host") ?? "dc192.local"
        // Older installs used WLAN only; new ones start with Bluetooth (ESP32-C3 bridge).
        mode = ConnMode(rawValue: d.string(forKey: "mode") ?? "") ?? (d.string(forKey: "host") != nil ? .wifi : .ble)
        bleDevice = d.string(forKey: "bleDevice")
        devices = Device.load(legacyProfiles: d.stringArray(forKey: "profiles"))
        if let d = try? Data(contentsOf: AppState.workingCopy), let img = Dc192Image(bytes: [UInt8](d)) {
            image = img
        } else {
            image = Dc192Image()
        }
        consoleImage = (try? Data(contentsOf: AppState.consoleCopy)).map { [UInt8]($0) }
    }

    private func scheduleSave() {
        saveTask?.cancel()
        let bytes = image.data
        saveTask = Task {
            try? await Task.sleep(nanoseconds: 800_000_000)
            if Task.isCancelled { return }
            try? Data(bytes).write(to: AppState.workingCopy, options: .atomic)
        }
    }

    func refreshStatus() async {
        if mode == .ble && !ble.connected {
            status = nil
            statusError = bleDevice == nil ? "Keine Bridge gewählt – bitte suchen." : "Nicht per Bluetooth verbunden."
            return
        }
        do {
            let st = try await bridge.status()
            if status == nil { log("Bridge erreichbar: Firmware \(st.fw), WLAN \(st.wifi)\(st.wifiProblem.map { " – \($0)" } ?? "")") }
            status = st
            statusError = nil
        } catch {
            if status != nil || statusError != error.localizedDescription { log("Bridge nicht erreichbar: \(error.localizedDescription)") }
            status = nil
            statusError = error.localizedDescription
        }
    }

    /// Reconnects automatically: after a Bluetooth drop, and by polling the WLAN bridge every few seconds.
    func startWatchdog() {
        ble.onUnexpectedDisconnect = { [weak self] in
            guard let self else { return }
            self.status = nil
            self.log("Bluetooth-Verbindung verloren")
            self.statusError = "Verbindung verloren – verbinde automatisch neu …"
            self.startReconnect()
        }
        guard watchTask == nil else { return }
        watchTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 5_000_000_000)
                guard let self else { return }
                if self.userDisconnected || self.transferRunning || self.firmwareUpdating { continue }
                if self.mode == .wifi {
                    await self.refreshStatus()
                } else if !self.ble.connected && self.bleDevice != nil {
                    self.startReconnect()
                }
            }
        }
    }

    /// Retries the last Bluetooth bridge until it answers, the user disconnects or switches to WLAN.
    func startReconnect() {
        guard reconnectTask == nil, mode == .ble, !userDisconnected,
              let s = bleDevice, let id = UUID(uuidString: s) else { return }
        reconnecting = true
        reconnectTask = Task { [weak self] in
            var tries = 0
            while let self, !Task.isCancelled, self.mode == .ble, !self.userDisconnected, !self.ble.connected {
                tries += 1
                await self.connectBle(id, manual: false)
                if self.ble.connected { break }
                if tries == 1 || tries % 10 == 0 { self.log("Neuverbindung Versuch \(tries): \(self.statusError ?? "?")") }
                self.statusError = "Verbindung verloren – verbinde automatisch neu (Versuch \(tries)) …"
                try? await Task.sleep(nanoseconds: 3_000_000_000)
            }
            self?.reconnecting = false
            self?.reconnectTask = nil
        }
    }

    func disconnectBle() {
        userDisconnected = true
        reconnectTask?.cancel()
        ble.disconnect()
        log("Getrennt (Knopf „Trennen“)")
        status = nil
        statusError = "Getrennt."
    }

    /// At start: reconnect to the last Bluetooth bridge, or check the WLAN address.
    func autoConnect() async {
        startWatchdog()
        if mode == .ble, let s = bleDevice, let id = UUID(uuidString: s) {
            await connectBle(id)
        } else {
            await refreshStatus()
        }
    }

    func connectBle(_ id: UUID, manual: Bool = true) async {
        if manual { userDisconnected = false }
        do {
            statusError = nil
            try await ble.connect(id)
            bleDevice = id.uuidString
            log("Bluetooth verbunden: \(ble.connectedName)")
        } catch {
            status = nil
            if manual { log("Bluetooth-Verbindung fehlgeschlagen: \(error.localizedDescription)") }
            statusError = error.localizedDescription
            return
        }
        await refreshStatus()
    }

    /// Sends new firmware over the current connection, then waits for the bridge to come back.
    func updateFirmware(_ fw: FirmwareFile) async {
        firmwareUpdating = true
        firmwareProgress = 0
        firmwareText = "Übertrage Firmware \(fw.version) …"
        log("Firmware-Update \(status?.fw ?? "?") → \(fw.version) (\(fw.source)) per \(mode.rawValue)")
        defer { firmwareUpdating = false }
        do {
            try await bridge.updateFirmware(fw.data) { p in
                Task { @MainActor in
                    self.firmwareProgress = p
                    self.firmwareText = "Übertrage Firmware \(fw.version) … \(Int(p * 100)) %"
                }
            }
        } catch {
            log("Firmware-Update fehlgeschlagen: \(error.localizedDescription)")
            message = "Firmware-Update fehlgeschlagen: \(error.localizedDescription)"
            return
        }
        log("Firmware übertragen, Bridge startet neu")
        firmwareText = "Firmware übertragen. Die Bridge startet neu …"
        status = nil
        try? await Task.sleep(nanoseconds: 6_000_000_000)
        for _ in 0..<20 {
            if mode == .wifi { await refreshStatus() }
            else if ble.connected { await refreshStatus() }
            else { startReconnect() }
            if let s = status {
                message = s.fw == fw.version
                    ? "Die Bridge läuft jetzt mit Firmware \(fw.version)."
                    : "Die Bridge meldet weiterhin Firmware \(s.fw). Sie hat die neue Firmware vermutlich nicht gestartet; Details unter Diagnose → Protokoll."
                log("Nach dem Update: Firmware \(s.fw)")
                return
            }
            try? await Task.sleep(nanoseconds: 3_000_000_000)
        }
        message = "Die Firmware ist übertragen, aber die Bridge meldet sich noch nicht. Die App verbindet sich automatisch, sobald sie wieder da ist."
    }

    func importFile(_ result: Result<URL, Error>) {
        guard case let .success(url) = result else { return }
        let ok = url.startAccessingSecurityScopedResource()
        defer { if ok { url.stopAccessingSecurityScopedResource() } }
        if let d = try? Data(contentsOf: url), load(bytes: [UInt8](d)) {
            message = "\(url.lastPathComponent) geladen (\(image.recordedSceneCount) Szenen belegt)."
        } else {
            message = "Die Datei ist kein DC-192-Abbild (genau 65 536 Byte erwartet)."
        }
    }

    func load(bytes: [UInt8]) -> Bool {
        guard let img = Dc192Image(bytes: bytes) else { return false }
        image = img
        return true
    }

    /// Starts over with an empty app. Nothing is cleared unless the backup was written; the console and the connection stay as they are.
    func startOver(everything: Bool) {
        let stamp = ISO8601DateFormatter().string(from: Date()).replacingOccurrences(of: ":", with: "-")
        do {
            try Data(image.data).write(to: AppState.documents.appendingPathComponent("vor-neuanfang_\(stamp).bin"), options: .atomic)
            if everything && !devices.isEmpty {
                try DeviceListDocument.encode(devices).write(to: AppState.documents.appendingPathComponent("vor-neuanfang_\(stamp)_geraete.json"), options: .atomic)
            }
        } catch {
            message = "Nichts geändert, weil die Sicherung nicht gespeichert werden konnte: \(error.localizedDescription)"
            return
        }
        newUndoStep()
        image = everything ? Dc192Image() : image.withoutScenesAndChases()
        if everything { devices = [] }
        bank = 0
        scene = 0
        message = (everything ? "Die App ist jetzt leer." : "Szenen und Chases sind geleert.") + " Der bisherige Stand liegt in der App „Dateien“ unter „DC-192“ (vor-neuanfang_…). Am Pult hat sich nichts geändert."
    }

    // MARK: transfers

    /// The live page must use the channel the console listens on.
    private func adoptMidiChannel() {
        UserDefaults.standard.set(image.midiChannel, forKey: "midiChannel")
    }

    /// Loads the image the bridge kept from the last read or send (firmware 3.6+ keeps it without power).
    func loadFromBridge() {
        transferTitle = "Letzten Pult-Stand laden"
        transferSteps = ["Das Pult muss dafür nicht im Lesemodus sein."]
        runTransfer { state, progress in
            let b = state.bridge
            guard try await b.status().image_valid else {
                throw BridgeError.http("In der Bridge liegt noch kein Pult-Stand. Lies zuerst das Pult.")
            }
            progress("Übertrage Abbild …", 0.5)
            let bytes = try await b.getImage()
            try Task.checkCancellation()
            guard state.load(bytes: bytes) else { throw BridgeError.http("Das Abbild ist unvollständig.") }
            state.adoptMidiChannel()
            state.message = "Abbild aus der Bridge geladen: \(state.image.recordedSceneCount) Szenen belegt, MIDI-Kanal \(state.image.midiChannel)."
        }
    }

    func readFromConsole() {
        transferTitle = "Pult-Speicher lesen"
        transferSteps = [
            "Schalter MIDI/DMX auf DMX, Pult ausschalten.",
            "FIXTURE 2 + FIXTURE 3 + SCENE 1 gedrückt halten und einschalten. Im Display steht „rEAd“.",
            "SCENE 7 + SCENE 8 einmal zusammen drücken und warten, bis „101“ erscheint (etwa 40 Sekunden).",
        ]
        runTransfer { state, progress in
            let b = state.bridge
            try await b.resetReceive()
            let bytes = try await b.receiveFromConsole(progress: progress)
            await MainActor.run {
                let stamp = ISO8601DateFormatter().string(from: Date()).replacingOccurrences(of: ":", with: "-")
                try? Data(bytes).write(to: AppState.documents.appendingPathComponent("sicherung_\(stamp).bin"))
                if state.load(bytes: bytes) { state.markSynced(state.image.data) }
                state.adoptMidiChannel()
                state.message = "Pult gelesen: \(state.image.recordedSceneCount) Szenen belegt, MIDI-Kanal \(state.image.midiChannel). Sicherung in „Dateien“ abgelegt. Pult jetzt aus- und wieder einschalten."
            }
        }
    }

    func sendToConsole() {
        transferTitle = "An Pult senden"
        transferSteps = ["Das Pult zeigt „reCe“, solange Daten ankommen, und am Ende „101“. Danach aus- und wieder einschalten."]
        let bytes = image.data
        let channel = image.midiChannel
        runTransfer { state, progress in
            try await state.bridge.sendToConsole(bytes, progress: progress)
            await MainActor.run {
                UserDefaults.standard.set(channel, forKey: "midiChannel")
                state.markSynced(bytes)
                state.message = "Gesendet. Das Pult sollte „101“ zeigen."
            }
        }
    }

    private func runTransfer(_ work: @escaping @MainActor (AppState, @escaping (String, Double) -> Void) async throws -> Void) {
        transferProgress = 0
        transferStatus = "…"
        transferRunning = true
        transferTask = Task { [weak self] in
            guard let self else { return }
            let progress: (String, Double) -> Void = { text, frac in
                Task { @MainActor in self.transferStatus = text; self.transferProgress = frac }
            }
            do { try await work(self, progress) }
            catch is CancellationError { }
            catch { self.message = "Fehler: \(error.localizedDescription)" }
            self.transferRunning = false
        }
    }

    func cancelTransfer() {
        transferTask?.cancel()
        transferRunning = false
    }

    // MARK: MIDI

    func sendNote(_ note: Int, channel: Int, midi: MidiManager, destination: MidiEndpoint?) {
        let ch = UInt8((channel - 1) & 15)
        let on: [UInt8] = [0x90 | ch, UInt8(note), 127]
        let off: [UInt8] = [0x80 | ch, UInt8(note), 0]
        if let d = destination {
            midi.send(on, to: d)
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.06) { midi.send(off, to: d) }
            midi.append(["→ \(Dc192Midi.describe(note)) (Note \(note), Kanal \(channel))"])
        } else {
            let b = bridge
            Task {
                do {
                    try await b.midi(on + off)
                    midi.append(["→ \(Dc192Midi.describe(note)) über Bridge (Kanal \(channel))"])
                } catch { midi.append(["Fehler: \(error.localizedDescription)"]) }
            }
        }
    }
}
