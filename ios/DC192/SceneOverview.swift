import SwiftUI

// MARK: - Working with several scenes

/// Short news at the bottom of the screen. Unlike an alert it needs no answer, and what it reports can be taken back right there.
struct Notice: Equatable, Identifiable {
    let id = UUID()
    let text: String
    let canUndo: Bool
}

struct NoticeBar: View {
    @EnvironmentObject var state: AppState
    @Environment(\.horizontalSizeClass) private var sizeClass

    var body: some View {
        if let n = state.notice {
            HStack(spacing: 14) {
                Text(n.text).font(.callout).frame(maxWidth: .infinity, alignment: .leading)
                if n.canUndo { Button("Rückgängig") { state.undo() }.font(.callout.bold()) }
            }
            .padding(.horizontal, 18).padding(.vertical, 12)
            .frame(maxWidth: 560)
            .background(.regularMaterial, in: .rect(cornerRadius: 18))
            .overlay(RoundedRectangle(cornerRadius: 18).strokeBorder(Color.secondary.opacity(0.25)))
            .shadow(color: .black.opacity(0.15), radius: 10, y: 3)
            .padding(.horizontal)
            .padding(.bottom, sizeClass == .regular ? 24 : 72)
            .transition(.move(edge: .bottom).combined(with: .opacity))
            .task(id: n.id) {
                #if DEBUG
                if ProcessInfo.processInfo.environment["DC192_PAGE"] != nil { return }   // stays for the screenshot
                #endif
                try? await Task.sleep(for: .seconds(7))
                if !Task.isCancelled && state.notice?.id == n.id { state.notice = nil }
            }
        }
    }
}

extension AppState {
    private static func count(_ n: Int) -> String { n == 1 ? "1 Szene" : "\(n) Szenen" }

    func clearScenes(_ list: [Int]) {
        let recorded = list.filter { image.isRecorded($0) }
        guard !recorded.isEmpty else { notice = Notice(text: "Schon leer.", canUndo: false); return }
        let cleared = Set(recorded)
        let used = (0..<Dc192Image.chases).filter { !cleared.isDisjoint(with: image.chaseSteps($0)) }.map { "\($0 + 1)" }
        var img = image
        for s in recorded { img.eraseScene(s) }
        newUndoStep()
        image = img
        let what = recorded.count == 1 ? "\(Dc192Image.sceneName(recorded[0])) geleert." : "\(recorded.count) Szenen geleert."
        notice = Notice(text: what + (used.isEmpty ? "" : " Noch verwendet in Chase \(used.joined(separator: ", "))."), canUndo: true)
    }

    func darkenScene(_ s: Int) {
        newUndoStep()
        image.clearScene(s)
        notice = Notice(text: "\(Dc192Image.sceneName(s)): alle Kanäle stehen auf 0.", canUndo: true)
    }

    func copyScenes(_ list: [Int]) {
        clipboard = list.sorted().map { image.isRecorded($0) ? image.scene($0) : nil }
    }

    /// Pastes the copied scenes one after another, beginning at `start`.
    func pasteScenes(at start: Int) {
        let fitting = clipboard.prefix(Dc192Image.sceneCount - start)
        guard !fitting.isEmpty else { return }
        let over = (start..<start + fitting.count).filter { image.isRecorded($0) }.count
        var img = image
        for (i, values) in fitting.enumerated() {
            if let values { img.setScene(start + i, values) } else { img.eraseScene(start + i) }
        }
        newUndoStep()
        image = img
        var text = fitting.count == 1 ? "In \(Dc192Image.sceneName(start)) eingefügt." : "\(fitting.count) Szenen ab \(Dc192Image.sceneName(start)) eingefügt."
        if over > 0 { text += over == 1 ? " Dabei wurde 1 belegte Szene überschrieben." : " Dabei wurden \(over) belegte Szenen überschrieben." }
        if fitting.count < clipboard.count { text += " Für die übrigen \(clipboard.count - fitting.count) war dahinter kein Platz." }
        notice = Notice(text: text, canUndo: true)
    }

