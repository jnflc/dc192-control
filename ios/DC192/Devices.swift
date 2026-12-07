import SwiftUI
import UniformTypeIdentifiers

/// A lamp or other DMX device: name, start address and channel layout. Stored in the app only –
/// the console just has 192 channels per scene.
struct Device: Codable, Identifiable, Hashable {
    static let maxChannels = 32

    var id = UUID()
    var name: String
    /// First DMX channel, 1…192.
    var address: Int
    var channels: Int
    /// One letter per channel (see FixtureProfile), trailing "other" channels left out.
    var code: String

    var base: Int { address - 1 }
    var lastAddress: Int { address + channels - 1 }
    var roles: [ChannelRole] { FixtureProfile.parse(code, count: channels) }
    var typeName: String { FixtureProfile.presetName(code) }
    var channelText: String { channels == 1 ? "DMX \(address)" : "DMX \(address)–\(lastAddress)" }

    func overlaps(_ o: Device) -> Bool { o.id != id && address <= o.lastAddress && o.address <= lastAddress }

    mutating func clamp() {
        channels = min(max(channels, 1), Device.maxChannels)
        address = min(max(address, 1), Dc192Image.channels - channels + 1)
    }

    /// Lowest start address where `channels` channels are still free (1 if none).
    static func freeAddress(in list: [Device], channels: Int) -> Int {
        let used = Set(list.flatMap { $0.base..<($0.base + $0.channels) })
        for a in 0...(Dc192Image.channels - channels) where !(a..<(a + channels)).contains(where: used.contains) { return a + 1 }
        return 1
    }

    static func new(in list: [Device]) -> Device {
        let code = "DRGBS"
        return Device(name: "Gerät \(list.count + 1)", address: freeAddress(in: list, channels: code.count), channels: code.count, code: code)
    }

    static func load(legacyProfiles: [String]?) -> [Device] {
        if let data = UserDefaults.standard.data(forKey: "devices"),
           let list = try? JSONDecoder().decode([Device].self, from: data) { return list }
        // Up to v1.6 the app had 12 fixed 16-channel slots with a channel code each.
        var list: [Device] = []
        for (f, code) in (legacyProfiles ?? []).prefix(Dc192Image.fixtures).enumerated() {
            let n = FixtureProfile.normalize(code)
            if !n.isEmpty { list.append(Device(name: "Gerät \(f + 1)", address: f * 16 + 1, channels: n.count, code: n)) }
        }
        return list
    }

    static func save(_ list: [Device]) {
        UserDefaults.standard.set(try? JSONEncoder().encode(list), forKey: "devices")
    }

    /// Distinct colour per device for the channel map.
    static func tint(_ index: Int) -> Color {
        Color(hue: Double(index * 7 % 12) / 12, saturation: 0.55, brightness: 0.9)
    }
}

/// Export file shared with the Windows app ("dc192-geraete.json").
struct DeviceFile: Codable {
    var format = "dc192-devices"
    var version = 1
    var devices: [Device]

    static func decode(_ data: Data) throws -> [Device] {
        let list = (try? JSONDecoder().decode(DeviceFile.self, from: data).devices) ?? (try JSONDecoder().decode([Device].self, from: data))
        guard !list.isEmpty else { throw CocoaError(.fileReadCorruptFile) }
        return list.map { d in
            var d = d
            if d.name.trimmingCharacters(in: .whitespaces).isEmpty { d.name = "Gerät" }
            d.code = FixtureProfile.normalize(d.code)
            d.clamp()
            return d
        }
    }
}

struct DeviceListDocument: FileDocument {
    static var readableContentTypes: [UTType] { [.json] }
    var devices: [Device]

    init(devices: [Device]) { self.devices = devices }

    init(configuration: ReadConfiguration) throws {
        guard let data = configuration.file.regularFileContents else { throw CocoaError(.fileReadCorruptFile) }
        devices = try DeviceFile.decode(data)
    }

