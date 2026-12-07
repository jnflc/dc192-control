import SwiftUI
import UniformTypeIdentifiers

@main
struct DC192App: App {
    @StateObject private var state = AppState()
    @StateObject private var midi = MidiManager()

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(state)
                .environmentObject(midi)
        }
    }
}

enum AppSection: String, CaseIterable, Identifiable {
    case scenes = "Szenen", control = "Live-Steuerung", chases = "Chases", connection = "Verbindung", help = "Hilfe"
    var id: String { rawValue }
    var icon: String {
        switch self {
        case .scenes: return "slider.vertical.3"
        case .control: return "pianokeys"
        case .chases: return "repeat"
        case .connection: return "antenna.radiowaves.left.and.right"
        case .help: return "questionmark.circle"
        }
    }
}

struct ContentView: View {
    @EnvironmentObject var state: AppState
    @Environment(\.scenePhase) private var scenePhase
    @State private var selection: AppSection? = .scenes

    var body: some View {
        NavigationSplitView {
            List(AppSection.allCases, selection: $selection) { s in
                Label(s.rawValue, systemImage: s.icon).tag(s)
            }
            .navigationTitle("DC-192")
        } detail: {
            NavigationStack {
                switch selection ?? .scenes {
                case .scenes: ScenesView()
                case .control: ControlView()
                case .chases: ChasesView()
                case .connection: ConnectionView()
                case .help: HelpView()
                }
            }
        }
        .sheet(isPresented: $state.transferRunning) { TransferSheet().environmentObject(state) }
        .alert("DC-192", isPresented: Binding(get: { state.message != nil }, set: { if !$0 { state.message = nil } })) {
            Button("OK", role: .cancel) { state.message = nil }
        } message: { Text(state.message ?? "") }
        .task { await state.autoConnect() }
        .onAppear { KeyboardDismisser.shared.install() }
        .onChange(of: scenePhase) { phase in
            // Coming back from the background: the Bluetooth link is usually gone.
            if phase == .active { if state.mode == .ble { state.startReconnect() } else { Task { await state.refreshStatus() } } }
        }
    }
}

// MARK: - Scenes

struct ScenesView: View {
    @EnvironmentObject var state: AppState
    @State private var importing = false
    @State private var exporting = false
    @State private var confirmSend = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                // Narrow windows (Split View, Stage Manager, iPhone): rows wrap instead of being cut off.
                ViewThatFits(in: .horizontal) {
                    HStack(alignment: .bottom, spacing: 16) { bankPicker; sceneButtons(compact: false); Spacer(minLength: 0) }
                    VStack(alignment: .leading, spacing: 8) { bankPicker; sceneButtons(compact: false) }
                    VStack(alignment: .leading, spacing: 8) { bankPicker; sceneButtons(compact: true) }
                }
                ViewThatFits(in: .horizontal) {
                    HStack { sceneTitle; Spacer(minLength: 8); sceneActions }
                    VStack(alignment: .leading, spacing: 8) { sceneTitle; HStack { sceneActions } }
                    VStack(alignment: .leading, spacing: 8) {
                        sceneTitle
                        allColor
                        HStack { copyPaste }
                    }
                }
                .buttonStyle(.bordered)

