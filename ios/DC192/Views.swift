import SwiftUI
import UniformTypeIdentifiers

@main
struct DC192App: App {
    @StateObject private var state = AppState()
    @StateObject private var midi = MidiManager()
    @StateObject private var access = McpAccess()

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(state)
                .environmentObject(midi)
                .environmentObject(access)
                .onAppear { access.attach(state, midi) }
        }
    }
}

enum AppSection: String, CaseIterable, Identifiable {
    case devices = "Geräte", scenes = "Szenen", chases = "Chases", control = "Live", console = "Pult"
    var id: String { rawValue }
    var icon: String {
        switch self {
        case .devices: return "lightbulb.2"
        case .scenes: return "square.grid.2x2"
        case .chases: return "repeat"
        case .control: return "music.note"
        case .console: return "gearshape"
        }
    }
}

struct ContentView: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var access: McpAccess
    @Environment(\.scenePhase) private var scenePhase
    @SceneStorage("section") private var selection: AppSection = .scenes
    @State private var consolePath: [ConsoleRoute] = []
    @State private var scenesPath: [SceneRoute] = []
    @State private var chasesPath: [Int] = []

    var body: some View {
        TabView(selection: $selection) {
            Tab(AppSection.devices.rawValue, systemImage: AppSection.devices.icon, value: .devices) { NavigationStack { DevicesView() } }
            Tab(AppSection.scenes.rawValue, systemImage: AppSection.scenes.icon, value: .scenes) { NavigationStack(path: $scenesPath) { ScenesView() } }
            Tab(AppSection.chases.rawValue, systemImage: AppSection.chases.icon, value: .chases) { NavigationStack(path: $chasesPath) { ChasesView() } }
            Tab(AppSection.control.rawValue, systemImage: AppSection.control.icon, value: .control) { NavigationStack { ControlView() } }
            Tab(AppSection.console.rawValue, systemImage: AppSection.console.icon, value: .console) { NavigationStack(path: $consolePath) { ConsoleView() } }
        }
        .tabViewStyle(.sidebarAdaptable)
        .sheet(isPresented: Binding(get: { state.transferRunning || state.confirmSend }, set: { if !$0 { state.confirmSend = false } })) {
            ConsoleSheet().environmentObject(state)
        }
        .alert("DC-192", isPresented: Binding(get: { state.message != nil }, set: { if !$0 { state.message = nil } })) {
            Button("OK", role: .cancel) { state.message = nil }
        } message: { Text(state.message ?? "") }
        .overlay(alignment: .bottom) { NoticeBar().animation(.default, value: state.notice) }
        .background { ConsoleDialogs() }
        .task { await state.autoConnect() }
        .onAppear {
            KeyboardDismisser.shared.install()
            access.setActive(scenePhase != .background)
            #if DEBUG
            openPageForScreenshot()
            #endif
        }
        .onChange(of: state.openConnection) { _, open in
            guard open else { return }
            state.openConnection = false
            show(.connection)
        }
        .onChange(of: state.openScene) { _, open in
            guard open else { return }
            state.openScene = false
            scenesPath = []
            selection = .scenes
        }
        .onChange(of: scenePhase) { _, phase in
            access.setActive(phase != .background)
            // Coming back from the background: the Bluetooth link is usually gone.
            if phase == .active { if state.mode == .ble { state.startReconnect() } else { Task { await state.refreshStatus() } } }
        }
    }

    private func show(_ route: ConsoleRoute) {
        selection = .console
        consolePath = [route]
    }

    #if DEBUG
    /// Simulator screenshots: DC192_PAGE opens a page directly.
    private func openPageForScreenshot() {
        if ProcessInfo.processInfo.environment["DC192_UNSENT"] != nil { state.markSynced([UInt8](repeating: 0, count: 65536)) }
        switch ProcessInfo.processInfo.environment["DC192_PAGE"] {
        case "devices", "devices-pick": selection = .devices
        case "overview", "select", "place": selection = .scenes; scenesPath = [.overview]
        case "chase": selection = .chases; chasesPath = [0]
        case "cleared": selection = .scenes; state.clearScenes([0, 1])
        case "scenes": selection = .scenes
        case "chases", "chases-pick": selection = .chases
        case "live": selection = .control
        case "console": selection = .console
        case "connection": show(.connection)
        case "help": show(.help)
        case "send": state.confirmSend = true
        case "nobridge": state.requestSend()
        case "reset": selection = .console; state.confirmReset = true
        default: break
        }
    }
    #endif
}

// MARK: - Scenes

enum SceneRoute: Hashable { case overview }