    func fileWrapper(configuration: WriteConfiguration) throws -> FileWrapper {
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        return FileWrapper(regularFileWithContents: try e.encode(DeviceFile(devices: devices)))
    }
}

struct DeviceEditTarget: Identifiable {
    let id = UUID()
    let device: Device
    let isNew: Bool
}

// MARK: - Device list

struct DevicesView: View {
    @EnvironmentObject var state: AppState
    @State private var editTarget: DeviceEditTarget?
    @State private var exporting = false
    @State private var importing = false
    @State private var imported: [Device] = []
    @State private var askImport = false

    var body: some View {
        List {
            if state.devices.isEmpty {
                ContentUnavailableView {
                    Label("Noch keine Geräte", systemImage: "lightbulb.2")
                } description: {
                    Text("Lege deine Scheinwerfer an: Name, DMX-Startadresse und welche Kanäle was bedeuten. Danach stellst du unter „Szenen“ Farbe und Helligkeit ein statt einzelner Kanäle. Eine Geräteliste aus der Windows-App übernimmst du über „Teilen“ → „Importieren“.")
                } actions: {
                    Button("Gerät hinzufügen") { add() }.buttonStyle(.borderedProminent)
                }
            } else {
                Section {
                    ForEach(Array(state.devices.enumerated()), id: \.element.id) { i, d in
                        Button { editTarget = DeviceEditTarget(device: d, isNew: false) } label: { row(d, index: i) }
                            .foregroundStyle(.primary)
                    }
                    .onDelete { state.devices.remove(atOffsets: $0) }
                } footer: {
                    Text("Wischen zum Löschen. Die Geräte gelten für alle Szenen; die Werte selbst liegen im Pult-Speicher.")
                }
            }
            Section {
                ChannelMap()
            } header: {
                Text("Belegung")
            } footer: {
                Text("Eine Zeile entspricht einer FIXTURE-Taste am Pult (je 16 Kanäle). Geräte dürfen über die Grenze gehen.")
            }
        }
        .navigationTitle("Geräte")
        .toolbar {
            ToolbarItem(placement: .primaryAction) {
                Button { add() } label: { Label("Gerät hinzufügen", systemImage: "plus") }
            }
            ToolbarItem(placement: .primaryAction) {
                Menu {
                    Button("Importieren", systemImage: "square.and.arrow.down") { importing = true }
                    Button("Exportieren", systemImage: "square.and.arrow.up") { exporting = true }
                        .disabled(state.devices.isEmpty)
                } label: { Label("Teilen", systemImage: "arrow.up.arrow.down") }
            }
            if !state.devices.isEmpty {
                ToolbarItem(placement: .secondaryAction) { EditButton() }
            }
        }
        .sheet(item: $editTarget) { t in
            DeviceEditor(draft: t.device, isNew: t.isNew).environmentObject(state)
        }
        .fileExporter(isPresented: $exporting, document: DeviceListDocument(devices: state.devices), contentType: .json,
                      defaultFilename: "dc192-geraete") { result in
            if case .success = result { state.message = "\(state.devices.count) Geräte exportiert. In der Windows-App unter „Geräte“ → „Importieren“ öffnen." }
        }
        .fileImporter(isPresented: $importing, allowedContentTypes: [.json]) { result in
            guard case let .success(url) = result else { return }
            let ok = url.startAccessingSecurityScopedResource()
            defer { if ok { url.stopAccessingSecurityScopedResource() } }
            do {
                imported = try DeviceFile.decode(try Data(contentsOf: url))
                if state.devices.isEmpty { applyImport(replace: true) } else { askImport = true }
            } catch {
                state.message = "Die Datei ist keine DC-192-Geräteliste."
            }
        }
        .confirmationDialog("\(imported.count) Geräte importieren", isPresented: $askImport, titleVisibility: .visible) {
            Button("Vorhandene ersetzen", role: .destructive) { applyImport(replace: true) }
            Button("Hinzufügen") { applyImport(replace: false) }
        } message: {
            Text("Die App hat schon \(state.devices.count) Geräte.")
        }
    }