                LazyVGrid(columns: [GridItem(.adaptive(minimum: 300), spacing: 12)], spacing: 12) {
                    ForEach(0..<Dc192Image.fixtures, id: \.self) { f in FixtureCard(fixture: f) }
                }
            }
            .padding()
        }
        .keyboardDoneButton()
        .navigationTitle("Szenen")
        .toolbar {
            ToolbarItemGroup(placement: .primaryAction) {
                Menu {
                    Button { importing = true } label: { Label("Datei öffnen", systemImage: "folder") }
                    Button { exporting = true } label: { Label("Datei sichern", systemImage: "square.and.arrow.up") }
                } label: { Label("Datei", systemImage: "doc") }
                Button { state.readFromConsole() } label: { Label("Vom Pult lesen", systemImage: "arrow.down.circle") }
                Button { confirmSend = true } label: { Label("An Pult senden", systemImage: "arrow.up.circle") }
            }
        }
        .fileImporter(isPresented: $importing, allowedContentTypes: [.data]) { result in
            importFile(result)
        }
        .fileExporter(isPresented: $exporting, document: BinDocument(bytes: state.image.data), contentType: .data,
                      defaultFilename: "dc192.bin") { _ in }
        .confirmationDialog("An Pult senden?", isPresented: $confirmSend, titleVisibility: .visible) {
            Button("Senden", role: .destructive) { state.sendToConsole() }
        } message: {
            Text("Überschreibt den GESAMTEN Pult-Speicher.\n\nVorher: Schalter auf DMX, Pult aus, FIXTURE 2 + FIXTURE 3 + SCENE 2 gedrückt halten und einschalten – „rEAd“ blinkt.")
        }
    }

    private var bankPicker: some View {
        Picker("Bank", selection: $state.bank) {
            ForEach(0..<Dc192Image.banks, id: \.self) { Text("Bank \($0 + 1)").tag($0) }
        }
        .pickerStyle(.menu)
    }

    private func sceneButtons(compact: Bool) -> some View {
        HStack(spacing: compact ? 3 : 6) {
            ForEach(0..<Dc192Image.scenesPerBank, id: \.self) { s in
                let idx = Dc192Image.sceneIndex(bank: state.bank, scene: s)
                Button { state.scene = s } label: {
                    Text(state.image.isRecorded(idx) ? "\(s + 1)" : "\(s + 1)·")
                        .frame(minWidth: compact ? 22 : 34, minHeight: 34)
                }
                .buttonStyle(.bordered)
                .controlSize(compact ? .small : .regular)
                .tint(s == state.scene ? .accentColor : .secondary)
            }
        }
    }

    private var sceneTitle: some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(Dc192Image.sceneName(state.sceneIndex)).font(.headline)
            if !state.image.isRecorded(state.sceneIndex) {
                Text("leer – wird beim Bearbeiten angelegt").font(.caption).foregroundStyle(.secondary)
            }
        }
    }

    @ViewBuilder private var allColor: some View {
        if let first = state.colorFixtures.first {
            let c = FixtureProfile.color(state.image.scene(state.sceneIndex), fixture: first, roles: state.roles(first))
            ColorChooser(title: "Farbe für alle", current: Color(red: c.r, green: c.g, blue: c.b)) { r, g, b in
                state.applyColor(state.colorFixtures, r: r, g: g, b: b)
            }
        }
    }

    @ViewBuilder private var copyPaste: some View {
        Button("Kopieren") { state.clipboard = state.image.scene(state.sceneIndex) }
        Button("Einfügen") { if let c = state.clipboard { state.image.setScene(state.sceneIndex, c) } }
            .disabled(state.clipboard == nil)
        Button("Alle auf 0", role: .destructive) { state.image.clearScene(state.sceneIndex) }
    }

    @ViewBuilder private var sceneActions: some View {
        allColor
        copyPaste
    }

    private func importFile(_ result: Result<URL, Error>) {
        guard case let .success(url) = result else { return }
        let ok = url.startAccessingSecurityScopedResource()
        defer { if ok { url.stopAccessingSecurityScopedResource() } }
        if let d = try? Data(contentsOf: url), state.load(bytes: [UInt8](d)) {
            state.message = "\(url.lastPathComponent) geladen (\(state.image.recordedSceneCount) Szenen belegt)."
        } else {
            state.message = "Die Datei ist kein DC-192-Abbild (genau 65 536 Byte erwartet)."
        }
    }
}

struct FixtureCard: View {
    @EnvironmentObject var state: AppState
    let fixture: Int
    /// Width the 16 faders need at minimum (16 × 22 pt + 15 × 4 pt spacing).
    private static let stripWidth: CGFloat = 16 * 22 + 15 * 4

    var body: some View {
        let roles = state.roles(fixture)
        VStack(alignment: .leading, spacing: 8) {
            ViewThatFits(in: .horizontal) {
                HStack { title; Spacer(minLength: 8); colorButton(roles) }
                VStack(alignment: .leading, spacing: 6) { title; colorButton(roles) }
            }
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 8) { profileMenu; codeField; Spacer(minLength: 8); fullZero }
                VStack(alignment: .leading, spacing: 6) { HStack(spacing: 8) { profileMenu; codeField }; HStack { fullZero } }
                VStack(alignment: .leading, spacing: 6) { profileMenu; codeField; HStack { fullZero } }
            }
            // Faders and segment colours share one layout; in narrow windows they scroll sideways.
            ViewThatFits(in: .horizontal) {
                channelStrip(roles).frame(minWidth: Self.stripWidth)
                ScrollView(.horizontal) { channelStrip(roles).frame(width: Self.stripWidth).padding(.bottom, 6) }
            }
        }
        .padding(12)
        .background(RoundedRectangle(cornerRadius: 12).fill(Color(uiColor: .secondarySystemBackground)))
        .onAppear { codeText = state.profiles[fixture] }
    }

    private var title: some View {
        HStack {
            Text("Gerät \(fixture + 1)").font(.headline)
            Text("DMX \(fixture * 16 + 1)–\(fixture * 16 + 16)").font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder private func colorButton(_ roles: [ChannelRole]) -> some View {
        if FixtureProfile.hasColor(roles) {
            let n = FixtureProfile.segments(roles).count
            ColorChooser(title: n > 1 ? "Alle \(n) Segmente" : "Farbe", current: currentColor(roles)) { r, g, b in
                state.applyColor([fixture], r: r, g: g, b: b)
            }
        }
    }

    private var profileMenu: some View {
        Menu {
            ForEach(FixtureProfile.presets, id: \.code) { p in
                Button(p.name) { state.profiles[fixture] = p.code; codeText = p.code }
            }
        } label: {
            Label(FixtureProfile.presetName(state.profiles[fixture]), systemImage: "lightbulb")
                .font(.callout)
        }
    }

    private var codeField: some View {
        TextField("z. B. DRGBS", text: $codeText)
            .textInputAutocapitalization(.characters)
            .autocorrectionDisabled()
            .font(.system(.callout, design: .monospaced))
            .frame(width: 170)
            .textFieldStyle(.roundedBorder)
            .onSubmit { commitCode() }
            .onChange(of: codeText) { _ in commitCode() }
    }

    @ViewBuilder private var fullZero: some View {
        Button("Voll") { setAll(255) }.font(.caption)
        Button("Null") { setAll(0) }.font(.caption)
    }

    private func channelStrip(_ roles: [ChannelRole]) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            let segs = FixtureProfile.segments(roles)
            if !segs.isEmpty {
                GeometryReader { g in
                    let colW = (g.size.width - 15 * 4) / 16
                    ZStack(alignment: .topLeading) {
                        ForEach(Array(segs.enumerated()), id: \.offset) { i, seg in
                            let first = seg.min() ?? 0
                            let span = (seg.max() ?? 0) - first + 1
                            let c = FixtureProfile.color(state.image.scene(state.sceneIndex), fixture: fixture, roles: roles, segment: seg)
                            ColorChooser(title: "", current: Color(red: c.r, green: c.g, blue: c.b), compact: true) { r, gg, b in
                                state.applyColor(fixture: fixture, segment: seg, r: r, g: gg, b: b)
                            }
                            .frame(width: CGFloat(span) * colW + CGFloat(span - 1) * 4)
                            .offset(x: CGFloat(first) * (colW + 4))
                            .accessibilityLabel("Segment \(i + 1) Farbe")
                        }
                    }
                }
                .frame(height: 24)
            }
            HStack(spacing: 4) {
                ForEach(0..<Dc192Image.channelsPerFixture, id: \.self) { c in
                    let ch = fixture * 16 + c
                    VStack(spacing: 4) {
                        Text("\(state.image.channel(state.sceneIndex, ch))")
                            .font(.system(size: 10, design: .monospaced))
                        VerticalFader(value: Binding(
                            get: { Double(state.image.channel(state.sceneIndex, ch)) },
                            set: { state.image.setChannel(state.sceneIndex, ch, UInt8(max(0, min(255, $0.rounded())))) }))
                            .frame(width: 22, height: 170)
                        if roles[c] == .none {
                            Text("\(c + 1)").font(.system(size: 10)).foregroundStyle(.secondary)
                        } else {
                            Text(roles[c].label).font(.system(size: 10, weight: .semibold)).foregroundStyle(roles[c].color)
                        }
                    }
                    .frame(maxWidth: .infinity)
                }
            }
        }
    }

    @State private var codeText = ""

    private func commitCode() {
        let n = FixtureProfile.normalize(codeText)
        if n != codeText { codeText = n }
        if state.profiles[fixture] != n { state.profiles[fixture] = n }
    }

    private func currentColor(_ roles: [ChannelRole]) -> Color {
        let c = FixtureProfile.color(state.image.scene(state.sceneIndex), fixture: fixture, roles: roles)
        return Color(red: c.r, green: c.g, blue: c.b)
    }

    private func setAll(_ v: UInt8) {
        var s = state.image.scene(state.sceneIndex)
        for c in 0..<16 { s[fixture * 16 + c] = v }
        state.image.setScene(state.sceneIndex, s)
    }
}