struct ScenesView: View {
    @EnvironmentObject var state: AppState
    @State private var editTarget: DeviceEditTarget?
    @State private var showFree = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                header
                if state.devices.isEmpty {
                    ContentUnavailableView {
                        Label("Noch keine Geräte", systemImage: "lightbulb.2")
                    } description: {
                        Text("Lege deine Scheinwerfer mit Namen, DMX-Adresse und Kanalbelegung an. Dann stellst du hier Farbe und Helligkeit ein.")
                    } actions: {
                        Button("Gerät hinzufügen") { editTarget = DeviceEditTarget(device: state.newDevice(), isNew: true) }
                            .mainAction()
                    }
                } else {
                    LazyVGrid(columns: [GridItem(.adaptive(minimum: 280), spacing: 16)], alignment: .leading, spacing: 16) {
                        ForEach(state.sceneUnits, id: \.id) { u in
                            if let g = u.name {
                                GroupCard(name: g, members: u.devices) { d in editTarget = DeviceEditTarget(device: d, isNew: false) }
                            } else if let d = u.devices.first {
                                DeviceCard(device: d) { editTarget = DeviceEditTarget(device: d, isNew: false) }
                            }
                        }
                    }
                }
                freeChannels
            }
            .padding()
        }
        .background(Color(uiColor: .systemGroupedBackground))
        .navigationTitle("Szenen")
        .toolbar { ConsoleToolbar(state: state) }
        .navigationDestination(for: SceneRoute.self) { _ in SceneOverview() }
        .sheet(item: $editTarget) { t in DeviceEditor(draft: t.device, isNew: t.isNew).environmentObject(state) }
    }

    private var header: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 10) {
                Picker("Bank", selection: $state.bank) {
                    ForEach(0..<Dc192Image.banks, id: \.self) { b in Text("Bank \(b + 1) · \(bankSummary(b))").tag(b) }
                }
                .pickerStyle(.menu)
                .buttonStyle(.bordered)
                .fixedSize()
                NavigationLink(value: SceneRoute.overview) { Label("Alle Szenen", systemImage: "square.grid.3x3") }
                    .buttonStyle(.bordered)
            }
            HStack(spacing: 6) {
                ForEach(0..<Dc192Image.scenesPerBank, id: \.self) { s in
                    SceneTile(index: Dc192Image.sceneIndex(bank: state.bank, scene: s), selected: state.scene == s) { state.scene = s }
                }
            }
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 10) { allColor; sceneActions }
                VStack(alignment: .leading, spacing: 10) {
                    allColor
                    HStack(spacing: 10) { sceneActions }
                }
            }
            if !state.image.isRecorded(state.sceneIndex) {
                Text("Diese Szene ist noch leer. Sie wird angelegt, sobald du etwas einstellst.")
                    .font(.footnote).foregroundStyle(.secondary)
            }
        }
    }

    private func bankSummary(_ b: Int) -> String {
        let n = (0..<Dc192Image.scenesPerBank).filter { state.image.isRecorded(Dc192Image.sceneIndex(bank: b, scene: $0)) }.count
        return n == 0 ? "leer" : n == 1 ? "1 Szene" : "\(n) Szenen"
    }

    @ViewBuilder private var sceneActions: some View {
        let recorded = state.image.isRecorded(state.sceneIndex)
        Button("Kopieren") {
            state.copyScenes([state.sceneIndex])
            state.notice = Notice(text: "\(Dc192Image.sceneName(state.sceneIndex)) kopiert. Wähle eine andere Szene und tippe auf „Einfügen“.", canUndo: false)
        }
        .buttonStyle(.bordered).disabled(!recorded)
        Button(state.clipboard.count > 1 ? "\(state.clipboard.count) einfügen" : "Einfügen") { state.pasteScenes(at: state.sceneIndex) }
            .buttonStyle(.bordered).disabled(state.clipboard.isEmpty)
        Button("Leeren", role: .destructive) { state.clearScenes([state.sceneIndex]) }.buttonStyle(.bordered).disabled(!recorded)
    }

    @ViewBuilder private var allColor: some View {
        if state.colorDevices.count > 1, let first = state.colorDevices.first {
            let c = FixtureProfile.color(state.image.scene(state.sceneIndex), base: first.base, roles: first.roles)
            ColorChooser(title: "Farbe für alle Geräte", current: Color(red: c.r, green: c.g, blue: c.b)) { r, g, b in
                state.applyColor(state.colorDevices, r: r, g: g, b: b)
            }
        }
    }

    @ViewBuilder private var freeChannels: some View {
        let free = state.freeChannels
        if !free.isEmpty {
            DisclosureGroup(isExpanded: $showFree) {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 230), spacing: 20)], spacing: 6) {
                    ForEach(free, id: \.self) { ch in ChannelSlider(channel: ch, label: "DMX \(ch + 1)", labelWidth: 60) }
                }
                .padding(.top, 6)
            } label: {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Kanäle ohne Gerät (\(free.count))").font(.headline)
                    Text("Für Geräte, die noch nicht angelegt sind").font(.caption).foregroundStyle(Color(uiColor: .secondaryLabel))
                }
            }
            .padding(16)
            .background(Color(uiColor: .secondarySystemGroupedBackground), in: .rect(cornerRadius: 22))
        }
    }
}