    private func applyImport(replace: Bool) {
        var list = replace ? [] : state.devices
        for var d in imported {
            if list.contains(where: { $0.id == d.id }) { d.id = UUID() }
            list.append(d)
        }
        list.sort { $0.address < $1.address }
        state.devices = list
        state.message = "\(imported.count) Geräte importiert."
        imported = []
    }

    private func add() { editTarget = DeviceEditTarget(device: .new(in: state.devices), isNew: true) }

    private func row(_ d: Device, index: Int) -> some View {
        HStack(spacing: 12) {
            Image(systemName: FixtureProfile.hasColor(d.roles) ? "lightbulb.fill" : "slider.horizontal.3")
                .foregroundStyle(Device.tint(index))
                .frame(width: 28)
            VStack(alignment: .leading, spacing: 2) {
                Text(d.name)
                Text("\(d.channelText) · \(d.typeName) · \(d.channels) \(d.channels == 1 ? "Kanal" : "Kanäle")")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            if let o = state.devices.first(where: d.overlaps) {
                Label("überschneidet sich mit \(o.name)", systemImage: "exclamationmark.triangle.fill")
                    .labelStyle(.iconOnly).foregroundStyle(.orange)
            }
            Image(systemName: "chevron.right").font(.footnote.weight(.semibold)).foregroundStyle(.tertiary)
        }
        .contentShape(Rectangle())
    }
}

/// 12 × 16 grid of all DMX channels, coloured by device.
struct ChannelMap: View {
    @EnvironmentObject var state: AppState

    var body: some View {
        let owner = owners()
        Grid(horizontalSpacing: 3, verticalSpacing: 3) {
            ForEach(0..<Dc192Image.fixtures, id: \.self) { row in
                GridRow {
                    Text("\(row + 1)").font(.caption2.monospacedDigit()).foregroundStyle(.secondary)
                        .frame(width: 18, alignment: .trailing)
                    ForEach(0..<16, id: \.self) { col in
                        let ch = row * 16 + col
                        RoundedRectangle(cornerRadius: 3)
                            .fill(owner[ch].map { Device.tint($0) } ?? Color.secondary.opacity(0.15))
                            .frame(height: 14)
                    }
                }
            }
        }
        .padding(.vertical, 6)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("\(Dc192Image.channels - state.freeChannels.count) von \(Dc192Image.channels) Kanälen belegt")
    }

    private func owners() -> [Int?] {
        var o = [Int?](repeating: nil, count: Dc192Image.channels)
        for (i, d) in state.devices.enumerated() {
            for c in d.base..<min(d.base + d.channels, o.count) { o[c] = i }
        }
        return o
    }
}

// MARK: - Editor

struct DeviceEditor: View {
    @EnvironmentObject var state: AppState
    @Environment(\.dismiss) private var dismiss
    @State var draft: Device
    let isNew: Bool
    @State private var confirmDelete = false

    private var overlapping: [Device] { state.devices.filter(draft.overlaps) }