/// Swatch button with quick colours and the system colour picker.
struct ColorChooser: View {
    let title: String
    let current: Color
    var compact = false
    let apply: (UInt8, UInt8, UInt8) -> Void
    @State private var show = false

    var body: some View {
        Button { show = true } label: {
            if compact {
                RoundedRectangle(cornerRadius: 5).fill(current)
                    .overlay(RoundedRectangle(cornerRadius: 5).stroke(Color.secondary.opacity(0.5)))
                    .frame(maxWidth: .infinity, minHeight: 22, maxHeight: 22)
            } else {
                HStack(spacing: 6) {
                    Circle().fill(current).frame(width: 20, height: 20)
                        .overlay(Circle().stroke(Color.secondary.opacity(0.4)))
                    Text(title)
                }
            }
        }
        .buttonStyle(.bordered)
        .controlSize(compact ? .mini : .regular)
        .popover(isPresented: $show) {
            VStack(alignment: .leading, spacing: 14) {
                Text("Schnellwahl").font(.headline)
                LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 8), count: 6), spacing: 8) {
                    ForEach(FixtureProfile.quickColors, id: \.name) { q in
                        Button { apply(q.r, q.g, q.b) } label: {
                            RoundedRectangle(cornerRadius: 6)
                                .fill(Color(red: Double(q.r) / 255, green: Double(q.g) / 255, blue: Double(q.b) / 255))
                                .frame(height: 36)
                                .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.secondary.opacity(0.4)))
                        }
                        .accessibilityLabel(q.name)
                    }
                }
                ColorPicker("Eigene Farbe", selection: Binding(
                    get: { current },
                    set: { let (r, g, b) = FixtureProfile.rgb(of: $0); apply(r, g, b) }), supportsOpacity: false)
                Text("Mit Weißkanal wird der Weißanteil auf W gelegt. Ein Dimmer auf 0 wird auf voll gesetzt.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            .padding()
            .frame(minWidth: 320)
            .presentationDetents([.medium])
        }
    }
}

/// Touch-friendly vertical fader 0…255.
struct VerticalFader: View {
    @Binding var value: Double

    var body: some View {
        GeometryReader { g in
            let h = g.size.height
            let frac = value / 255
            ZStack(alignment: .bottom) {
                Capsule().fill(Color.secondary.opacity(0.25)).frame(width: 6)
                Capsule().fill(Color.accentColor).frame(width: 6, height: max(6, h * frac))
                Circle().fill(Color.white).shadow(radius: 1)
                    .frame(width: 20, height: 20)
                    .offset(y: -(h - 20) * frac)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .bottom)
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0).onChanged { v in
                let f = 1 - min(max((v.location.y - 10) / max(h - 20, 1), 0), 1)
                value = f * 255
            })
        }
    }
}

