import SwiftUI
import UniformTypeIdentifiers

// MARK: - Reading and sending, on every page

/// The only button in the top right corner, the same on every page. Everything that concerns just one page is on that page.
struct ConsoleToolbar: ToolbarContent {
    @ObservedObject var state: AppState
    /// On pages that edit scenes, chases, devices or settings.
    var undo = true

    var body: some ToolbarContent {
        if undo {
            ToolbarItemGroup(placement: .topBarLeading) {
                Button("Rückgängig", systemImage: "arrow.uturn.backward") { state.undo() }
                    .disabled(!state.canUndo).keyboardShortcut("z")
                if state.canRedo {
                    Button("Wiederholen", systemImage: "arrow.uturn.forward") { state.redo() }
                        .keyboardShortcut("z", modifiers: [.command, .shift])
                }
            }
        }
        ToolbarItem(placement: .primaryAction) {
            Button { state.openConnection = true } label: {
                Label(state.status == nil ? "Keine Bridge" : "Bridge verbunden", systemImage: state.status == nil ? "wifi.exclamationmark" : "wifi")
                    .labelStyle(.titleAndIcon)
            }
            .tint(state.status == nil ? .orange : nil)
        }
        ToolbarItem(placement: .primaryAction) {
            Menu {
                Section(state.syncState.text) {
                    Button("Vom Pult lesen", systemImage: "arrow.down.circle") { state.requestRead() }
                    Button("An Pult senden", systemImage: "arrow.up.circle") { state.requestSend() }
                }
            } label: {
                HStack(spacing: 6) {
                    if state.syncState == .changed { Circle().fill(.orange).frame(width: 9, height: 9) }
                    Text("Lesen/Senden")
                }
            }
            .accessibilityLabel(state.syncState == .changed ? "Lesen/Senden, Änderungen noch nicht am Pult" : "Lesen/Senden")
        }
    }
}

extension AppState.SyncState {
    var text: String {
        switch self {
        case .unknown: return "Noch nicht mit dem Pult abgeglichen"
        case .same: return "Zuletzt gelesener oder gesendeter Stand"
        case .changed: return "Änderungen noch nicht am Pult"
        }
    }
}

/// Dialogs for the console. Each sits on its own empty view: several of them on one view do not all work,
/// and pages with file dialogs of their own (devices) stay independent.
struct ConsoleDialogs: View {
    @EnvironmentObject var state: AppState

    var body: some View {
        ZStack {
            Color.clear
                .fileImporter(isPresented: $state.importingFile, allowedContentTypes: [.data]) { state.importFile($0) }
            Color.clear
                .fileExporter(isPresented: $state.exportingFile, document: BinDocument(bytes: state.image.data), contentType: .data,
                              defaultFilename: "dc192.bin") { _ in }
            Color.clear
                .alert("Stand in der App ersetzen?", isPresented: $state.confirmRead) {
                    Button("Trotzdem lesen", role: .destructive) { state.readFromConsole() }
                    Button("Abbrechen", role: .cancel) { }
                } message: {
                    Text("In dieser App sind Szenen, die vielleicht noch nicht am Pult sind. Das Lesen ersetzt sie. Wenn du sie behalten willst, sichere sie vorher unter „Pult“ → „Als Datei sichern“.")
                }
            Color.clear
                .alert("Keine Verbindung zur Bridge", isPresented: $state.noBridge) {
                    Button("Verbindung öffnen") { state.openConnection = true }
                    Button("Abbrechen", role: .cancel) { }
                } message: {
                    Text("Lesen und Senden laufen über die Bridge im Pult. Sie hat nur Strom, wenn das Pult eingeschaltet ist.\n\n\(state.statusError ?? "")")
                }
            Color.clear
                .alert("Neu anfangen?", isPresented: $state.confirmReset) {
                    Button("Szenen und Chases leeren", role: .destructive) { state.startOver(everything: false) }
                    Button("Alles leeren, auch Geräte", role: .destructive) { state.startOver(everything: true) }
                    Button("Abbrechen", role: .cancel) { }
                } message: {
                    Text("„Alles leeren“ setzt auch die Pult-Einstellungen zurück. Die App sichert vorher den jetzigen Stand. Am Pult ändert sich nichts, bis du „An Pult senden“ wählst. Die Verbindung zur Bridge bleibt eingerichtet.")
                }
            Color.clear
                .alert("Letzten Pult-Stand laden?", isPresented: $state.confirmLoadBridge) {
                    Button("Laden") { state.loadFromBridge() }
                    Button("Abbrechen", role: .cancel) { }
                } message: {
                    Text("Die Bridge hebt den zuletzt gelesenen oder gesendeten Pult-Stand auf. Er ersetzt den Stand in dieser App. Änderungen, die du seitdem direkt am Pult gemacht hast, sind darin nicht enthalten.")
                }
        }
    }
}