    var body: some View {
        NavigationStack {
            Form {
                Section("Name") {
                    TextField("z. B. Bühne links", text: $draft.name)
                }
                Section {
                    Menu {
                        ForEach(FixtureProfile.presets, id: \.code) { p in
                            Button(p.name) {
                                draft.code = p.code
                                if !p.code.isEmpty { draft.channels = p.code.count }
                                draft.clamp()
                            }
                        }
                    } label: {
                        LabeledContent("Typ", value: draft.typeName)
                    }
                    Stepper(value: $draft.channels, in: 1...Device.maxChannels) {
                        LabeledContent("Kanäle", value: "\(draft.channels)")
                    }
                    Stepper(value: $draft.address, in: 1...(Dc192Image.channels - draft.channels + 1)) {
                        LabeledContent("Startadresse") {
                            TextField("1", value: $draft.address, format: .number.grouping(.never))
                                .keyboardType(.numberPad)
                                .multilineTextAlignment(.trailing)
                                .frame(maxWidth: 80)
                        }
                    }
                } header: {
                    Text("DMX")
                } footer: {
                    if overlapping.isEmpty {
                        Text("Belegt \(draft.channelText). Die Startadresse ist die, die am Gerät eingestellt ist.")
                    } else {
                        Text("⚠ \(draft.channelText) überschneidet sich mit \(overlapping.map(\.name).joined(separator: ", ")).")
                            .foregroundStyle(.orange)
                    }
                }
                Section {
                    ForEach(0..<draft.channels, id: \.self) { i in
                        Picker(selection: role(i)) {
                            ForEach(ChannelRole.allCases) { Text($0.name).tag($0) }
                        } label: {
                            HStack {
                                Text("Kanal \(i + 1)")
                                Text("DMX \(draft.address + i)").font(.caption).foregroundStyle(.secondary)
                            }
                        }
                    }
                } header: {
                    Text("Kanalbelegung")
                } footer: {
                    Text("Wie im Handbuch des Geräts. Wiederholen sich Farben (z. B. RGBW RGBW …), bekommt jedes Segment einen eigenen Farbwähler. Kanäle mit „Allgemein“ stellst du mit einem Regler ein.")
                }
                if !isNew {
                    Section {
                        Button("Gerät löschen", role: .destructive) { confirmDelete = true }
                    }
                }
            }
            .keyboardDoneButton()
            .navigationTitle(isNew ? "Neues Gerät" : draft.name)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Abbrechen", systemImage: "xmark", role: .cancel) { dismiss() }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button(isNew ? "Hinzufügen" : "Sichern", systemImage: "checkmark") { save() }
                        .buttonStyle(.borderedProminent)
                        .disabled(draft.name.trimmingCharacters(in: .whitespaces).isEmpty)
                }
            }
            .onChange(of: draft.channels) { draft.clamp() }
            .confirmationDialog("„\(draft.name)“ löschen?", isPresented: $confirmDelete, titleVisibility: .visible) {
                Button("Löschen", role: .destructive) {
                    state.devices.removeAll { $0.id == draft.id }
                    dismiss()
                }
            } message: {
                Text("Die Werte in den Szenen bleiben erhalten.")
            }
        }
    }

    private func role(_ i: Int) -> Binding<ChannelRole> {
        Binding(get: { draft.roles[i] }, set: { r in
            var rs = draft.roles
            rs[i] = r
            draft.code = FixtureProfile.code(rs)
        })
    }

    private func save() {
        var d = draft
        d.name = d.name.trimmingCharacters(in: .whitespaces)
        d.code = FixtureProfile.normalize(d.code)
        d.clamp()
        var list = state.devices
        if let i = list.firstIndex(where: { $0.id == d.id }) { list[i] = d } else { list.append(d) }
        list.sort { $0.address < $1.address }
        state.devices = list
        dismiss()
    }
}

// MARK: - Scene controls

/// One device in the scene editor: colour, brightness and strobe first, single channels folded away.
struct DeviceCard: View {
    @EnvironmentObject var state: AppState
    let device: Device
    let onEdit: () -> Void
    @State private var showChannels: Bool

    init(device: Device, onEdit: @escaping () -> Void) {
        self.device = device
        self.onEdit = onEdit
        let r = device.roles
        _showChannels = State(initialValue: !FixtureProfile.hasColor(r) && !r.contains(.dimmer) && !r.contains(.strobe))
    }