// MARK: - Transfer

struct TransferSheet: View {
    @EnvironmentObject var state: AppState

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            Text(state.transferTitle).font(.title2.bold())
            Text(state.transferText)
            ProgressView(value: state.transferProgress)
            Text(state.transferStatus).foregroundStyle(.secondary)
            HStack { Spacer(); Button("Abbrechen", role: .cancel) { state.cancelTransfer() }.buttonStyle(.bordered) }
        }
        .padding(24)
        .interactiveDismissDisabled()
        .presentationDetents([.medium])
    }
}

// MARK: - Live control

struct ControlView: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var midi: MidiManager
    @AppStorage("midiChannel") private var channel = 1
    @AppStorage("midiDest") private var destName = ""
    @State private var sourceName = ""

    private var destination: MidiEndpoint? { midi.destinations.first { $0.name == destName } }

    var body: some View {
        Form {
            Section {
                Picker("Ausgang", selection: $destName) {
                    Text("Bridge (DIN-MIDI am ESP32)").tag("")
                    ForEach(midi.destinations) { Text($0.name).tag($0.name) }
                }
                Stepper("Kanal \(channel)", value: $channel, in: 1...16)
            } footer: {
                Text("Das Pult nimmt MIDI am DIN-Eingang MIDI IN an, wenn der Schalter auf DMX steht. Ausgang: ein MIDI-Interface an MIDI IN des Pults oder die Bridge.")
            }
            Section("Bänke") { grid(count: 30, cols: 10) { Dc192Midi.bank($0) } }
            Section("Szenen") { grid(count: 8, cols: 8) { Dc192Midi.scene($0) } }
            Section("Chases") { grid(count: 12, cols: 6) { Dc192Midi.chase($0) } }
            Section {
                HStack {
                    Button("Audio") { send(Dc192Midi.audio) }.buttonStyle(.bordered)
                    Button("Auto") { send(Dc192Midi.auto) }.buttonStyle(.bordered)
                    Button("Blackout") { send(Dc192Midi.blackout) }.buttonStyle(.borderedProminent)
                }
            }
            Section {
                Picker("Eingang", selection: $sourceName) {
                    Text("(aus)").tag("")
                    ForEach(midi.sources) { Text($0.name).tag($0.name) }
                }
                .onChange(of: sourceName) { n in midi.listen(to: midi.sources.first { $0.name == n }) }
                ForEach(midi.log, id: \.self) { Text($0).font(.system(.caption, design: .monospaced)) }
            } header: { Text("MIDI-Monitor") } footer: {
                Text("Steht der Schalter auf MIDI, meldet das Pult über die hintere USB-Buchse („USB MIDI“, am iPad per USB-C-Adapter) jeden Tastendruck.")
            }
        }
        .navigationTitle("Live-Steuerung")
        .toolbar { Button { midi.refresh() } label: { Label("Aktualisieren", systemImage: "arrow.clockwise") } }
    }

    private func send(_ note: Int) { state.sendNote(note, channel: channel, midi: midi, destination: destination) }

    /// `cols` columns when there is room, fewer (at least 44 pt wide) in narrow windows.
    private func grid(count: Int, cols: Int, note: @escaping (Int) -> Int) -> some View {
        LazyVGrid(columns: [GridItem(.adaptive(minimum: 44), spacing: 6)], spacing: 6) {
            ForEach(0..<count, id: \.self) { i in
                Button { send(note(i)) } label: { Text("\(i + 1)").frame(maxWidth: .infinity, minHeight: 36) }
                    .buttonStyle(.bordered)
            }
        }
        .padding(.vertical, 4)
    }
}

// MARK: - Chases

struct ChasesView: View {
    @EnvironmentObject var state: AppState

    var body: some View {
        List {
            Section {
                Text("Ein Chase ist eine Liste von Verweisen auf Szenen (höchstens 240 Steps). Tempo und Überblendung stellt man am Pult mit SPEED und FADE TIME ein, sie werden nicht gespeichert.")
                    .font(.callout).foregroundStyle(.secondary)
            }
            ForEach(0..<Dc192Image.chases, id: \.self) { c in
                let n = state.image.chaseSteps(c).count
                NavigationLink {
                    ChaseEditorView(chase: c)
                } label: {
                    HStack {
                        Text("Chase \(c + 1)").bold()
                        Spacer()
                        Text(n == 0 ? "leer" : n == 1 ? "1 Step" : "\(n) Steps").foregroundStyle(.secondary)
                    }
                }
            }
        }
        .navigationTitle("Chases")
    }
}

struct ChaseEditorView: View {
    @EnvironmentObject var state: AppState
    let chase: Int
    @State private var bank = 0
    @State private var scene = 0
    @State private var confirmClear = false

    private var steps: [Int] { state.image.chaseSteps(chase) }

    private func save(_ s: [Int]) { state.image.setChaseSteps(chase, s) }

    private func add(_ scenes: [Int]) {
        var s = steps
        let room = Dc192Image.maxChaseSteps - s.count
        guard room > 0 else { state.message = "Ein Chase hat höchstens 240 Steps."; return }
        s.append(contentsOf: scenes.prefix(room))
        save(s)
        if scenes.count > room { state.message = "Nur \(room) Steps eingefügt: Ein Chase hat höchstens 240 Steps." }
    }

