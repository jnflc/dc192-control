import Foundation
import SwiftUI

@MainActor
final class AppState: ObservableObject {
    @Published var image: Dc192Image { didSet { scheduleSave() } }
    @Published var bank = 0
    @Published var scene = 0
    @Published var clipboard: [UInt8]?
    @Published var host: String { didSet { UserDefaults.standard.set(host, forKey: "host") } }
    @Published var status: BridgeStatus?
    @Published var statusError: String?
    @Published var message: String?
    /// Lamp channel layout per fixture slot (FixtureProfile code), stored in the app only.
    @Published var profiles: [String] { didSet { UserDefaults.standard.set(profiles, forKey: "profiles") } }

    func roles(_ fixture: Int) -> [ChannelRole] { FixtureProfile.parse(profiles[fixture]) }

    func applyColor(_ fixtures: [Int], r: UInt8, g: UInt8, b: UInt8) {
        var s = image.scene(sceneIndex)
        for f in fixtures { FixtureProfile.apply(&s, fixture: f, roles: roles(f), r: r, g: g, b: b) }
        image.setScene(sceneIndex, s)
    }

    func applyColor(fixture: Int, segment: [Int], r: UInt8, g: UInt8, b: UInt8) {
        var s = image.scene(sceneIndex)
        FixtureProfile.apply(&s, fixture: fixture, roles: roles(fixture), segments: [segment], r: r, g: g, b: b)
        image.setScene(sceneIndex, s)
    }

    var colorFixtures: [Int] { (0..<Dc192Image.fixtures).filter { FixtureProfile.hasColor(roles($0)) } }

    // transfer sheet
    @Published var transferTitle = ""
    @Published var transferText = ""
    @Published var transferProgress = 0.0
    @Published var transferStatus = ""
    @Published var transferRunning = false
    private var transferTask: Task<Void, Never>?
    private var saveTask: Task<Void, Never>?

    var bridge: BridgeClient { BridgeClient(host: host) }
    var sceneIndex: Int { Dc192Image.sceneIndex(bank: bank, scene: scene) }

    static var documents: URL { FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0] }
    static var workingCopy: URL { documents.appendingPathComponent("arbeitskopie.bin") }

    init() {
        host = UserDefaults.standard.string(forKey: "host") ?? "dc192.local"
        var p = UserDefaults.standard.stringArray(forKey: "profiles") ?? []
        while p.count < Dc192Image.fixtures { p.append("") }
        profiles = Array(p.prefix(Dc192Image.fixtures))
        if let d = try? Data(contentsOf: AppState.workingCopy), let img = Dc192Image(bytes: [UInt8](d)) {
            image = img
        } else {
            image = Dc192Image()
        }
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
        do { status = try await bridge.status(); statusError = nil }
        catch { status = nil; statusError = error.localizedDescription }
    }

    func load(bytes: [UInt8]) -> Bool {
        guard let img = Dc192Image(bytes: bytes) else { return false }
        image = img
        return true
    }

    // MARK: transfers

    func readFromConsole() {
        transferTitle = "Pult-Speicher lesen"
        transferText = "1. Schalter MIDI/DMX auf DMX, Pult ausschalten.\n2. FIXTURE 2 + FIXTURE 3 + SCENE 1 gedrückt halten und einschalten – im Display steht „rEAd“.\n3. SCENE 7 + SCENE 8 gedrückt halten, bis „101“ erscheint."
        runTransfer { state, progress in
            let b = state.bridge
            try await b.resetReceive()
            let bytes = try await b.receiveFromConsole(progress: progress)
            await MainActor.run {
                let stamp = ISO8601DateFormatter().string(from: Date()).replacingOccurrences(of: ":", with: "-")
                try? Data(bytes).write(to: AppState.documents.appendingPathComponent("sicherung_\(stamp).bin"))
                _ = state.load(bytes: bytes)
                state.message = "Pult gelesen: \(state.image.recordedSceneCount) Szenen belegt. Sicherung in „Dateien“ abgelegt. Pult jetzt aus- und wieder einschalten."
            }
        }
    }

    func sendToConsole() {
        transferTitle = "An Pult senden"
        transferText = "Das Pult zeigt „reCe“, solange Daten ankommen, und am Ende „101“. Danach aus- und wieder einschalten."
        let bytes = image.data
        runTransfer { state, progress in
            try await state.bridge.sendToConsole(bytes, progress: progress)
            await MainActor.run { state.message = "Gesendet. Das Pult sollte „101“ zeigen." }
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