    var body: some View {
        let roles = device.roles
        let segs = FixtureProfile.segments(roles)
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(device.name).font(.headline).lineLimit(1)
                    Text("\(device.channelText) · \(device.typeName)").font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
                Spacer(minLength: 8)
                Menu {
                    Button("Gerät bearbeiten", systemImage: "pencil") { onEdit() }
                    Button("Alle Kanäle voll", systemImage: "sun.max") { state.setAll(device, 255) }
                    Button("Alle Kanäle aus", systemImage: "moon") { state.setAll(device, 0) }
                } label: {
                    Label("Mehr", systemImage: "ellipsis").labelStyle(.iconOnly).frame(width: 30, height: 30)
                }
                .buttonStyle(.bordered)
                .buttonBorderShape(.circle)
            }
            if !segs.isEmpty { colorControls(roles, segs) }
            ForEach(roles.indices.filter { roles[$0] == .dimmer || roles[$0] == .strobe }, id: \.self) { i in
                ChannelSlider(channel: device.base + i, label: roles[i].name, tint: .accentColor)
            }
            DisclosureGroup(isExpanded: $showChannels) {
                VStack(spacing: 6) {
                    ForEach(0..<device.channels, id: \.self) { i in
                        ChannelSlider(channel: device.base + i,
                                      label: roles[i] == .none ? "Kanal \(i + 1)" : roles[i].name,
                                      detail: "DMX \(device.address + i)",
                                      tint: roles[i] == .none || roles[i] == .white ? .accentColor : roles[i].color)
                    }
                }
                .padding(.top, 6)
            } label: {
                Text("Einzelne Kanäle (\(device.channels))").font(.subheadline)
            }
        }
        .padding(16)
        .background(Color(uiColor: .secondarySystemGroupedBackground), in: .rect(cornerRadius: 22))
    }

    @ViewBuilder private func colorControls(_ roles: [ChannelRole], _ segs: [[Int]]) -> some View {
        let scene = state.image.scene(state.sceneIndex)
        let colors = segs.map { seg -> Color in
            let c = FixtureProfile.color(scene, base: device.base, roles: roles, segment: seg)
            return Color(red: c.r, green: c.g, blue: c.b)
        }
        ColorChooser(title: segs.count > 1 ? "Farbe für alle \(segs.count) Segmente" : "Farbe", current: colors[0], wide: true) { r, g, b in
            state.applyColor([device], r: r, g: g, b: b)
        }
        if segs.count > 1 {
            LazyVGrid(columns: [GridItem(.adaptive(minimum: 40), spacing: 6)], spacing: 6) {
                ForEach(Array(segs.enumerated()), id: \.offset) { i, seg in
                    ColorChooser(title: "", current: colors[i], compact: true) { r, g, b in
                        state.applyColor(device, segment: seg, r: r, g: g, b: b)
                    }
                    .accessibilityLabel("Segment \(i + 1) Farbe")
                }
            }
        }
    }
}

/// Horizontal 0…255 slider for one DMX channel (0-based).
struct ChannelSlider: View {
    @EnvironmentObject var state: AppState
    let channel: Int
    let label: String
    var detail: String? = nil
    var tint: Color = .accentColor

    var body: some View {
        let v = state.image.channel(state.sceneIndex, channel)
        HStack(spacing: 10) {
            VStack(alignment: .leading, spacing: 0) {
                Text(label).font(.subheadline).lineLimit(1)
                if let d = detail { Text(d).font(.caption2).foregroundStyle(.secondary) }
            }
            .frame(width: 84, alignment: .leading)
            Slider(value: Binding(get: { Double(v) },
                                  set: { state.image.setChannel(state.sceneIndex, channel, UInt8(max(0, min(255, $0.rounded())))) }),
                   in: 0...255)
                .tint(tint)
                .accessibilityLabel(label)
                .accessibilityValue("\(v)")
            Text("\(v)").font(.subheadline.monospacedDigit()).foregroundStyle(.secondary)
                .frame(width: 34, alignment: .trailing)
        }
    }
}