    private var addStepButton: some View {
        Button("Step hinzufügen") { add([Dc192Image.sceneIndex(bank: bank, scene: scene)]) }
            .buttonStyle(.borderedProminent)
    }

    private var addBankButton: some View {
        Button("Ganze Bank \(bank + 1) hinzufügen") {
            add((0..<Dc192Image.scenesPerBank).map { Dc192Image.sceneIndex(bank: bank, scene: $0) })
        }
        .buttonStyle(.bordered)
    }

    var body: some View {
        List {
            Section("Step hinzufügen") {
                Picker("Bank", selection: $bank) {
                    ForEach(0..<Dc192Image.banks, id: \.self) { Text("Bank \($0 + 1)").tag($0) }
                }
                Picker("Szene", selection: $scene) {
                    ForEach(0..<Dc192Image.scenesPerBank, id: \.self) { Text("Szene \($0 + 1)").tag($0) }
                }
                .pickerStyle(.segmented)
                ViewThatFits(in: .horizontal) {
                    HStack { addStepButton; addBankButton }
                    VStack(alignment: .leading) { addStepButton; addBankButton }
                }
            }
            Section {
                if steps.isEmpty {
                    Text("Noch keine Steps.").foregroundStyle(.secondary)
                }
                ForEach(Array(steps.enumerated()), id: \.offset) { i, s in
                    HStack {
                        Text("\(i + 1).").foregroundStyle(.secondary).frame(width: 36, alignment: .trailing)
                        Text(Dc192Image.sceneName(s))
                        Spacer()
                        if !state.image.isRecorded(s) {
                            Text("Szene leer").italic().foregroundStyle(.secondary)
                        }
                    }
                }
                .onMove { from, to in var s = steps; s.move(fromOffsets: from, toOffset: to); save(s) }
                .onDelete { idx in var s = steps; s.remove(atOffsets: idx); save(s) }
            } header: {
                Text(steps.count == 1 ? "1 Step" : "\(steps.count) Steps")
            } footer: {
                Text("Wischen zum Löschen, „Bearbeiten“ zum Verschieben.")
            }
        }
        .navigationTitle("Chase \(chase + 1)")
        .toolbar {
            ToolbarItem(placement: .primaryAction) { EditButton() }
            ToolbarItem(placement: .secondaryAction) {
                Button("Chase leeren", role: .destructive) { confirmClear = true }.disabled(steps.isEmpty)
            }
        }
        .confirmationDialog("Chase \(chase + 1) leeren?", isPresented: $confirmClear, titleVisibility: .visible) {
            Button("Alle \(steps.count) Steps entfernen", role: .destructive) { save([]) }
        } message: {
            Text("Die Szenen selbst bleiben erhalten.")
        }
    }
}

// MARK: - Connection

struct ConnectionView: View {
    @EnvironmentObject var state: AppState
    @StateObject private var browser = BridgeBrowser()

    var body: some View {
        Form {
            Section {
                Picker("Verbindungsart", selection: $state.mode) {
                    ForEach(ConnMode.allCases) { Text($0.rawValue).tag($0) }
                }
                .pickerStyle(.segmented)
            } footer: {
                Text("Die Bridge (ESP32-C3 oder ESP32-S3) steckt in der vorderen „USB PORT“-Buchse des Pults. Die App erreicht sie per Bluetooth oder per WLAN – was davon aktiv ist, stellst du unten in den Bridge-Einstellungen ein.")
            }
            if state.mode == .ble {
                BleSection(ble: state.ble)
            } else {
                Section {
                    TextField("Adresse", text: $state.host)
                        .textInputAutocapitalization(.never)
                        .autocorrectionDisabled()
                        .keyboardType(.URL)
                    Button("Verbindung prüfen") { state.userDisconnected = false; Task { await state.refreshStatus() } }
                } header: { Text("WLAN") } footer: {
                    Text("Im Heimnetz heißt die Bridge dc192.local. Ohne Heimnetz öffnet sie das Netz „DC192-Bridge“ (Passwort dc192bridge) – dann Adresse 192.168.4.1 verwenden.")
                }
                if !browser.found.isEmpty {
                    Section("Gefunden (Bonjour)") {
                        ForEach(browser.found, id: \.self) { h in
                            Button(h) { state.host = h; Task { await state.refreshStatus() } }
                        }
                    }
                }
            }
            Section("Status") {
                if let s = state.status {
                    LabeledContent("Firmware", value: s.fw + (s.board.map { " · \($0)" } ?? ""))
                    LabeledContent("WLAN", value: s.wifiText)
                    if let p = s.wifiProblem {
                        Label("Heimnetz: \(p)", systemImage: "exclamationmark.triangle").foregroundStyle(.orange)
                    }
                    if let b = s.ble { LabeledContent("Bluetooth", value: b == "off" ? "aus" : "an (\(s.ble_name ?? ""))") }
                    LabeledContent("Abbild in der Bridge", value: s.image_valid ? "vorhanden" : "–")
                } else if let e = state.statusError {
                    Text(e).foregroundStyle(.red)
                } else {
                    Text("Nicht verbunden").foregroundStyle(.secondary)
                }
            }
            Section {
                NavigationLink("Bridge-Einstellungen") { BridgeSettingsView() }
                    .disabled(state.status == nil)
                NavigationLink("Diagnose") { DiagnosticsView() }
            } footer: {
                Text("WLAN, Bluetooth, Namen, Passwörter, Sendepause, Baudrate und MIDI-Ausgang der Bridge.")
            }
        }
        .keyboardDoneButton()
        .navigationTitle("Verbindung")
        .onAppear { if state.mode == .wifi { browser.start() } }
        .onDisappear { browser.stop(); state.ble.stopScan() }
        .onChange(of: state.mode) { m in
            if m == .wifi { state.ble.stopScan(); browser.start() } else { browser.stop() }
            Task { await state.autoConnect() }
        }
    }
}