/// Swatch button with quick colours and the system colour picker.
struct ColorChooser: View {
    let title: String
    let current: Color
    var compact = false
    var wide = false
    /// Show only this symbol (narrow bars on the iPhone).
    var symbol: String? = nil
    let apply: (UInt8, UInt8, UInt8) -> Void
    @State private var show = false

    var body: some View {
        Button { show = true } label: {
            if let symbol {
                VStack(spacing: 2) { Image(systemName: symbol); Text(title).font(.caption2).lineLimit(1) }
            } else if compact {
                RoundedRectangle(cornerRadius: 5).fill(current)
                    .overlay(RoundedRectangle(cornerRadius: 5).stroke(Color.secondary.opacity(0.5)))
                    .frame(maxWidth: .infinity, minHeight: 22, maxHeight: 22)
            } else {
                HStack(spacing: 8) {
                    Circle().fill(current).frame(width: 22, height: 22)
                        .overlay(Circle().stroke(Color.secondary.opacity(0.4)))
                    Text(title)
                    if wide { Spacer(minLength: 0) }
                }
                .frame(maxWidth: wide ? .infinity : nil)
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

// MARK: - Live control

struct ControlView: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var midi: MidiManager
    @AppStorage("midiChannel") private var channel = 1
    @AppStorage("midiDest") private var destName = ""
    @State private var sourceName = ""
    @State private var live = false
    /// The bank last chosen here; the console itself does not tell which one is active.
    @State private var liveBank = 0
    @Environment(\.scenePhase) private var scenePhase

    @Environment(\.horizontalSizeClass) private var sizeClass

    private var destination: MidiEndpoint? { midi.destinations.first { $0.name == destName } }

    var body: some View {
        Form {
            if destName.isEmpty && state.status == nil {
                Section {
                    Label("Keine Verbindung zur Bridge. Die Tasten wirken erst, wenn sie verbunden ist.", systemImage: "exclamationmark.triangle")
                    Button("Verbindung öffnen") { state.openConnection = true }
                }
            }
            Section {
                HStack(spacing: sizeClass == .regular ? 12 : 8) {
                    Button { send(Dc192Midi.auto) } label: { Text("Auto").frame(maxWidth: .infinity) }.buttonStyle(.bordered)
                    Button { send(Dc192Midi.audio) } label: { Text("Audio").frame(maxWidth: .infinity) }.buttonStyle(.bordered)
                    Divider().frame(height: 30).padding(.horizontal, sizeClass == .regular ? 8 : 0)
                    Button { send(Dc192Midi.blackout) } label: { Text("Blackout").bold().lineLimit(1).minimumScaleFactor(0.6).frame(maxWidth: .infinity).layoutPriority(1) }
                        .buttonStyle(.borderedProminent).tint(Color(red: 0.77, green: 0.17, blue: 0.11))
                }
                .controlSize(.large)
            } footer: {
                Text("Blackout und Auto schalten um: noch einmal drücken hebt es auf. Nach dem Einschalten des Pults ist Blackout an und Auto aus. Ein Chase läuft nur mit „Auto“ von selbst weiter, das Tempo bestimmt der SPEED-Regler (bis 10 Minuten je Step).")
            }
            Section {
                grid(count: 8, cols: 8, colors: { state.image.isRecorded(Dc192Image.sceneIndex(bank: liveBank, scene: $0)) ? state.previewColors(Dc192Image.sceneIndex(bank: liveBank, scene: $0)) : [] }) { Dc192Midi.scene($0) }
            } header: { Text("Szenen · Bank \(liveBank + 1)") } footer: { Text("Die Farben zeigen den Stand in der App, für die zuletzt hier gewählte Bank.") }
            Section("Bänke") { grid(count: 30, cols: 10, chosen: liveBank, tapped: { liveBank = $0 }) { Dc192Midi.bank($0) } }
            Section("Chases") { grid(count: 12, cols: 6) { Dc192Midi.chase($0) } }
            Section {
                Picker("Ausgang", selection: $destName) {
                    Text("Bridge (DIN-MIDI am ESP32)").tag("")
                    ForEach(midi.destinations) { Text($0.name).tag($0.name) }
                }
                Stepper("Kanal \(channel)", value: $channel, in: 1...16)
                Button("MIDI-Geräte neu suchen", systemImage: "arrow.clockwise") { midi.refresh() }
                if destName.isEmpty && state.mode != .ble {
                    Text(live ? "Live-Modus aktiv: kurze Verzögerung, Bluetooth der Bridge pausiert."
                              : "Live-Modus nicht aktiv (braucht Bridge-Firmware 3.4 und keine verbundene Bluetooth-App).")
                        .font(.caption).foregroundStyle(.secondary)
                }
            } header: { Text("MIDI-Verbindung zum Pult") } footer: {
                Text("Das Pult nimmt MIDI am DIN-Eingang MIDI IN an, wenn der Schalter auf DMX steht. Ausgang: ein MIDI-Interface an MIDI IN des Pults oder die Bridge.")
            }
            Section {
                Picker("Eingang", selection: $sourceName) {
                    Text("(aus)").tag("")
                    ForEach(midi.sources) { Text($0.name).tag($0.name) }
                }
                .onChange(of: sourceName) { _, n in midi.listen(to: midi.sources.first { $0.name == n }) }
                ForEach(midi.log, id: \.self) { Text($0).font(.system(.caption, design: .monospaced)) }
            } header: { Text("MIDI-Monitor") } footer: {
                Text("Steht der Schalter auf MIDI, meldet das Pult über die hintere USB-Buchse („USB MIDI“, am iPad per USB-C-Adapter) jeden Tastendruck.")
            }
        }
        .navigationTitle("Live")
        .task(id: "\(destName)|\(state.host)|\(state.mode)|\(scenePhase == .active)") {
            live = false
            guard destName.isEmpty, scenePhase == .active else { return }
            while !Task.isCancelled {
                if !state.firmwareUpdating { live = await state.bridge.keepLive() }
                try? await Task.sleep(for: .seconds(live ? 5 : 1))
            }
            LiveLink.close()
        }
        .toolbar { ConsoleToolbar(state: state, undo: false) }
    }

    private func send(_ note: Int) { state.sendNote(note, channel: channel, midi: midi, destination: destination) }

    /// `cols` wide columns on the iPad, fewer (at least 44 pt wide) in narrow windows.
    private func grid(count: Int, cols: Int, chosen: Int? = nil, tapped: ((Int) -> Void)? = nil, colors: ((Int) -> [Color])? = nil,
                      note: @escaping (Int) -> Int) -> some View {
        LazyVGrid(columns: sizeClass == .regular ? Array(repeating: GridItem(.flexible(), spacing: 8), count: cols) : [GridItem(.adaptive(minimum: 44), spacing: 6)], spacing: 8) {
            ForEach(0..<count, id: \.self) { i in
                Button { send(note(i)); tapped?(i) } label: {
                    VStack(spacing: 4) {
                        Text("\(i + 1)")
                        if let colors {
                            let c = colors(i)
                            if c.isEmpty { Text("leer").font(.caption2).foregroundStyle(.secondary) } else { ColorChips(colors: c).frame(height: 10) }
                        }
                    }
                    .frame(maxWidth: .infinity, minHeight: 36)
                }
                .buttonStyle(.bordered)
                .tint(i == chosen ? .accentColor : nil)
                .background(i == chosen ? Color.accentColor.opacity(0.2) : .clear, in: .rect(cornerRadius: 8))
            }
        }
        .padding(.vertical, 4)
    }
}

// MARK: - Chases

struct ChasesView: View {
    @EnvironmentObject var state: AppState
    @State private var editMode = EditMode.inactive
    @State private var picked = Set<Int>()

    var body: some View {
        List(selection: editMode.isEditing ? $picked : nil) {
            Section {
                Text("Ein Chase ist eine Liste von Verweisen auf Szenen (höchstens 240 Steps). Tempo und Überblendung stellt man am Pult mit SPEED und FADE TIME ein, sie werden nicht gespeichert.")
                    .font(.callout).foregroundStyle(.secondary)
            }
            Section {
            ForEach(0..<Dc192Image.chases, id: \.self) { c in
                let steps = state.image.chaseSteps(c)
                NavigationLink(value: c) {
                    HStack(spacing: 12) {
                        Text("Chase \(c + 1)").bold().frame(width: 84, alignment: .leading)
                        // the first steps, one colour each
                        ColorChips(colors: steps.prefix(12).map { state.previewColors($0, limit: 1).first ?? .clear })
                            .frame(width: CGFloat(min(steps.count, 12)) * 14, height: 14)
                        Spacer(minLength: 0)
                        Text(state.chaseSummary(c)).foregroundStyle(.secondary)
                    }
                }
                .tag(c)
            }
            } header: {
                PickHeader(editing: editMode.isEditing, count: picked.count, noun: ("Chase", "Chases")) { toggle() }
            }
        }
        .navigationTitle("Chases")
        .navigationDestination(for: Int.self) { ChaseEditorView(chase: $0) }
        .environment(\.editMode, $editMode)
        .toolbar { ConsoleToolbar(state: state) }
        #if DEBUG
        .onAppear { if ProcessInfo.processInfo.environment["DC192_PAGE"] == "chases-pick" { editMode = .active; picked = [0, 2] } }
        #endif
        .safeAreaInset(edge: .bottom, spacing: 0) {
            if editMode.isEditing {
                PickBar(count: picked.count) { Button("Leeren", role: .destructive) { clear() } }
            }
        }
        .background { SelectionKeys(escape: { done() }, delete: { if editMode.isEditing { clear() } }).frame(width: 1, height: 1) }
    }

    private func toggle() { withAnimation { if editMode.isEditing { done() } else { editMode = .active } } }
    private func done() { editMode = .inactive; picked = [] }

    private func clear() {
        let full = picked.sorted().filter { !state.image.chaseSteps($0).isEmpty }
        guard !full.isEmpty else { state.notice = Notice(text: "Schon leer.", canUndo: false); return }
        var img = state.image
        for c in full { img.setChaseSteps(c, []) }
        state.newUndoStep()
        state.image = img
        state.notice = Notice(text: (full.count == 1 ? "Chase \(full[0] + 1) geleert." : "\(full.count) Chases geleert.") + " Die Szenen selbst bleiben erhalten.", canUndo: true)
        done()
    }
}

/// "3 ausgewählt" and the button that starts or ends selecting; the same on every list.
struct PickHeader: View {
    let editing: Bool
    let count: Int
    let noun: (String, String)
    let toggle: () -> Void

    var body: some View {
        HStack {
            Text(editing ? (count == 1 ? "1 \(noun.0) ausgewählt" : "\(count) \(noun.1) ausgewählt") : "")
            Spacer()
            Button(editing ? "Fertig" : "Auswählen", action: toggle).font(.body).textCase(nil)
        }
    }
}

/// The actions for what is selected, at the bottom like on the page "Alle Szenen".
struct PickBar<Actions: View>: View {
    let count: Int
    @ViewBuilder let actions: () -> Actions

    var body: some View {
        HStack(spacing: 10) { actions() }
            .buttonStyle(.bordered)
            .controlSize(.large)
            .disabled(count == 0)
            .frame(maxWidth: .infinity)
            .padding(10)
            .background(.bar)
    }
}

struct ChaseEditorView: View {
    @EnvironmentObject var state: AppState
    let chase: Int
    @State private var bank = 0
    @State private var editMode = EditMode.inactive
    @State private var pickedSteps = Set<Int>()

    private var steps: [Int] { state.image.chaseSteps(chase) }
    private var bankScenes: [Int] { (0..<Dc192Image.scenesPerBank).map { Dc192Image.sceneIndex(bank: bank, scene: $0) } }

    private func save(_ s: [Int]) { state.newUndoStep(); state.image.setChaseSteps(chase, s) }

    var body: some View {
        List(selection: editMode.isEditing ? $pickedSteps : nil) {
            Section("Szene antippen, um sie hinzuzufügen") {
                Picker("Bank", selection: $bank) {
                    ForEach(0..<Dc192Image.banks, id: \.self) { Text("Bank \($0 + 1)").tag($0) }
                }
                HStack(spacing: 6) {
                    ForEach(bankScenes, id: \.self) { s in
                        SceneTile(index: s, background: Color(uiColor: .tertiarySystemFill)) { state.addToChase(chase, [s]) }
                    }
                }
                Button("Ganze Bank hinzufügen") { state.addToChase(chase, bankScenes) }
            }
            Section {
                if steps.isEmpty {
                    Text("Noch keine Steps. Tippe oben auf eine Szene oder auf „Ganze Bank hinzufügen“. Szenen aus mehreren Bänken: „Alle Szenen“ → auswählen → „Zu Chase“.")
                        .foregroundStyle(.secondary)
                }
                ForEach(Array(steps.enumerated()), id: \.offset) { i, s in
                    HStack {
                        Text("\(i + 1).").foregroundStyle(.secondary).frame(width: 36, alignment: .trailing)
                        Text(Dc192Image.sceneName(s))
                        Spacer()
                        if state.image.isRecorded(s) {
                            ColorChips(colors: state.previewColors(s)).frame(width: 60, height: 14)
                        } else {
                            Text("Szene leer").italic().foregroundStyle(.secondary)
                        }
                        if !editMode.isEditing {
                            Button("Szene bearbeiten", systemImage: "pencil") { state.show(scene: s); state.openScene = true }
                                .labelStyle(.iconOnly).buttonStyle(.borderless).frame(minWidth: 44)
                        }
                    }
                    .tag(i)
                }
                .onMove { from, to in var s = steps; s.move(fromOffsets: from, toOffset: to); save(s) }
                .onDelete { idx in var s = steps; s.remove(atOffsets: idx); save(s); pickedSteps = [] }
            } header: {
                HStack {
                    Text(steps.count == 1 ? "1 Step" : "\(steps.count) Steps")
                    Spacer()
                    if editMode.isEditing && !pickedSteps.isEmpty {
                        Button(pickedSteps.count == 1 ? "1 entfernen" : "\(pickedSteps.count) entfernen", role: .destructive) { removePicked() }
                            .font(.body).textCase(nil)
                    }
                    if !steps.isEmpty {
                        Button(editMode.isEditing ? "Fertig" : "Auswählen") {
                            withAnimation { editMode = editMode.isEditing ? .inactive : .active; pickedSteps = [] }
                        }
                        .font(.body)
                        .textCase(nil)
                    }
                }
            }
            if !steps.isEmpty {
                Section { Button("Chase leeren", role: .destructive) { clear() } } footer: { Text("Die Szenen selbst bleiben erhalten. Abspielen: Seite „Live“ → Chase-Taste, dann „Auto“ einschalten; das Tempo kommt vom SPEED-Regler am Pult.") }
            }
        }
        .navigationTitle("Chase \(chase + 1)")
        .environment(\.editMode, $editMode)
        .background {
            SelectionKeys(escape: { editMode = .inactive; pickedSteps = [] }, delete: { if editMode.isEditing { removePicked() } }).frame(width: 1, height: 1)
        }
        .toolbar { ConsoleToolbar(state: state) }
    }

    private func removePicked() {
        guard !pickedSteps.isEmpty else { return }
        save(steps.enumerated().filter { !pickedSteps.contains($0.offset) }.map(\.element))
        state.notice = Notice(text: pickedSteps.count == 1 ? "1 Step entfernt." : "\(pickedSteps.count) Steps entfernt.", canUndo: true)
        pickedSteps = []
    }

    private func clear() {
        save([])
        editMode = .inactive
        state.notice = Notice(text: "Chase \(chase + 1) geleert.", canUndo: true)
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
            FirmwareSection()
            Section {
                NavigationLink("Bridge-Einstellungen") { BridgeSettingsView() }
                    .disabled(state.status == nil)
                NavigationLink("Diagnose") { DiagnosticsView() }
            } footer: {
                Text(state.status == nil ? "Die Bridge-Einstellungen öffnen sich, sobald die App mit der Bridge verbunden ist."
                     : "WLAN, Bluetooth, Namen, Passwörter, Sendepause, Baudrate und MIDI-Ausgang der Bridge.")
            }
        }
        .keyboardDoneButton()
        .navigationTitle("Bridge")
        .toolbar { ConsoleToolbar(state: state, undo: false) }
        .onAppear { if state.mode == .wifi { browser.start() } }
        .onDisappear { browser.stop(); state.ble.stopScan() }
        .onChange(of: state.mode) { _, m in
            if m == .wifi { state.ble.stopScan(); browser.start() } else { browser.stop() }
            Task { await state.autoConnect() }
        }
    }
}

/// Bridge firmware: versions and update over the current connection.
private struct FirmwareSection: View {
    @EnvironmentObject var state: AppState
    @State private var pending: FirmwareFile?
    @State private var picking = false

    var body: some View {
        Section {
            if state.firmwareUpdating {
                VStack(alignment: .leading, spacing: 8) {
                    Text(state.firmwareText)
                    ProgressView(value: state.firmwareProgress)
                }
            } else if let s = state.status {
                let bundled = FirmwareFile.bundled(s.boardKey)
                LabeledContent("In der Bridge", value: "\(s.fw) (\(s.board ?? "?"))")
                if let b = bundled { LabeledContent("In dieser App", value: b.version) }
                if s.ota != true {
                    Text("Diese Firmware kann sich noch nicht selbst aktualisieren. Einmal per USB-Kabel flashen (Hilfe → Bridge-Firmware), danach geht jedes weitere Update hier.")
                        .font(.footnote).foregroundStyle(.secondary)
                } else {
                    if let b = bundled {
                        let c = FirmwareFile.compare(b.version, s.fw)
                        Button(c > 0 ? "Auf \(b.version) aktualisieren" : "Erneut aufspielen") { pending = b }
                            .disabled(c < 0)
                        if c < 0 { Text("Die Bridge hat eine neuere Firmware als diese App.").font(.footnote).foregroundStyle(.secondary) }
                    }
                    Button("Andere Datei …") { picking = true }
                }
            } else {
                Text("Nicht verbunden. Sobald die App mit der Bridge verbunden ist, steht hier ihre Firmware-Version.").foregroundStyle(.secondary)
            }
        } header: { Text("Firmware") }
        .fileImporter(isPresented: $picking, allowedContentTypes: [.data]) { result in
            guard case let .success(url) = result else { return }
            let ok = url.startAccessingSecurityScopedResource()
            defer { if ok { url.stopAccessingSecurityScopedResource() } }
            do {
                let fw = try FirmwareFile.parse([UInt8](try Data(contentsOf: url)), source: url.lastPathComponent)
                pending = fw
            } catch {
                state.message = error.localizedDescription
            }
        }
        .alert(pending.map { "Firmware \($0.version) aufspielen?" } ?? "", isPresented: Binding(get: { pending != nil }, set: { if !$0 { pending = nil } })) {
            Button("Aktualisieren") {
                guard let fw = pending else { return }
                pending = nil
                start(fw)
            }
            Button("Abbrechen", role: .cancel) { pending = nil }
        } message: {
            Text(confirmText)
        }
    }

    private var confirmText: String {
        guard let fw = pending, let s = state.status else { return "" }
        let duration = state.mode == .ble ? "2 bis 4 Minuten" : "etwa 20 Sekunden"
        let older = FirmwareFile.compare(fw.version, s.fw) < 0 ? " Achtung: \(fw.version) ist älter als die jetzige Version." : ""
        return "Die Bridge (\(s.board ?? "?"), jetzt \(s.fw)) wird per \(state.mode.rawValue) aktualisiert und startet danach neu. Das dauert \(duration).\(older) Die App dabei geöffnet lassen und die Bridge nicht ausstecken. Die Einstellungen bleiben erhalten; bricht die Übertragung ab, läuft die bisherige Firmware weiter."
    }

    private func start(_ fw: FirmwareFile) {
        guard let s = state.status else { return }
        guard fw.board == s.boardKey else {
            state.message = "Die Datei ist für \(FirmwareFile.boardName(fw.board)), die Bridge ist ein \(FirmwareFile.boardName(s.boardKey))."
            return
        }
        Task {
            UIApplication.shared.isIdleTimerDisabled = true
            await state.updateFirmware(fw)
            UIApplication.shared.isIdleTimerDisabled = false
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
            state.message = "Die Bridge ist neu gestartet. Automatisch wiederverbinden hat nicht geklappt – bitte unter „Pult“ → „Bridge“ neu verbinden."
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
        .safeAreaInset(edge: .top) {
            HStack(spacing: 10) {
                Button("Aktualisieren") { Task { await load() } }.disabled(loading)
                Button("Kopieren") { UIPasteboard.general.string = fullText; state.message = "Diagnose kopiert." }
                ShareLink("Teilen", item: fullText)
                if loading { ProgressView() }
                Spacer(minLength: 0)
            }
            .buttonStyle(.bordered)
            .padding(.horizontal)
            .padding(.vertical, 8)
            .background(.bar)
        }
        .navigationTitle("Diagnose")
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
    @EnvironmentObject var state: AppState
    private let sections: [(title: String, steps: [String])] = [
        ("Pult lesen", [
            "Schalter auf DMX, Pult aus.",
            "FIXTURE 2 + FIXTURE 3 + SCENE 1 halten und einschalten – „rEAd“ erscheint.",
            "Oben rechts auf jeder Seite: „Lesen/Senden“ → „Vom Pult lesen“.",
            "SCENE 7 + SCENE 8 einmal zusammen drücken und warten, bis „101“ erscheint (etwa 40 Sekunden).",
        ]),
        ("Pult schreiben", [
            "Oben rechts „Lesen/Senden“ → „An Pult senden“. Die App zeigt dir die Schritte am Pult.",
            "Schalter auf DMX, Pult aus. FIXTURE 2 + FIXTURE 3 + SCENE 2 halten und einschalten – „rEAd“ blinkt.",
            "„Jetzt senden“ tippen. Das Pult zeigt „reCe“, dann „101“.",
            "Pult aus- und wieder einschalten.",
        ]),
    ]

    var body: some View {
        List {
            Section {
                Text("Die vordere „USB PORT“-Buchse des Botex DC-192 ist eine RS-485-Datenleitung. Über sie gibt das Pult seinen kompletten Speicher (240 Szenen, 12 Chases, Einstellungen) aus und nimmt ihn wieder an. Die Bridge (ESP32-C3 oder ESP32-S3) steckt dort und reicht die Daten per Bluetooth oder WLAN an diese App weiter.")
            }
            ForEach(sections, id: \.title) { sec in
                Section(sec.title) {
                    ForEach(Array(sec.steps.enumerated()), id: \.offset) { i, step in
                        HStack(alignment: .firstTextBaseline, spacing: 12) {
                            Text("\(i + 1)").font(.body.monospacedDigit().weight(.semibold)).foregroundStyle(.tint)
                            Text(step)
                        }
                    }
                }
            }
            Section("Mehreres auf einmal") {
                Text("Bei Chases, Steps und Geräten zeigt „Auswählen“ Kreise vor den Zeilen. Dann kannst du mehrere auf einmal leeren, entfernen oder löschen, „Rückgängig“ nimmt es zurück. Mit Tastatur: Umschalt- oder Cmd-Klick, Entf und Esc.")
            }
            Section("Geräte") {
                Text("Unter „Geräte“ legst du jedes Gerät mit Namen, DMX-Startadresse und Kanalbelegung an (z. B. Helligkeit, Rot, Grün, Blau, Strobe). Die Szenen-Seite zeigt dann pro Gerät Farbwähler und Regler. Einzelne Kanäle sind bei jedem Gerät unter „Einzelne Kanäle“ erreichbar.")
                Text("Außer Farben gibt es „Regler“ (0–255) mit eigenem Namen wie „Pan“, „Schalter (an/aus)“ mit je einem DMX-Wert für An und Aus (z. B. Nebel) und „Auswahl (feste Werte)“ mit benannten Werten aus dem Handbuch. Sie stehen direkt auf der Gerätekarte.")
                Text("Kombinierte Geräte wie eine Nebelmaschine mit Licht setzt du mit „Baustein anhängen“ zusammen; nach links wischen entfernt einen Kanal. Ein neues Gerät übernimmt die Belegung des zuletzt bearbeiteten.")
                Text("Mehrteilige Geräte wie eine Multibar (ein DMX-Anschluss, mehrere Scheinwerfer, gemeinsamer Speed-Regler): „Mehrteiliges Gerät hinzufügen“ legt jedes Teil als eigenes Gerät an und die gemeinsamen Kanäle als Gerät „Steuerung“, alle in einer Gruppe. In den Szenen stehen sie zusammen in einer Karte. Über „Gruppe“ im Gerät fasst du auch vorhandene Geräte zusammen.")
            }
            Section("Szenen") {
                Text("30 Bänke × 8 Szenen mit je 192 DMX-Kanälen. Unter jeder Nummer siehst du die Farben der Szene oder „leer“. „Leeren“ macht die ganze Szene wieder leer. Ein orangefarbener Punkt an „Lesen/Senden“ heißt: Du hast Änderungen, die noch nicht am Pult sind. Die App speichert automatisch; jede gelesene Sicherung liegt in der Dateien-App unter „DC-192“.")
            }
            Section("Mehrere Szenen auf einmal") {
                Text("„Alle Szenen“ zeigt alle 30 Bänke untereinander. Antippen öffnet eine Szene. Mit „Auswählen“ markierst du einzelne Szenen oder ganze Bänke und leerst oder kopierst sie zusammen oder fügst sie zu einem Chase hinzu. Schneller geht es wie in der Fotos-App: mit zwei Fingern über die Szenen streichen. Beginnst du auf einer ausgewählten Szene, hebt das Streichen die Auswahl auf. Mit Maus oder Trackpad: ziehen, Umschalt+Klick oder Cmd+Klick, Rechtsklick für alle Befehle. Mit Tastatur: Cmd+A alle belegten, Cmd+C kopieren, Cmd+V einfügen, Löschtaste leeren, Esc beenden. Nach dem Kopieren tippst du auf die Szene, ab der eingefügt werden soll.")
                Text("Der Pfeil oben links nimmt die letzten Änderungen an Szenen, Chases, Geräten und Pult-Einstellungen zurück, bis die App beendet wird.")
            }
            Section("Pult-Einstellungen") {
                Text("Auf der Seite „Pult“ stehen MIDI-Kanal, Wirkung von FADE TIME und die Joystick-Zuordnung. Sie gelten am Pult erst nach „An Pult senden“. Nach dem Lesen und Senden übernimmt die Live-Seite den MIDI-Kanal des Pults.")
                Text("„Letzten Pult-Stand aus der Bridge laden“ holt, was zuletzt gelesen oder gesendet wurde, ohne das Pult in den Lesemodus zu bringen.")
                Text("„Neu anfangen“ leert Szenen und Chases in der App, auf Wunsch auch Geräte und Pult-Einstellungen. Vorher legt die App in „Dateien“ unter „DC-192“ eine Sicherung an. Das Pult wird erst leer, wenn du danach „An Pult senden“ wählst.")
            }
            Section("KI-Zugriff") {
                Text("Ein KI-Programm auf deinem Computer kann hier Szenen erstellen, wenn es MCP über HTTP unterstützt. Einrichten: „Pult“ → „KI-Zugriff“ einschalten und Adresse und Schlüssel im KI-Programm eintragen. iPad und Computer müssen im selben WLAN sein, und diese App muss geöffnet bleiben.")
                Text("Die KI ändert nur den Stand in dieser App, und du kannst jede Änderung zurücknehmen. Das Senden an das Pult bestätigst du immer selbst. Was die KI liest (Geräte, Szenen, Einstellungen), geht an den Anbieter deines KI-Programms.")
            }
            Section("Bridge-Firmware") {
                Text("Die App bringt die passende Bridge-Firmware mit. Unter „Pult“ → „Bridge“ → „Firmware“ siehst du, welche Version in der Bridge läuft, und spielst die neue per WLAN (etwa 20 Sekunden) oder Bluetooth (2 bis 4 Minuten) auf. Danach startet die Bridge neu und die App verbindet sich wieder; die Einstellungen bleiben erhalten.")
                Text("Bricht die Übertragung ab, läuft die bisherige Firmware weiter. Firmware vor 3.3 kann sich noch nicht selbst aktualisieren: einmal per USB-Kabel am PC flashen (Anleitung in der Hilfe der Windows-App).")
            }
            Section("Live-Steuerung (MIDI)") {
                Text("Noten 0–11: Chase 1–12, 12–19: Szene 1–8, 20–49: Bank 1–30, 50 Audio, 51 Auto, 52 Blackout. Das Pult hört nur am DIN-Eingang MIDI IN (Schalter auf DMX). Die hintere USB-Buchse meldet im MIDI-Betrieb die Tastendrücke.")
            }
        }
        .navigationTitle("Hilfe")
        .toolbar { ConsoleToolbar(state: state, undo: false) }
    }
}