/// One sheet for the whole way: prepare the console, then watch the transfer.
struct ConsoleSheet: View {
    @EnvironmentObject var state: AppState

    var body: some View {
        if state.transferRunning {
            StepsSheet(title: state.transferTitle, steps: state.transferSteps) {
                ProgressView(value: state.transferProgress)
                Text(state.transferStatus).foregroundStyle(.secondary)
            } actions: {
                Button("Abbrechen", role: .cancel) { state.cancelTransfer() }
                    .buttonStyle(.bordered).controlSize(.large)
            }
            .interactiveDismissDisabled()
        } else {
            StepsSheet(title: "An Pult senden", steps: [
                "Schalter MIDI/DMX auf DMX, Pult ausschalten.",
                "FIXTURE 2 + FIXTURE 3 + SCENE 2 gedrückt halten und einschalten. Im Display blinkt „rEAd“.",
                "Hier auf „Jetzt senden“ tippen.",
            ], warning: (state.status == nil ? "Keine Bridge verbunden. Verbinde sie zuerst unter „Pult“ → „Bridge“. " : "")
                + (state.syncState == .unknown ? "Dieser Stand wurde noch nie vom Pult gelesen: was jetzt im Pult ist, geht verloren. Lies es vorher, wenn du es behalten willst. " : "")
                + (state.image.isEmpty ? "In der App sind keine Szenen und Chases. Danach ist auch das Pult leer. " : "") + "Ersetzt den ganzen Speicher des Pults: alle Szenen, Chases und Einstellungen. Das Pult hört danach auf MIDI-Kanal \(state.image.midiChannel).") {
                EmptyView()
            } actions: {
                Button("Abbrechen", role: .cancel) { state.confirmSend = false }.buttonStyle(.bordered).controlSize(.large)
                if state.syncState == .unknown && state.status != nil {
                    Button("Erst lesen") { state.confirmSend = false; state.requestRead() }.buttonStyle(.bordered).controlSize(.large)
                }
                Button("Jetzt senden") { state.sendToConsole(); state.confirmSend = false }.mainAction().controlSize(.large)
                    .disabled(state.status == nil)
            }
        }
    }
}

/// The buttons stay in view at the bottom, however little room there is for the steps.
private struct StepsSheet<Content: View, Actions: View>: View {
    @Environment(\.horizontalSizeClass) private var sizeClass
    let title: String
    let steps: [String]
    var warning: String? = nil
    @ViewBuilder let content: Content
    @ViewBuilder let actions: Actions

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                Text(title).font(.title2.bold())
                // before the steps: on small screens the end of the list is below the edge
                if let warning {
                    Label(warning, systemImage: "exclamationmark.triangle.fill").symbolRenderingMode(.multicolor)
                }
                ForEach(Array(steps.enumerated()), id: \.offset) { i, s in
                    HStack(alignment: .firstTextBaseline, spacing: 12) {
                        if steps.count > 1 { Text("\(i + 1)").font(.title3.monospacedDigit().bold()).foregroundStyle(.tint) }
                        Text(s).fixedSize(horizontal: false, vertical: true)
                    }
                }
                content
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(28)
        }
        .safeAreaInset(edge: .bottom) {
            HStack(spacing: 12) { actions }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, 28).padding(.vertical, 14)
                .background(.bar)
        }
        .presentationDetents(steps.count > 1 && sizeClass == .compact ? [.large] : [.medium, .large])   // all steps in view
    }
}

// MARK: - Page "Pult"

enum ConsoleRoute: Hashable { case connection, joystick, ai, help }