private struct BleSection: View {
    @EnvironmentObject var state: AppState
    @ObservedObject var ble: BleBridge
    @State private var connecting: UUID?

    var body: some View {
        Section {
            if ble.connected {
                LabeledContent("Verbunden mit", value: ble.connectedName)
                Button("Trennen", role: .destructive) { state.disconnectBle() }
            }
            Button(ble.scanning ? "Suche läuft …" : "Nach Bridges suchen") { ble.startScan() }
                .disabled(ble.scanning)
            ForEach(ble.found) { d in
                Button {
                    connecting = d.id
                    ble.stopScan()
                    Task { await state.connectBle(d.id); connecting = nil }
                } label: {
                    HStack {
                        VStack(alignment: .leading) {
                            Text(d.name)
                            Text("\(d.rssi) dBm").font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        if connecting == d.id { ProgressView() }
                        else if ble.connected && state.bleDevice == d.id.uuidString { Image(systemName: "checkmark") }
                    }
                }
                .disabled(connecting != nil)
            }
            if state.reconnecting && !ble.connected {
                HStack { ProgressView(); Text("Verbinde automatisch neu …").foregroundStyle(.secondary) }
            }
            if let p = ble.problem { Text(p).foregroundStyle(.red) }
        } header: { Text("Bluetooth") } footer: {
            Text("Die Bridge muss im Pult stecken (sie wird darüber mit Strom versorgt). Die App verbindet sich beim Start automatisch wieder mit der zuletzt gewählten Bridge.")
        }
        .onAppear { if !ble.connected { ble.startScan() } }
    }
}

struct BridgeSettingsView: View {
    @EnvironmentObject var state: AppState
    @Environment(\.dismiss) private var dismiss
    @State private var cfg: BridgeConfig?
    @State private var loadError: String?
    @State private var busy = false
    @State private var pendingChanges: [(String, String)] = []
    @State private var confirmText = ""
    @State private var showConfirm = false

    @State private var bleOn = true
    @State private var bleName = ""
    @State private var wifiOn = true
    @State private var ssid = ""
    @State private var pass = ""
    @State private var apOn = true
    @State private var apSsid = ""
    @State private var apPass = ""
    @State private var apOpen = false
    @State private var host = ""
    @State private var txGap = 50
    @State private var baud = 37500
    @State private var midiPin = 7
    @State private var networks: [WifiNetwork] = []
    @State private var scanning = false

    private func scan() async {
        scanning = true
        defer { scanning = false }
        do {
            networks = try await state.bridge.scanWifi()
            if networks.isEmpty { state.message = "Die Bridge findet keine 2,4-GHz-Netze." }
        } catch { state.message = "Netze suchen: \(error.localizedDescription)" }
    }

    var body: some View {
        Form {
            if let c = cfg {
                Section {
                    Toggle("Bluetooth", isOn: $bleOn)
                    TextField("Bluetooth-Name", text: $bleName).autocorrectionDisabled()
                } header: { Text("Bluetooth") } footer: { Text("App-Verbindung und BLE-MIDI. Board: \(c.board)") }

                Section {
                    Toggle("WLAN", isOn: $wifiOn)
                    HStack {
                        TextField("Heimnetz (SSID, leer = keins)", text: $ssid)
                            .textInputAutocapitalization(.never).autocorrectionDisabled()
                        Button {
                            Task { await scan() }
                        } label: {
                            if scanning { ProgressView() } else { Label("Netze suchen", systemImage: "wifi") .labelStyle(.iconOnly) }
                        }
                        .disabled(scanning)
                        .accessibilityLabel("Netze suchen")
                    }
                    if !networks.isEmpty {
                        Picker("Gefundene Netze", selection: $ssid) {
                            if !networks.contains(where: { $0.ssid == ssid }) { Text(ssid.isEmpty ? "–" : ssid).tag(ssid) }
                            ForEach(networks) { Text($0.label).tag($0.ssid) }
                        }
                    }
                    SecureField(c.pass_set ? "Passwort (gespeichert – leer = unverändert)" : "Passwort", text: $pass)
                    Toggle("Eigenes Netz, wenn Heimnetz fehlt", isOn: $apOn)
                    TextField("Name des eigenen Netzes", text: $apSsid)
                        .textInputAutocapitalization(.never).autocorrectionDisabled()
                    Toggle("Eigenes Netz ohne Passwort", isOn: $apOpen)
                    if !apOpen {
                        SecureField(c.ap_pass_set ? "Passwort eigenes Netz (gespeichert – leer = unverändert)" : "Passwort eigenes Netz (8–63 Zeichen)", text: $apPass)
                    }
                    TextField("Hostname", text: $host)
                        .textInputAutocapitalization(.never).autocorrectionDisabled()
                } header: { Text("WLAN") } footer: { Text("Im Heimnetz erreichbar als \(host).local.") }

                Section {
                    Stepper("Sendepause: \(txGap) ms", value: $txGap, in: 0...1000, step: 5)
                    LabeledContent("Baudrate zum Pult") {
                        TextField("37500", value: $baud, format: .number.grouping(.never))
                            .keyboardType(.numberPad).multilineTextAlignment(.trailing)
                    }
                    Stepper("MIDI-Ausgang: GPIO \(midiPin)", value: $midiPin, in: 0...48)
                } header: { Text("Pult und MIDI") } footer: { Text("Standard: 50 ms, 37500 Baud, GPIO \(c.midi_pin_default).") }

                Section {
                    Button("Speichern und Bridge neu starten") { prepareSave(c) }
                        .disabled(busy)
                    Button("Nur neu starten") { Task { await restart() } }
                        .disabled(busy)
                } footer: {
                    Text("WLAN und Bluetooth können nicht beide aus sein. Notfall: BOOT-Taste der Bridge in den ersten 10 Sekunden nach dem Einstecken 1 Sekunde halten – dann sind WLAN (mit eigenem Netz) und Bluetooth wieder an.")
                }
            } else if let e = loadError {
                Section {
                    Text(e).foregroundStyle(.red)
                    Button("Erneut laden") { Task { await load() } }
                }
            } else {
                ProgressView("Lade Einstellungen …")
            }
        }
        .keyboardDoneButton()
        .navigationTitle("Bridge-Einstellungen")
        .overlay { if busy { ProgressView().controlSize(.large) } }
        .task { await load() }
        .alert("Bridge-Einstellungen", isPresented: $showConfirm) {
            Button("Speichern") { Task { await save() } }
            Button("Abbrechen", role: .cancel) { }
        } message: { Text(confirmText) }
    }