    func addToChase(_ chase: Int, _ scenes: [Int]) {
        var steps = image.chaseSteps(chase)
        let fitting = scenes.prefix(max(0, Dc192Image.maxChaseSteps - steps.count))
        guard !fitting.isEmpty else { message = "Ein Chase hat höchstens 240 Steps."; return }
        steps.append(contentsOf: fitting)
        newUndoStep()
        image.setChaseSteps(chase, steps)
        notice = Notice(text: "\(AppState.count(fitting.count)) zu Chase \(chase + 1) hinzugefügt." + (fitting.count < scenes.count ? " Mehr als 240 Steps passen nicht hinein." : ""), canUndo: true)
    }

    /// Colours of the first few light segments, darkened by their dimmer.
    func previewColors(_ index: Int, limit: Int = 4) -> [Color] {
        let values = image.scene(index)
        var out: [Color] = []
        for d in colorDevices.sorted(by: { $0.address < $1.address }) {
            let dim = FixtureProfile.dimmer(values, base: d.base, roles: d.roles)
            for seg in FixtureProfile.segments(d.roles) where out.count < limit {
                let c = FixtureProfile.color(values, base: d.base, roles: d.roles, segment: seg)
                out.append(Color(red: c.r * dim, green: c.g * dim, blue: c.b * dim))
            }
        }
        return out
    }

    func chaseSummary(_ chase: Int) -> String {
        let n = image.chaseSteps(chase).count
        return n == 0 ? "leer" : n == 1 ? "1 Step" : "\(n) Steps"
    }
}

struct ColorChips: View {
    let colors: [Color]
    var body: some View {
        HStack(spacing: 2) {
            ForEach(Array(colors.enumerated()), id: \.offset) { _, c in
                RoundedRectangle(cornerRadius: 3).fill(c)
                    .overlay(RoundedRectangle(cornerRadius: 3).stroke(Color.secondary.opacity(0.5), lineWidth: 0.5))
            }
        }
    }
}

/// Number and colours of a scene, so that it can be found without opening it.
struct SceneTile: View {
    @EnvironmentObject var state: AppState
    let index: Int
    var selected = false
    /// nil: nothing is being selected right now.
    var checked: Bool?
    var height: CGFloat = 56
    var background = Color(uiColor: .secondarySystemGroupedBackground)
    let action: () -> Void