/// Everything around the console in one place: connection, reading and sending, backups, settings.
struct ConsoleView: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var access: McpAccess

    var body: some View {
        Form {
            Section {
                NavigationLink(value: ConsoleRoute.connection) {
                    LabeledContent {
                        Text(state.status != nil ? "verbunden" : state.reconnecting ? "verbinde …" : "nicht verbunden")
                    } label: {
                        Label { Text("Bridge") } icon: {
                            Image(systemName: "antenna.radiowaves.left.and.right").foregroundStyle(state.status != nil ? .green : .orange)
                        }
                    }
                }
                Label { Text(state.syncState.text) } icon: { syncIcon }
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 12) { transferButtons }
                    VStack(spacing: 10) { transferButtons }
                }
                .padding(.vertical, 4)
            } footer: {
                Text("Was du in der App änderst, gilt erst nach „An Pult senden“. Das Senden ersetzt den ganzen Pult-Speicher. Lies deshalb zuerst das Pult.")
            }
            Section {
                Button("Als Datei sichern", systemImage: "square.and.arrow.up") { state.exportingFile = true }
                Button("Datei öffnen", systemImage: "folder") { state.importingFile = true }
                Button("Letzten Pult-Stand aus der Bridge laden", systemImage: "clock.arrow.circlepath") { state.requestLoadBridge() }
            } header: {
                Text("Sicherung")
            } footer: {
                Text("Bei jedem Lesen legt die App außerdem eine Sicherung in der App „Dateien“ unter „DC-192“ ab.")
            }
            Section {
                Picker("MIDI-Kanal", selection: $state.image.midiChannel) {
                    ForEach(1...16, id: \.self) { Text("\($0)").tag($0) }
                }
                Picker("FADE TIME wirkt auf", selection: $state.image.fadeAll) {
                    Text("alle Kanäle (ALL)").tag(true)
                    Text("nur Pan und Tilt (ONLY)").tag(false)
                }
                NavigationLink("Joystick", value: ConsoleRoute.joystick)
            } header: {
                Text("Pult-Einstellungen")
            } footer: {
                Text("Sie gehören zum Pult-Speicher und gelten erst nach dem Senden.")
            }
            Section {
                Button("Neu anfangen", systemImage: "trash", role: .destructive) { state.confirmReset = true }.foregroundStyle(.red)
            } footer: {
                Text("Leert Szenen und Chases in der App, auf Wunsch auch Geräte und Pult-Einstellungen. Vorher wird alles gesichert.")
            }
            Section {
                NavigationLink(value: ConsoleRoute.ai) {
                    LabeledContent { Text(access.enabled ? "ein" : "aus") } label: { Label("KI-Zugriff", systemImage: "sparkles") }
                }
                NavigationLink(value: ConsoleRoute.help) { Label("Hilfe", systemImage: "questionmark.circle") }
            }
        }
        .navigationTitle("Pult")
        .toolbar { ConsoleToolbar(state: state) }
        .navigationDestination(for: ConsoleRoute.self) { r in
            switch r {
            case .connection: ConnectionView()
            case .joystick: JoystickListView()
            case .ai: McpView()
            case .help: HelpView()
            }
        }
    }

    @ViewBuilder private var syncIcon: some View {
        switch state.syncState {
        case .same: Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
        case .changed: Image(systemName: "exclamationmark.circle.fill").foregroundStyle(.orange)
        case .unknown: Image(systemName: "questionmark.circle").foregroundStyle(.secondary)
        }
    }

    /// Not a Label: in a list its icon takes the tint colour and vanishes on the filled button.
    private func transferLabel(_ text: String, _ icon: String) -> some View {
        HStack(spacing: 8) { Image(systemName: icon); Text(text).lineLimit(1) }.frame(maxWidth: .infinity)
    }

    @ViewBuilder private var transferButtons: some View {
        // the filled button is the next sensible step: read first, send once there are changes
        let read = Button { state.requestRead() } label: { transferLabel("Vom Pult lesen", "arrow.down.circle") }
        let send = Button { state.requestSend() } label: { transferLabel("An Pult senden", "arrow.up.circle") }
        if state.syncState == .unknown { read.mainAction().controlSize(.large) } else { read.buttonStyle(.bordered).controlSize(.large) }
        if state.syncState == .changed { send.mainAction().controlSize(.large) } else { send.buttonStyle(.bordered).controlSize(.large) }
    }
}