    private func load() async {
        loadError = nil
        do {
            let c = try await state.bridge.getConfig()
            bleOn = c.ble != 0; bleName = c.ble_name
            wifiOn = c.wifi != 0; ssid = c.ssid; pass = ""
            apOn = c.ap != 0; apSsid = c.ap_ssid; apPass = ""; apOpen = !c.ap_pass_set
            host = c.host; txGap = c.tx_gap; baud = c.baud; midiPin = c.midi_pin
            cfg = c
        } catch {
            loadError = error.localizedDescription
        }
    }

    private func prepareSave(_ c: BridgeConfig) {
        guard bleOn || wifiOn else { state.message = "WLAN und Bluetooth können nicht beide aus sein."; return }
        var ch: [(String, String)] = []
        // Switch a radio on before the other one off.
        if bleOn && c.ble == 0 { ch.append(("ble", "1")) }
        if wifiOn && c.wifi == 0 { ch.append(("wifi", "1")) }
        if !bleOn && c.ble != 0 { ch.append(("ble", "0")) }
        if !wifiOn && c.wifi != 0 { ch.append(("wifi", "0")) }
        func str(_ k: String, _ new: String, _ old: String) { let n = new.trimmingCharacters(in: .whitespaces); if n != old { ch.append((k, n)) } }
        str("ble_name", bleName, c.ble_name)
        str("ssid", ssid, c.ssid)
        if !pass.isEmpty { ch.append(("pass", pass)) }
        else if ssid.trimmingCharacters(in: .whitespaces).isEmpty && c.pass_set { ch.append(("pass", "")) }
        if apOn != (c.ap != 0) { ch.append(("ap", apOn ? "1" : "0")) }
        str("ap_ssid", apSsid, c.ap_ssid)
        if apOpen { if c.ap_pass_set { ch.append(("ap_pass", "")) } }
        else if !apPass.isEmpty { ch.append(("ap_pass", apPass)) }
        else if !c.ap_pass_set { state.message = "Bitte ein Passwort für das eigene Netz eingeben (8–63 Zeichen) oder „ohne Passwort“ wählen."; return }
        str("host", host, c.host)
        if txGap != c.tx_gap { ch.append(("tx_gap", String(txGap))) }
        if baud != c.baud { ch.append(("baud", String(baud))) }
        if midiPin != c.midi_pin { ch.append(("midi_pin", String(midiPin))) }

        if ch.isEmpty { state.message = "Nichts geändert."; return }
        let list = ch.map { "• " + $0.0 + ($0.0.contains("pass") ? ($0.1.isEmpty ? " (gelöscht)" : " (neu)") : " = " + $0.1) }.joined(separator: "\n")
        var warn = ""
        if state.mode == .ble && !bleOn { warn = "\n\n⚠ Du schaltest Bluetooth aus – die App ist gerade per Bluetooth verbunden. Danach erreichst du die Bridge nur noch per WLAN." }
        if state.mode == .wifi && !wifiOn { warn = "\n\n⚠ Du schaltest WLAN aus – die App ist gerade per WLAN verbunden. Danach erreichst du die Bridge nur noch per Bluetooth." }
        pendingChanges = ch
        confirmText = "Diese Einstellungen werden gespeichert, danach startet die Bridge neu:\n\n" + list + warn
        showConfirm = true
    }

    private func save() async {
        busy = true
        defer { busy = false }
        do {
            try await state.bridge.setConfig(pendingChanges)
        } catch {
            state.message = "Die Bridge hat Einstellungen abgelehnt:\n" + error.localizedDescription
            await load()
            return
        }
        await restartAndReconnect()
    }