    var body: some View {
        let recorded = state.image.isRecorded(index)
        let number = index % Dc192Image.scenesPerBank + 1
        let marked = checked ?? selected
        Button(action: action) {
            VStack(spacing: 5) {
                Text("\(number)").font(.headline).foregroundStyle(recorded ? .primary : .secondary)
                Group {
                    if recorded { ColorChips(colors: state.previewColors(index)) } else { Text("leer").font(.caption2).foregroundStyle(.secondary) }
                }
                .frame(height: 12)
            }
            .padding(.horizontal, 6)
            .frame(maxWidth: .infinity, minHeight: height)
            .background(marked ? Color.accentColor.opacity(0.22) : background, in: .rect(cornerRadius: 12))
            .overlay { if marked { RoundedRectangle(cornerRadius: 12).strokeBorder(Color.accentColor, lineWidth: 2) } }
            .overlay(alignment: .topTrailing) {
                if checked == true {
                    Image(systemName: "checkmark.circle.fill").font(.footnote)
                        .symbolRenderingMode(.palette).foregroundStyle(.white, Color.accentColor)
                        .offset(x: 5, y: -5)   // on the corner: narrow tiles have no room beside the number
                }
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel("\(Dc192Image.sceneName(index))" + (recorded ? "" : ", leer"))
        .accessibilityAddTraits(marked ? .isSelected : [])
    }
}

/// All banks on one page: find a scene by its colours, and clear, copy or chain several at once.
struct SceneOverview: View {
    @EnvironmentObject var state: AppState
    @Environment(\.dismiss) private var dismiss
    @Environment(\.horizontalSizeClass) private var sizeClass
    @State private var selecting = false
    @State private var selection: Set<Int> = []
    /// Scenes were copied; the next tap says where they go.
    @State private var placing = false
    @State private var drag: DragSelection?
    @State private var keys = HeldKeys()
    /// Where Shift+click starts: the scene tapped last.
    @State private var anchor: Int?

    private var grid: OverviewGrid { OverviewGrid(regular: sizeClass == .regular) }
    private var recorded: [Int] { (0..<Dc192Image.sceneCount).filter { state.image.isRecorded($0) } }

    var body: some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(alignment: .leading, spacing: grid.rowGap) {
                    ForEach(0..<Dc192Image.banks, id: \.self) { bankRow($0).id($0) }
                }
                .padding(OverviewGrid.padding)
                .background(SelectionDrag(enabled: !placing, keys: keys) { p, size in
                    drag = DragSelection(start: grid.scene(at: p, in: size), before: selection)
                    selecting = true
                } moved: { p, size in
                    guard let new = drag?.selection(to: grid.scene(at: p, in: size)), new != selection else { return }
                    selection = new
                })
            }
            .onAppear {
                proxy.scrollTo(state.bank, anchor: .center)
                #if DEBUG
                if ProcessInfo.processInfo.environment["DC192_PAGE"] == "select" { selecting = true; selection = [1, 2, 3] }
                if ProcessInfo.processInfo.environment["DC192_PAGE"] == "place" { copy(Array(0..<8)) }
                #endif
            }
        }
        .background(Color(uiColor: .systemGroupedBackground))
        .background { shortcuts }
        .background {
            SelectionKeys(escape: { finish(); placing = false },
                          delete: { if selecting && !selection.isEmpty { state.clearScenes(selection.sorted()); finish() } })
                .frame(width: 1, height: 1)
        }
        .safeAreaInset(edge: .top, spacing: 0) { hintBar }
        .safeAreaInset(edge: .bottom, spacing: 0) { if selecting { actionBar } }
        .navigationTitle("Alle Szenen")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar { ConsoleToolbar(state: state) }
    }

    /// Same keys as in the Windows app, for an iPad with a keyboard. Esc and Delete: see SelectionKeys.
    /// Not at the visible buttons: their shortcuts may run with an outdated selection.
    private var shortcuts: some View {
        Group {
            Button("Alle belegten auswählen") { placing = false; selecting = true; selection = Set(recorded) }.keyboardShortcut("a")
            Button("Kopieren") { if !selection.isEmpty { copy(selection.sorted()) } }.keyboardShortcut("c")
            Button("Einfügen") { if !state.clipboard.isEmpty { finish(); placing = true } }.keyboardShortcut("v")
        }
        .opacity(0)
        .accessibilityHidden(true)
    }

    // MARK: rows

    @ViewBuilder private func bankRow(_ b: Int) -> some View {
        let scenes = (0..<Dc192Image.scenesPerBank).map { Dc192Image.sceneIndex(bank: b, scene: $0) }
        if sizeClass == .regular {
            HStack(spacing: grid.tileGap) {
                bankLabel(b, scenes).frame(width: OverviewGrid.labelWidth, alignment: .leading)
                tiles(scenes)
            }
        } else {
            VStack(alignment: .leading, spacing: 6) {
                bankLabel(b, scenes)
                HStack(spacing: grid.tileGap) { tiles(scenes) }
            }
        }
    }

    @ViewBuilder private func bankLabel(_ b: Int, _ scenes: [Int]) -> some View {
        if selecting {
            let all = selection.isSuperset(of: scenes)
            Button { if all { selection.subtract(scenes) } else { selection.formUnion(scenes) } } label: {
                Label("Bank \(b + 1)", systemImage: all ? "checkmark.circle.fill" : "circle").font(.headline).frame(minHeight: 32).contentShape(Rectangle())
            }
            .buttonStyle(.borderless)
            .accessibilityHint("Wählt alle 8 Szenen der Bank aus")
        } else {
            Text("Bank \(b + 1)").font(.headline).foregroundStyle(scenes.contains { state.image.isRecorded($0) } ? .primary : .secondary)
                .frame(minHeight: 32)   // as high as the button above: nothing may move when selecting starts
        }
    }

    private func tiles(_ scenes: [Int]) -> some View {
        ForEach(scenes, id: \.self) { s in
            SceneTile(index: s, selected: s == state.sceneIndex && !placing, checked: selecting ? selection.contains(s) : nil, height: 50) { tap(s) }
                .contextMenu {
                    Button("Bearbeiten", systemImage: "slider.horizontal.3") { open(s) }
                    Button("Kopieren", systemImage: "doc.on.doc") { copy([s]) }
                    if !state.clipboard.isEmpty { Button("Einfügen", systemImage: "doc.on.clipboard") { paste(s) } }
                    Button("Auswählen", systemImage: "checkmark.circle") { placing = false; selecting = true; selection.insert(s) }
                    Button("Alle Kanäle auf 0", systemImage: "lightbulb.slash") { state.darkenScene(s) }
                    if state.image.isRecorded(s) { Button("Leeren", systemImage: "trash", role: .destructive) { state.clearScenes([s]) } }
                }
        }
    }

    // MARK: bars

    @ViewBuilder private var hintBar: some View {
        HStack(spacing: 12) {
            if placing {
                Text(state.clipboard.count == 1 ? "Tippe auf die Szene, in die die Kopie soll." : "Tippe auf die Szene, ab der die \(state.clipboard.count) Szenen eingefügt werden.").bold()
                Spacer(minLength: 0)
                Button("Abbrechen") { placing = false }.buttonStyle(.bordered)
            } else if selecting {
                Text(selection.isEmpty ? "Szenen oder ganze Bänke antippen" : "\(selection.count) ausgewählt")
                Spacer(minLength: 0)
                if selection.isEmpty { Button("Alle belegten") { selection = Set(recorded) }.buttonStyle(.bordered).disabled(recorded.isEmpty) }
                else { Button("Keine") { selection = [] }.buttonStyle(.bordered) }
                Button("Fertig") { finish() }.buttonStyle(.bordered)
            } else {
                Text(sizeClass == .regular ? "Antippen öffnet eine Szene. Mit zwei Fingern darüberstreichen wählt mehrere aus." : "Antippen öffnet, mit zwei Fingern streichen wählt aus.").foregroundStyle(.secondary)
                Spacer(minLength: 0)
                Button("Auswählen") { selecting = true }.buttonStyle(.bordered)
            }
        }
        .font(.callout)
        .padding(.horizontal).padding(.vertical, 8)
        .background(.bar)
    }

    private var actionBar: some View {
        let chosen = selection.sorted()
        let narrow = sizeClass != .regular
        return HStack(spacing: 10) {
            Button { copy(chosen) } label: { Label("Kopieren", systemImage: "doc.on.doc") }.buttonStyle(.bordered)
            Menu {
                ForEach(0..<Dc192Image.chases, id: \.self) { c in
                    Button("Chase \(c + 1) · \(state.chaseSummary(c))") { state.addToChase(c, chosen); finish() }
                }
            }
            label: { Label(narrow ? "Zu Chase" : "Zu Chase hinzufügen", systemImage: "repeat") }
            .buttonStyle(.bordered)
            if !state.colorDevices.isEmpty {
                ColorChooser(title: "Farbe", current: .white, symbol: narrow ? "paintpalette" : nil) { r, g, b in state.applyColor(state.colorDevices, scenes: chosen, r: r, g: g, b: b) }
            }
            Button(role: .destructive) { state.clearScenes(chosen); finish() } label: { Label("Leeren", systemImage: "trash") }.buttonStyle(.bordered)
        }
        .labelStyle(BarLabel(narrow: narrow))
        .controlSize(.large)
        .disabled(selection.isEmpty)
        .frame(maxWidth: .infinity)
        .padding(10)
        .background(.bar)
    }

    // MARK: actions

    private func tap(_ s: Int) {
        let held = keys.flags
        keys.flags = []
        if placing { paste(s) }
        else if held.contains(.shift) {
            let from = anchor ?? state.sceneIndex
            selecting = true
            selection.formUnion(min(from, s)...max(from, s))
            anchor = from
        } else if selecting || held.contains(.command) {
            selecting = true
            if selection.remove(s) == nil { selection.insert(s) }
            anchor = s
        }
        else { open(s) }
    }

    private func open(_ s: Int) {
        state.show(scene: s)
        dismiss()
    }

    private func copy(_ list: [Int]) {
        state.copyScenes(list)
        finish()
        placing = true
    }

    private func paste(_ s: Int) {
        state.pasteScenes(at: s)
        placing = false
    }

    private func finish() {
        selecting = false
        selection = []
        anchor = nil
    }
}

/// Text only on wide screens; on the iPhone a symbol with a small word below, so nothing breaks mid-word.
struct BarLabel: LabelStyle {
    let narrow: Bool
    func makeBody(configuration: Configuration) -> some View {
        if narrow {
            VStack(spacing: 2) { configuration.icon; configuration.title.font(.caption2).lineLimit(1) }
        } else {
            configuration.title
        }
    }
}