// MARK: - Joystick

struct JoystickListView: View {
    @EnvironmentObject var state: AppState
    @State private var confirmClear = false

    var body: some View {
        Form {
            Section {
                ForEach(0..<Dc192Image.fixtures, id: \.self) { f in
                    NavigationLink { JoystickView(fixture: f) } label: {
                        LabeledContent("FIXTURE \(f + 1)", value: summary(f))
                    }
                }
            } footer: {
                Text("Welche Kanäle der Joystick bewegt, je FIXTURE-Taste am Pult.")
            }
            Section {
                Button("Alle Zuordnungen löschen", role: .destructive) { confirmClear = true }
            }
        }
        .navigationTitle("Joystick")
        .toolbar { ConsoleToolbar(state: state) }
        .alert("Alle Joystick-Zuordnungen löschen?", isPresented: $confirmClear) {
            Button("Löschen", role: .destructive) {
                var img = state.image
                for f in 0..<Dc192Image.fixtures { img.clearJoystick(f) }
                state.image = img
            }
            Button("Abbrechen", role: .cancel) { }
        }
    }

    private func summary(_ f: Int) -> String {
        let parts = Dc192Image.JoystickAxis.allCases.compactMap { axis -> String? in
            let a = state.image.joystick(f, axis)
            if a.coarse == 0 && a.fine == 0 { return nil }
            var s = axis.rawValue
            if a.coarse > 0 { s += " \(a.coarse)" }
            if a.fine > 0 { s += " fein \(a.fine)" }
            return a.reverse ? s + " umgekehrt" : s
        }
        return parts.isEmpty ? "–" : parts.joined(separator: " · ")
    }
}

struct JoystickView: View {
    @EnvironmentObject var state: AppState
    let fixture: Int

    var body: some View {
        Form {
            ForEach(Dc192Image.JoystickAxis.allCases) { axis in
                let a = state.image.joystick(fixture, axis)
                Section {
                    channelPicker("Kanal", binding(axis, \.coarse))
                    channelPicker("Feinkanal (16 Bit)", binding(axis, \.fine))
                    Toggle("Umgekehrt", isOn: binding(axis, \.reverse))
                        .disabled(a.coarse == 0 && a.fine == 0)
                } header: {
                    Text(axis.rawValue)
                } footer: {
                    if state.image.hasBothDirections(fixture, axis) {
                        Text("Am Pult ist zusätzlich eine umgekehrte Zuordnung gespeichert. Wenn du hier etwas änderst, entfällt sie.")
                    }
                }
            }
        }
        .navigationTitle("FIXTURE \(fixture + 1)")
        .toolbar { ConsoleToolbar(state: state) }
    }

    private func channelPicker(_ title: String, _ value: Binding<Int>) -> some View {
        Picker(title, selection: value) {
            Text("–").tag(0)
            ForEach(1...Dc192Image.channelsPerFixture, id: \.self) { c in
                Text("\(c) (DMX \(fixture * Dc192Image.channelsPerFixture + c))").tag(c)
            }
        }
    }

    private func binding<T>(_ axis: Dc192Image.JoystickAxis, _ key: WritableKeyPath<Dc192Image.JoystickAssignment, T>) -> Binding<T> {
        Binding(get: { state.image.joystick(fixture, axis)[keyPath: key] }, set: { v in
            var a = state.image.joystick(fixture, axis)
            a[keyPath: key] = v
            state.image.setJoystick(fixture, axis, a)
        })
    }
}

/// Filled button. In dark mode the accent colour is a bright orange, on which only dark text is readable.
private struct MainAction: ViewModifier {
    @Environment(\.colorScheme) private var scheme
    @Environment(\.isEnabled) private var enabled
    func body(content: Content) -> some View {
        content.buttonStyle(.borderedProminent)
            .foregroundStyle(!enabled ? Color.secondary : scheme == .dark ? Color.black : Color.white)
    }
}

extension View {
    func mainAction() -> some View { modifier(MainAction()) }
}