    private func restart() async {
        busy = true
        defer { busy = false }
        await restartAndReconnect()
    }

    private func restartAndReconnect() async {
        do { try await state.bridge.restart() }
        catch { state.message = error.localizedDescription; return }
        state.status = nil
        try? await Task.sleep(nanoseconds: state.mode == .ble ? 4_000_000_000 : 8_000_000_000)
        await state.autoConnect()
        if state.status != nil {
            state.message = "Gespeichert, Bridge neu gestartet und wieder verbunden."
            await load()
        } else {
            state.message = "Die Bridge ist neu gestartet. Automatisch wiederverbinden hat nicht geklappt – bitte auf der Seite „Verbindung“ neu verbinden."
            dismiss()
        }
    }
}

// MARK: - Diagnostics

struct DiagnosticsView: View {
    @EnvironmentObject var state: AppState
    @State private var bridgeText = ""
    @State private var loading = false

    private var fullText: String {
        let info = Bundle.main.infoDictionary
        var t = "DC-192 iPad-App \(info?["CFBundleShortVersionString"] as? String ?? "?") · iOS \(UIDevice.current.systemVersion) · \(Date().formatted())\n"
        t += "Verbindungsart: \(state.mode.rawValue), Adresse \(state.host)\n\n"
        t += bridgeText.isEmpty ? "== Bridge: nicht geladen ==\n" : bridgeText
        t += "\n== Protokoll dieser App ==\n" + (state.appLog.isEmpty ? "(leer)" : state.appLog.joined(separator: "\n"))
        return t
    }

    var body: some View {
        ScrollView([.vertical, .horizontal]) {
            Text(fullText)
                .font(.system(.caption, design: .monospaced))
                .textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding()
        }
        .navigationTitle("Diagnose")
        .toolbar {
            ToolbarItemGroup(placement: .primaryAction) {
                if loading { ProgressView() }
                Button { Task { await load() } } label: { Label("Aktualisieren", systemImage: "arrow.clockwise") }
                Button { UIPasteboard.general.string = fullText; state.message = "Diagnose kopiert." } label: { Label("Kopieren", systemImage: "doc.on.doc") }
                ShareLink(item: fullText) { Label("Teilen", systemImage: "square.and.arrow.up") }
            }
        }
        .task { await load() }
    }

    private func load() async {
        loading = true
        defer { loading = false }
        var t = "== Bridge (\(state.mode.rawValue)) ==\n"
        do {
            let st = try await state.bridge.status()
            t += "Firmware \(st.fw) \(st.board ?? ""), WLAN \(st.wifiText)\n"
            if let p = st.wifiProblem { t += "Heimnetz-Problem: \(p)\n" }
            if let u = st.uptime_s { t += "Laufzeit \(u / 3600) h \(u / 60 % 60) min, letzter Start: \(st.reset ?? "?"), freier Speicher \((st.heap ?? 0) / 1024) KB\n" }
            t += "Bluetooth: \(st.ble ?? "?") (\(st.ble_name ?? ""))\n"
        } catch { t += "Status: \(error.localizedDescription)\n" }
        t += "\n== Protokoll der Bridge ==\n"
        do { t += try await state.bridge.log() + "\n" } catch { t += error.localizedDescription + "\n" }
        bridgeText = t
    }
}

// MARK: - Help

struct HelpView: View {
    var body: some View {
        ScrollView {
            Text(helpText).padding().frame(maxWidth: 760, alignment: .leading)
        }
        .navigationTitle("Hilfe")
    }

    private var helpText: String {
        """
        Die vordere „USB PORT“-Buchse des Botex DC-192 ist eine RS-485-Datenleitung. Über sie gibt das Pult seinen kompletten Speicher (64 KB: 240 Szenen, 12 Chases, Einstellungen) aus und nimmt ihn wieder an. Die Bridge (ESP32-C3 oder ESP32-S3) steckt dort und reicht die Daten per Bluetooth oder WLAN an diese App weiter.

        PULT LESEN
        1. Schalter auf DMX, Pult aus.
        2. FIXTURE 2 + FIXTURE 3 + SCENE 1 halten und einschalten → „rEAd“.
        3. In der App „Vom Pult lesen“.
        4. SCENE 7 + SCENE 8 halten, bis „101“ erscheint.

        PULT SCHREIBEN
        1. Schalter auf DMX, Pult aus.
        2. FIXTURE 2 + FIXTURE 3 + SCENE 2 halten und einschalten → „rEAd“ blinkt.
        3. In der App „An Pult senden“. Das Pult zeigt „reCe“, dann „101“.
        4. Pult aus- und wieder einschalten.

        SZENEN
        30 Bänke × 8 Szenen, je 192 Kanäle (12 Geräte × 16 Kanäle). „3·“ = Szene im Pult leer.
        Die App speichert automatisch; jede gelesene Sicherung liegt in der Dateien-App unter „DC-192“.

        LIVE-STEUERUNG (MIDI)
        Noten 0–11 Chase 1–12, 12–19 Szene 1–8, 20–49 Bank 1–30, 50 Audio, 51 Auto, 52 Blackout.
        Das Pult hört nur am DIN-Eingang MIDI IN (Schalter auf DMX). Die hintere USB-Buchse meldet im MIDI-Betrieb die Tastendrücke.
        """
    }
}
