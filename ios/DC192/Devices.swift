import SwiftUI
import UniformTypeIdentifiers

/// Extra settings of one channel: own name, on/off value of a switch, entries of a selection.
struct ChannelExtra: Codable, Hashable {
    var ch: Int
    var name: String? = nil
    var on: Int? = nil
    var off: Int? = nil
    var options: [ChannelOption]? = nil

    var onValue: Int { on ?? 255 }
    var offValue: Int { off ?? 0 }
    var isEmpty: Bool { (name ?? "").trimmingCharacters(in: .whitespaces).isEmpty && on == nil && off == nil && options == nil }

    mutating func clamp() {
        if let v = on { on = min(max(v, 0), 255) }
        if let v = off { off = min(max(v, 0), 255) }
        if let o = options { options = o.map { ChannelOption(name: $0.name, value: min(max($0.value, 0), 255)) } }
    }
}

struct ChannelOption: Codable, Hashable {
    var name: String
    var value: Int
}

/// A device type or building block: channel code plus extras (channel index relative to the block).
struct Block {
    let name: String
    let code: String
    let extras: [ChannelExtra]
    init(_ name: String, _ code: String, _ extras: [ChannelExtra] = []) { self.name = name; self.code = code; self.extras = extras }
}

/// A lamp, fog machine or other DMX device: name, start address and channel layout. Stored in the app only –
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
    /// Names, switch values and selection entries per channel (0-based).
    var extras: [ChannelExtra] = []
    /// Devices with the same group (e.g. the parts of a multibar and its shared speed control) share one card in the scenes.
    var group: String? = nil

    enum CodingKeys: String, CodingKey { case id, name, address, channels, code, extras, group }

    init(id: UUID = UUID(), name: String, address: Int, channels: Int, code: String, extras: [ChannelExtra] = [], group: String? = nil) {
        self.id = id; self.name = name; self.address = address; self.channels = channels; self.code = code; self.extras = extras; self.group = group
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decodeIfPresent(UUID.self, forKey: .id) ?? UUID()
        name = try c.decodeIfPresent(String.self, forKey: .name) ?? ""
        address = try c.decodeIfPresent(Int.self, forKey: .address) ?? 1
        channels = try c.decodeIfPresent(Int.self, forKey: .channels) ?? 1
        code = try c.decodeIfPresent(String.self, forKey: .code) ?? ""
        extras = try c.decodeIfPresent([ChannelExtra].self, forKey: .extras) ?? []
        group = try c.decodeIfPresent(String.self, forKey: .group)
    }

    var base: Int { address - 1 }
    var lastAddress: Int { address + channels - 1 }
    var roles: [ChannelRole] { FixtureProfile.parse(code, count: channels) }
    var typeName: String { FixtureProfile.typeName(self) }
    var channelText: String { channels == 1 ? "DMX \(address)" : "DMX \(address)–\(lastAddress)" }

    func overlaps(_ o: Device) -> Bool { o.id != id && address <= o.lastAddress && o.address <= lastAddress }

    func extra(_ ch: Int) -> ChannelExtra? { extras.first { $0.ch == ch } }

    /// Changes the extras of one channel (created if missing, removed again when empty).
    mutating func editExtra(_ ch: Int, _ change: (inout ChannelExtra) -> Void) {
        var e = extra(ch) ?? ChannelExtra(ch: ch)
        change(&e)
        extras.removeAll { $0.ch == ch }
        if !e.isEmpty { extras.append(e); extras.sort { $0.ch < $1.ch } }
    }

    /// Name inside its group card: "Multibar Teil 2" in group "Multibar" → "Teil 2".
    var shortName: String {
        guard let g = group?.trimmingCharacters(in: .whitespaces), !g.isEmpty,
              name.lowercased().hasPrefix(g.lowercased() + " ") else { return name }
        let rest = String(name.dropFirst(g.count + 1)).trimmingCharacters(in: CharacterSet(charactersIn: " -–"))
        return rest.isEmpty ? name : rest
    }

    func hasName(_ ch: Int) -> Bool { !(extra(ch)?.name ?? "").trimmingCharacters(in: .whitespaces).isEmpty }

    /// Name shown for one channel: its own name, else the role.
    func label(_ ch: Int, _ role: ChannelRole) -> String {
        if hasName(ch), let n = extra(ch)?.name { return n.trimmingCharacters(in: .whitespaces) }
        switch role {
        case .none: return "Kanal \(ch + 1)"
        case .toggle: return "Schalter"
        case .select: return "Auswahl"
        default: return role.name
        }
    }

    mutating func clamp() {
        code = FixtureProfile.normalize(code)
        let g = (group ?? "").trimmingCharacters(in: .whitespaces)
        group = g.isEmpty ? nil : g
        channels = min(max(channels, 1), Device.maxChannels)
        address = min(max(address, 1), Dc192Image.channels - channels + 1)
        var seen = Set<Int>()
        extras = extras.filter { $0.ch >= 0 && $0.ch < channels && seen.insert($0.ch).inserted }.sorted { $0.ch < $1.ch }
        for i in extras.indices { extras[i].clamp() }
    }

    mutating func applyPreset(_ p: Block) {
        code = p.code
        if !p.code.isEmpty { channels = p.code.count }
        extras = p.extras
        clamp()
    }

    /// Appends a building block (e.g. RGB to a fog machine). False if the device would get too many channels.
    @discardableResult mutating func append(_ b: Block) -> Bool {
        guard channels + b.code.count <= Device.maxChannels else { return false }
        var c = FixtureProfile.code(roles)
        while c.count < channels { c += "-" }
        code = c + b.code
        extras += b.extras.map { var e = $0; e.ch += channels; return e }
        channels += b.code.count
        clamp()
        return true
    }

    mutating func removeChannel(_ ch: Int) {
        guard channels > 1, ch >= 0, ch < channels else { return }
        var rs = roles
        rs.remove(at: ch)
        code = FixtureProfile.code(rs)
        extras = extras.filter { $0.ch != ch }.map { var e = $0; if e.ch > ch { e.ch -= 1 }; return e }
        channels -= 1
        clamp()
    }

    /// "On": colour, dimmer and unnamed channels to 255 (strobe, switches, selections untouched).
    /// "Off": everything to 0, switches to their off value.
    func setAll(_ scene: inout [UInt8], on: Bool) {
        let rs = roles
        for i in 0..<channels where base + i < scene.count {
            if on {
                if rs[i].isColor || rs[i] == .dimmer || (rs[i] == .none && !hasName(i)) { scene[base + i] = 255 }
            } else {
                scene[base + i] = rs[i] == .toggle ? UInt8(extra(i)?.offValue ?? 0) : 0
            }
        }
    }

    /// Lowest start address where `channels` channels are still free (1 if none).
    static func freeAddress(in list: [Device], channels: Int) -> Int {
        let used = Set(list.flatMap { $0.base..<($0.base + $0.channels) })
        for a in 0...(Dc192Image.channels - channels) where !(a..<(a + channels)).contains(where: used.contains) { return a + 1 }
        return 1
    }

    /// New device with the layout of `like` (the previous device) or Dimmer + RGB + Strobe.
    static func new(in list: [Device], like: Device? = nil) -> Device {
        var d = like ?? Device(name: "", address: 1, channels: 5, code: "DRGBS")
        d.id = UUID()
        d.name = nextName(in: list, after: like?.name)
        d.address = freeAddress(in: list, channels: d.channels)
        return d
    }

    /// A device made of several parts, e.g. a multibar with 4 heads and a shared speed control: one device per part
    /// plus one for the shared channels, all in one group, on consecutive addresses.
    static func createGroup(in list: [Device], name: String, parts: Int, partType: Block, shared: Int, sharedFirst: Bool) -> [Device] {
        let g = name.trimmingCharacters(in: .whitespaces).isEmpty ? "Multibar" : name.trimmingCharacters(in: .whitespaces)
        let parts = min(max(parts, 1), 24), shared = min(max(shared, 0), maxChannels)
        var ctl: Device? = nil
        if shared > 0 {
            let names = shared == 1 ? ["Speed"] : ["Modus", "Speed"]
            var d = Device(name: "\(g) Steuerung", address: 1, channels: shared, code: String(repeating: "-", count: shared), group: g)
            d.extras = names.prefix(shared).enumerated().map { ChannelExtra(ch: $0.offset, name: $0.element) }
            ctl = d
        }
        var heads: [Device] = []
        for i in 1...parts {
            var d = Device(name: "\(g) Teil \(i)", address: 1, channels: 1, code: "", group: g)
            d.applyPreset(partType)
            heads.append(d)
        }
        var out: [Device] = []
        if let c = ctl, sharedFirst { out.append(c) }
        out += heads
        if let c = ctl, !sharedFirst { out.append(c) }
        let total = out.reduce(0) { $0 + $1.channels }
        var a = freeAddress(in: list, channels: min(total, Dc192Image.channels))
        for i in out.indices { out[i].address = a; a += out[i].channels; out[i].clamp() }
        return out
    }

    /// Group names in use, sorted.
    static func groups(_ list: [Device]) -> [String] {
        var seen = Set<String>(), out: [String] = []
        for g in list.compactMap(\.group) where seen.insert(g.lowercased()).inserted { out.append(g) }
        return out.sorted { $0.localizedCaseInsensitiveCompare($1) == .orderedAscending }
    }

    /// "PAR 3" → "PAR 4", "Nebelmaschine" → "Nebelmaschine 2"; never a name already in use.
    static func nextName(in list: [Device], after previous: String?) -> String {
        let prev = (previous ?? "").trimmingCharacters(in: .whitespaces)
        var stem = "Gerät ", n = list.count + 1
        if let r = prev.range(of: "[0-9]+$", options: .regularExpression), let num = Int(prev[r]) {
            stem = String(prev[..<r.lowerBound]); n = num + 1
        } else if !prev.isEmpty {
            stem = prev + " "; n = 2
        }
        while list.contains(where: { $0.name.caseInsensitiveCompare(stem + "\(n)") == .orderedSame }) { n += 1 }
        return stem + "\(n)"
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
    var version = 2
    var devices: [Device]

    static func decode(_ data: Data) throws -> [Device] {
        let list: [Device]
        if let f = try? JSONDecoder().decode(DeviceFile.self, from: data) { list = f.devices }
        else { list = try JSONDecoder().decode([Device].self, from: data) }
        guard !list.isEmpty else { throw CocoaError(.fileReadCorruptFile) }
        return list.map { d in
            var d = d
            if d.name.trimmingCharacters(in: .whitespaces).isEmpty { d.name = "Gerät" }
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
        FileWrapper(regularFileWithContents: try DeviceListDocument.encode(devices))
    }

    static func encode(_ devices: [Device]) throws -> Data {
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        return try e.encode(DeviceFile(devices: devices))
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
    @State private var creatingGroup = false
    @State private var editMode = EditMode.inactive
    @State private var picked = Set<UUID>()

    var body: some View {
        List(selection: editMode.isEditing ? $picked : nil) {
            if state.devices.isEmpty {
                ContentUnavailableView {
                    Label("Noch keine Geräte", systemImage: "lightbulb.2")
                } description: {
                    Text("Lege deine Scheinwerfer an: Name, DMX-Startadresse und welche Kanäle was bedeuten. Danach stellst du unter „Szenen“ Farbe und Helligkeit ein statt einzelner Kanäle. Eine Geräteliste aus der Windows-App übernimmst du über „Geräteliste importieren“.")
                } actions: {
                    Button("Gerät hinzufügen") { add() }.mainAction()
                }
            } else {
                Section {
                    ForEach(Array(state.devices.enumerated()), id: \.element.id) { i, d in
                        Group {
                            if editMode.isEditing { row(d, index: i) }
                            else { Button { editTarget = DeviceEditTarget(device: d, isNew: false) } label: { row(d, index: i) }.foregroundStyle(.primary) }
                        }
                        .tag(d.id)
                    }
                    .onDelete { delete(Set($0.map { state.devices[$0].id })) }
                } header: {
                    PickHeader(editing: editMode.isEditing, count: picked.count, noun: ("Gerät", "Geräte")) {
                        withAnimation { if editMode.isEditing { done() } else { editMode = .active } }
                    }
                } footer: {
                    Text("Antippen zum Bearbeiten oder Löschen. Die Geräte gelten für alle Szenen; die Werte selbst liegen im Pult-Speicher.")
                }
            }
            Section {
                Button("Gerät hinzufügen", systemImage: "plus") { add() }
                Button("Mehrteiliges Gerät hinzufügen", systemImage: "square.grid.2x2") { creatingGroup = true }
            } footer: {
                Text("Mehrteilig heißt: ein DMX-Anschluss, mehrere Scheinwerfer, zum Beispiel eine Multibar.")
            }
            Section {
                ChannelMap()
            } header: {
                Text("Belegung")
            } footer: {
                Text("Eine Zeile entspricht einer FIXTURE-Taste am Pult (je 16 Kanäle). Geräte dürfen über die Grenze gehen.")
            }
            Section {
                Button("Geräteliste importieren", systemImage: "square.and.arrow.down") { importing = true }
                Button("Geräteliste exportieren", systemImage: "square.and.arrow.up") { exporting = true }
                    .disabled(state.devices.isEmpty)
            } footer: {
                Text("Zum Austausch mit der Windows-App.")
            }
        }
        .navigationTitle("Geräte")
        .toolbar { ConsoleToolbar(state: state) }
        .environment(\.editMode, $editMode)
        #if DEBUG
        .onAppear { if ProcessInfo.processInfo.environment["DC192_PAGE"] == "devices-pick" { editMode = .active; picked = Set(state.devices.prefix(2).map(\.id)) } }
        #endif
        .safeAreaInset(edge: .bottom, spacing: 0) {
            if editMode.isEditing {
                PickBar(count: picked.count) { Button("Löschen", role: .destructive) { delete(picked); done() } }
            }
        }
        .background { SelectionKeys(escape: { done() }, delete: { if editMode.isEditing { delete(picked); done() } }).frame(width: 1, height: 1) }
        .sheet(item: $editTarget) { t in
            DeviceEditor(draft: t.device, isNew: t.isNew).environmentObject(state)
        }
        .sheet(isPresented: $creatingGroup) { GroupCreator().environmentObject(state) }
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

    private func add() { editTarget = DeviceEditTarget(device: state.newDevice(), isNew: true) }

    private func done() { editMode = .inactive; picked = [] }

    /// No question first: the note at the bottom can take it back.
    private func delete(_ ids: Set<UUID>) {
        let gone = state.devices.filter { ids.contains($0.id) }
        guard !gone.isEmpty else { return }
        state.newUndoStep()
        state.devices.removeAll { ids.contains($0.id) }
        state.notice = Notice(text: (gone.count == 1 ? "„\(gone[0].name)“ gelöscht." : "\(gone.count) Geräte gelöscht.") + " Die Werte in den Szenen bleiben erhalten.", canUndo: true)
    }

    private func row(_ d: Device, index: Int) -> some View {
        HStack(spacing: 12) {
            Image(systemName: FixtureProfile.hasColor(d.roles) ? "lightbulb.fill" : "slider.horizontal.3")
                .foregroundStyle(Device.tint(index))
                .frame(width: 28)
            VStack(alignment: .leading, spacing: 2) {
                Text(d.name)
                Text((d.group.map { "\($0) · " } ?? "") + "\(d.channelText) · \(d.typeName) · \(d.channels) \(d.channels == 1 ? "Kanal" : "Kanäle")")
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
    @State private var tooMany = false

    private var overlapping: [Device] { state.devices.filter(draft.overlaps) }

    var body: some View {
        NavigationStack {
            Form {
                Section("Name") {
                    TextField("z. B. Bühne links", text: $draft.name)
                }
                Section {
                    HStack {
                        TextField("keine", text: Binding(get: { draft.group ?? "" }, set: { draft.group = $0.isEmpty ? nil : $0 }))
                        let groups = Device.groups(state.devices)
                        if !groups.isEmpty {
                            Menu {
                                Button("Keine Gruppe") { draft.group = nil }
                                ForEach(groups, id: \.self) { g in Button(g) { draft.group = g } }
                            } label: { Image(systemName: "chevron.up.chevron.down") }
                        }
                    }
                } header: {
                    Text("Gruppe")
                } footer: {
                    Text("Geräte mit demselben Gruppennamen stehen in den Szenen zusammen in einer Karte, z. B. die Teile einer Multibar und ein Gerät „Steuerung“ mit dem gemeinsamen Speed-Regler.")
                }
                Section {
                    Menu {
                        ForEach(FixtureProfile.presets, id: \.name) { p in
                            Button(p.name) { draft.applyPreset(p) }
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
                    ForEach(0..<draft.channels, id: \.self) { i in channelRow(i) }
                        .onDelete { set in
                            for i in set.sorted(by: >) { draft.removeChannel(i) }
                        }
                    Menu {
                        ForEach(FixtureProfile.blocks, id: \.name) { b in
                            Button(b.name) { if !draft.append(b) { tooMany = true } }
                        }
                    } label: {
                        Label("Baustein anhängen", systemImage: "plus.rectangle.on.rectangle")
                    }
                } header: {
                    Text("Kanalbelegung")
                } footer: {
                    Text("Wie im Handbuch des Geräts. Kombinierte Geräte (z. B. Nebelmaschine mit Licht) setzt du mit „Baustein anhängen“ zusammen; wischen entfernt einen Kanal. Wiederholen sich Farben (RGBW RGBW …), bekommt jedes Segment einen eigenen Farbwähler. Regler mit eigenem Namen, Schalter und Auswahl stehen direkt auf der Gerätekarte.")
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
                        .mainAction()
                        .disabled(draft.name.trimmingCharacters(in: .whitespaces).isEmpty)
                }
            }
            .onChange(of: draft.channels) { draft.clamp() }
            .alert("Höchstens \(Device.maxChannels) Kanäle pro Gerät", isPresented: $tooMany) { Button("OK") {} }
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

    /// Role, own name and, for switches and selections, their DMX values.
    @ViewBuilder private func channelRow(_ i: Int) -> some View {
        let role = draft.roles[i]
        VStack(alignment: .leading, spacing: 10) {
            Picker(selection: roleBinding(i)) {
                ForEach(ChannelRole.allCases) { Text($0.name).tag($0) }
            } label: {
                VStack(alignment: .leading, spacing: 0) {
                    Text("Kanal \(i + 1)")
                    Text("DMX \(draft.address + i)").font(.caption).foregroundStyle(.secondary)
                }
            }
            if !role.isColor {
                TextField(namePrompt(role), text: nameBinding(i))
                    .textFieldStyle(.roundedBorder)
            }
            if role == .toggle {
                HStack(spacing: 16) {
                    valueField("An", value: Binding(get: { draft.extra(i)?.onValue ?? 255 }, set: { v in draft.editExtra(i) { $0.on = v } }))
                    valueField("Aus", value: Binding(get: { draft.extra(i)?.offValue ?? 0 }, set: { v in draft.editExtra(i) { $0.off = v } }))
                }
            }
            if role == .select {
                let opts = draft.extra(i)?.options ?? []
                Text("Feste Werte (Name und DMX-Wert, z. B. aus dem Handbuch)").font(.caption).foregroundStyle(.secondary)
                ForEach(opts.indices, id: \.self) { k in
                    HStack(spacing: 8) {
                        TextField("Name", text: Binding(get: { draft.extra(i)?.options?[safe: k]?.name ?? "" },
                                                        set: { v in draft.editExtra(i) { if k < ($0.options?.count ?? 0) { $0.options![k].name = v } } }))
                            .textFieldStyle(.roundedBorder)
                        valueField("Wert", value: Binding(get: { draft.extra(i)?.options?[safe: k]?.value ?? 0 },
                                                          set: { v in draft.editExtra(i) { if k < ($0.options?.count ?? 0) { $0.options![k].value = v } } }))
                        Button("Wert entfernen", systemImage: "minus.circle.fill", role: .destructive) {
                            draft.editExtra(i) { if k < ($0.options?.count ?? 0) { $0.options!.remove(at: k) } }
                        }
                        .labelStyle(.iconOnly)
                        .buttonStyle(.borderless)
                    }
                }
                Button("Wert hinzufügen", systemImage: "plus.circle") {
                    draft.editExtra(i) { e in
                        let next = min(255, (e.options?.map(\.value).max() ?? -1) + 1)
                        e.options = (e.options ?? []) + [ChannelOption(name: "", value: next)]
                    }
                }
                .buttonStyle(.borderless)
            }
        }
        .padding(.vertical, 2)
    }

    private func namePrompt(_ r: ChannelRole) -> String {
        switch r {
        case .none: return "Name, z. B. Pan, Lüfter"
        case .toggle: return "Name, z. B. Nebel"
        case .select: return "Name, z. B. Programm"
        default: return "Eigener Name (optional)"
        }
    }

    private func valueField(_ title: String, value: Binding<Int>) -> some View {
        HStack(spacing: 6) {
            Text(title).font(.subheadline).foregroundStyle(.secondary)
            TextField("0", value: Binding(get: { value.wrappedValue }, set: { value.wrappedValue = min(max($0, 0), 255) }),
                      format: .number.grouping(.never))
                .keyboardType(.numberPad)
                .multilineTextAlignment(.trailing)
                .textFieldStyle(.roundedBorder)
                .frame(width: 70)
        }
    }

    private func nameBinding(_ i: Int) -> Binding<String> {
        Binding(get: { draft.extra(i)?.name ?? "" }, set: { v in draft.editExtra(i) { $0.name = v.isEmpty ? nil : v } })
    }

    private func roleBinding(_ i: Int) -> Binding<ChannelRole> {
        Binding(get: { draft.roles[i] }, set: { r in
            var rs = draft.roles
            rs[i] = r
            draft.code = FixtureProfile.code(rs)
            draft.editExtra(i) { e in
                if r == .toggle { e.on = e.on ?? 255; e.off = e.off ?? 0 } else { e.on = nil; e.off = nil }
                if r == .select { e.options = e.options ?? [ChannelOption(name: "Aus", value: 0), ChannelOption(name: "An", value: 255)] } else { e.options = nil }
            }
        })
    }

    private func save() {
        var d = draft
        d.name = d.name.trimmingCharacters(in: .whitespaces)
        d.clamp()
        var list = state.devices
        if let i = list.firstIndex(where: { $0.id == d.id }) { list[i] = d } else { list.append(d) }
        list.sort { $0.address < $1.address }
        state.devices = list
        state.lastDeviceID = d.id
        dismiss()
    }
}

extension Array {
    subscript(safe i: Int) -> Element? { indices.contains(i) ? self[i] : nil }
}

// MARK: - Scene controls

/// One device in the scene editor: colour, brightness and strobe first, single channels folded away.
struct DeviceCard: View {
    @EnvironmentObject var state: AppState
    let device: Device
    var inGroup = false
    let onEdit: () -> Void
    @State private var showChannels: Bool

    init(device: Device, inGroup: Bool = false, onEdit: @escaping () -> Void) {
        self.device = device
        self.inGroup = inGroup
        self.onEdit = onEdit
        _showChannels = State(initialValue: !FixtureProfile.hasColor(device.roles) && DeviceCard.controls(device).isEmpty)
    }

    var body: some View {
        let roles = device.roles
        let segs = FixtureProfile.segments(roles)
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(inGroup ? device.shortName : device.name).font(inGroup ? .subheadline.weight(.semibold) : .headline).lineLimit(1)
                    Text("\(device.channelText) · \(device.typeName)").font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
                Spacer(minLength: 8)
                Menu {
                    Button("Gerät bearbeiten", systemImage: "pencil") { onEdit() }
                    Button("Licht voll an", systemImage: "sun.max") { state.setAll(device, on: true) }
                    Button("Alles aus", systemImage: "moon") { state.setAll(device, on: false) }
                } label: {
                    Label("Mehr", systemImage: "ellipsis").labelStyle(.iconOnly).frame(width: 30, height: 30)
                }
                .buttonStyle(.bordered)
                .buttonBorderShape(.circle)
            }
            if !segs.isEmpty { colorControls(roles, segs) }
            ForEach(DeviceCard.controls(device), id: \.self) { i in
                let ch = device.base + i
                switch roles[i] {
                case .toggle:
                    ChannelSwitch(channel: ch, label: device.label(i, roles[i]), on: device.extra(i)?.onValue ?? 255, off: device.extra(i)?.offValue ?? 0)
                case .select:
                    ChannelChoice(channel: ch, label: device.label(i, roles[i]), options: device.extra(i)?.options ?? [])
                default:
                    ChannelSlider(channel: ch, label: device.label(i, roles[i]), tint: .accentColor)
                }
            }
            if !segs.isEmpty || DeviceCard.controls(device).count < device.channels {
            DisclosureGroup(isExpanded: $showChannels) {
                VStack(spacing: 6) {
                    ForEach(0..<device.channels, id: \.self) { i in
                        ChannelSlider(channel: device.base + i,
                                      label: device.label(i, roles[i]),
                                      detail: "DMX \(device.address + i)",
                                      tint: roles[i].isColor && roles[i] != .white ? roles[i].color : .accentColor)
                    }
                }
                .padding(.top, 6)
            } label: {
                Text("Einzelne Kanäle (\(device.channels))").font(.subheadline)
            }
            }
        }
        .padding(inGroup ? 0 : 16)
        .background(inGroup ? Color.clear : Color(uiColor: .secondarySystemGroupedBackground), in: .rect(cornerRadius: 22))
    }

    /// Channels shown directly on the card: dimmer, strobe, switches, selections and named controls.
    static func controls(_ d: Device) -> [Int] {
        let roles = d.roles
        return roles.indices.filter { i in
            d.base + i < Dc192Image.channels && ([.dimmer, .strobe, .toggle, .select].contains(roles[i]) || (roles[i] == .none && d.hasName(i)))
        }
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

/// One card for a group (e.g. a multibar): shared controls (speed, mode …) first, a colour button per part
/// that is only a colour, then parts with more controls.
struct GroupCard: View {
    @EnvironmentObject var state: AppState
    let name: String
    let members: [Device]
    let onEdit: (Device) -> Void
    @State private var showChannels = false

    static func isColorOnly(_ d: Device) -> Bool {
        let r = d.roles
        return !r.isEmpty && r.allSatisfy(\.isColor) && FixtureProfile.segments(r).count == 1
    }

    var body: some View {
        let colored = members.filter { FixtureProfile.hasColor($0.roles) }
        let compact = members.filter(GroupCard.isColorOnly)
        let shared = members.filter { !FixtureProfile.hasColor($0.roles) }
        let others = colored.filter { !GroupCard.isColorOnly($0) }
        let scene = state.image.scene(state.sceneIndex)
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(name).font(.title3.weight(.semibold)).lineLimit(1)
                    Text("DMX \(members.map(\.address).min() ?? 1)–\(members.map(\.lastAddress).max() ?? 1) · Gruppe mit \(members.count) Geräten")
                        .font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
                Spacer(minLength: 8)
                Menu {
                    Button("Ganze Gruppe voll an", systemImage: "sun.max") { state.setAll(members, on: true) }
                    Button("Ganze Gruppe aus", systemImage: "moon") { state.setAll(members, on: false) }
                } label: {
                    Label("Mehr", systemImage: "ellipsis").labelStyle(.iconOnly).frame(width: 30, height: 30)
                }
                .buttonStyle(.bordered)
                .buttonBorderShape(.circle)
            }
            if colored.count > 1 {
                ColorChooser(title: "Farbe für alle \(colored.count) Teile", current: color(colored[0], scene), wide: true) { r, g, b in
                    state.applyColor(colored, r: r, g: g, b: b)
                }
            }
            ForEach(shared) { d in
                Divider()
                DeviceCard(device: d, inGroup: true) { onEdit(d) }
            }
            if !compact.isEmpty {
                if !shared.isEmpty { Divider() }
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 104), spacing: 8)], alignment: .leading, spacing: 8) {
                    ForEach(compact) { d in
                        ColorChooser(title: d.shortName, current: color(d, scene)) { r, g, b in
                            state.applyColor([d], r: r, g: g, b: b)
                        }
                        .lineLimit(1)
                        .contextMenu { Button("Gerät bearbeiten", systemImage: "pencil") { onEdit(d) } }
                    }
                }
                DisclosureGroup(isExpanded: $showChannels) {
                    VStack(spacing: 6) {
                        ForEach(compact) { d in
                            let roles = d.roles
                            ForEach(0..<d.channels, id: \.self) { i in
                                ChannelSlider(channel: d.base + i, label: "\(d.shortName) \(d.label(i, roles[i]))", detail: "DMX \(d.address + i)",
                                              tint: roles[i].isColor && roles[i] != .white ? roles[i].color : .accentColor)
                            }
                        }
                    }
                    .padding(.top, 6)
                } label: {
                    Text("Einzelne Kanäle der Teile (\(compact.reduce(0) { $0 + $1.channels }))").font(.subheadline)
                }
            }
            ForEach(others) { d in
                Divider()
                DeviceCard(device: d, inGroup: true) { onEdit(d) }
            }
        }
        .padding(16)
        .background(Color(uiColor: .secondarySystemGroupedBackground), in: .rect(cornerRadius: 22))
    }

    private func color(_ d: Device, _ scene: [UInt8]) -> Color {
        let roles = d.roles
        let c = FixtureProfile.color(scene, base: d.base, roles: roles, segment: FixtureProfile.segments(roles).first ?? [])
        return Color(red: c.r, green: c.g, blue: c.b)
    }
}

/// Assistant for a device made of several parts (multibar): parts as single devices plus shared channels, in one group.
struct GroupCreator: View {
    @EnvironmentObject var state: AppState
    @Environment(\.dismiss) private var dismiss
    @State private var name = "Multibar"
    @State private var parts = 4
    @State private var typeName = "RGB"
    @State private var shared = 1
    @State private var sharedFirst = true

    private var preview: [Device] {
        let t = FixtureProfile.presets.first { $0.name == typeName } ?? FixtureProfile.presets[2]
        return Device.createGroup(in: state.devices, name: name, parts: parts, partType: t, shared: shared, sharedFirst: sharedFirst)
    }

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    TextField("Name der Gruppe", text: $name)
                } header: { Text("Name") } footer: {
                    Text("Für Geräte mit einem DMX-Anschluss, aber mehreren Teilen, z. B. eine Multibar mit 4 Scheinwerfern und einem gemeinsamen Speed-Regler. Jedes Teil wird ein eigenes Gerät, die gemeinsamen Kanäle kommen in ein Gerät „Steuerung“. In den Szenen stehen alle zusammen in einer Karte.")
                }
                Section {
                    Stepper(value: $parts, in: 1...24) { LabeledContent("Anzahl Teile", value: "\(parts)") }
                    Picker("Typ je Teil", selection: $typeName) {
                        ForEach(FixtureProfile.presets.filter { !$0.code.isEmpty }, id: \.name) { Text($0.name).tag($0.name) }
                    }
                    Stepper(value: $shared, in: 0...16) { LabeledContent("Gemeinsame Kanäle", value: "\(shared)") }
                    Picker("Gemeinsame Kanäle liegen", selection: $sharedFirst) {
                        Text("vor den Teilen").tag(true)
                        Text("hinter den Teilen").tag(false)
                    }
                } footer: {
                    let l = preview
                    Text("Legt \(l.count) Geräte mit zusammen \(l.reduce(0) { $0 + $1.channels }) Kanälen an, ab DMX \(l.first?.address ?? 1): "
                         + l.map { "\($0.shortName) (\($0.channelText))" }.joined(separator: ", ")
                         + ". Danach kannst du jedes Gerät einzeln anpassen, z. B. die Kanäle der Steuerung benennen.")
                }
            }
            .keyboardDoneButton()
            .navigationTitle("Mehrteiliges Gerät")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Abbrechen", systemImage: "xmark", role: .cancel) { dismiss() }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Anlegen", systemImage: "checkmark") {
                        let l = preview
                        var list = state.devices + l
                        list.sort { $0.address < $1.address }
                        state.devices = list
                        let over = l.contains { d in state.devices.contains(where: d.overlaps) }
                        state.message = "Gruppe „\(l[0].group ?? name)“ mit \(l.count) Geräten angelegt." + (over ? " Achtung: Sie überschneidet sich mit anderen Geräten, bitte Startadressen prüfen." : "")
                        dismiss()
                    }
                    .mainAction()
                }
            }
            .onAppear {
                let used = Device.groups(state.devices).map { $0.lowercased() }
                if used.contains("multibar") {
                    var n = 2
                    while used.contains("multibar \(n)") { n += 1 }
                    name = "Multibar \(n)"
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
    var labelWidth: CGFloat = 104

    var body: some View {
        let v = state.image.channel(state.sceneIndex, channel)
        HStack(spacing: 10) {
            VStack(alignment: .leading, spacing: 0) {
                Text(label).font(.subheadline).lineLimit(1)
                if let d = detail { Text(d).font(.caption2).foregroundStyle(.secondary) }
            }
            .frame(width: labelWidth, alignment: .leading)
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

/// On/off switch for one channel: writes the configured on or off value; counts as on when nearer to the on value.
struct ChannelSwitch: View {
    @EnvironmentObject var state: AppState
    let channel: Int
    let label: String
    let on: Int
    let off: Int

    var body: some View {
        let v = Int(state.image.channel(state.sceneIndex, channel))
        let isOn = abs(v - on) < abs(v - off)
        Toggle(isOn: Binding(get: { isOn }, set: { state.image.setChannel(state.sceneIndex, channel, UInt8($0 ? on : off)) })) {
            VStack(alignment: .leading, spacing: 0) {
                Text(label).font(.subheadline).lineLimit(1)
                Text("DMX \(channel + 1) · \(isOn ? "an" : "aus") (\(v))").font(.caption2).foregroundStyle(.secondary)
            }
        }
    }
}

/// Named fixed values for one channel; any other value shows as "Wert n".
struct ChannelChoice: View {
    @EnvironmentObject var state: AppState
    let channel: Int
    let label: String
    let options: [ChannelOption]

    var body: some View {
        let v = Int(state.image.channel(state.sceneIndex, channel))
        HStack(spacing: 10) {
            VStack(alignment: .leading, spacing: 0) {
                Text(label).font(.subheadline).lineLimit(1)
                Text("DMX \(channel + 1)").font(.caption2).foregroundStyle(.secondary)
            }
            Spacer(minLength: 8)
            Picker(label, selection: Binding(get: { v }, set: { state.image.setChannel(state.sceneIndex, channel, UInt8(min(max($0, 0), 255))) })) {
                ForEach(options.indices, id: \.self) { k in
                    Text(options[k].name.isEmpty ? "Wert \(options[k].value)" : options[k].name).tag(options[k].value)
                }
                if !options.contains(where: { $0.value == v }) { Text("Wert \(v)").tag(v) }
            }
            .pickerStyle(.menu)
        }
    }
}
