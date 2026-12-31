import AppKit
import SwiftUI

/// Top header button: shows "Import pack..." when unloaded, or active character + "Switch character" when loaded.
struct PackHeaderButton: View {
    @ObservedObject var model: Model
    @Binding var isPresented: Bool
    @State private var hovering = false

    var body: some View {
        let style = model.current
        if let pack = model.pack {
            let current = style.isPack ? pack.byID[style.characterID] : nil
            let badgeChar = current ?? pack.featuredCharacter
            Button { isPresented = true } label: {
                HStack(spacing: 8) {
                    Image(nsImage: badgeChar.portrait(in: pack)).resizable().scaledToFit()
                        .frame(width: 28, height: 28)
                        .background(Color.hex(badgeChar.color).opacity(0.22)).clipShape(Circle())
                    VStack(alignment: .leading, spacing: 0) {
                        Text(L("sekai.choose")).font(.system(size: current == nil ? 12.5 : 10, weight: .semibold))
                            .foregroundStyle(current == nil ? Color.black : model.look.soft)
                        if let current {
                            Text(current.name).font(.system(size: 12.5, weight: .bold))
                        }
                    }.lineLimit(1).minimumScaleFactor(0.8)
                    Image(systemName: "chevron.down").font(.system(size: 10.5, weight: .bold))
                }
                .foregroundStyle(.black).padding(.leading, 5).padding(.trailing, 12).frame(height: 36)
                .background(model.look.card, in: Capsule())
                .overlay(Capsule().stroke(model.look.accent.opacity(hovering ? 1 : 0.35), lineWidth: 1.5))
                .contentShape(Capsule())
            }
            .buttonStyle(.plain).onHover { hovering = $0 }
            .contextMenu {
                Button(L("pack.importZip")) { model.importPackZipDialog() }
                Button(L("pack.importFolder")) { model.choosePackFolderDialog() }
                Divider()
                Button(L("pack.remove"), role: .destructive) { model.unloadPack() }
            }
            .accessibilityLabel(L("sekai.choose")).accessibilityValue(current?.name ?? "")
        } else {
            Menu {
                Button(L("pack.importZip")) { model.importPackZipDialog() }
                Button(L("pack.importFolder")) { model.choosePackFolderDialog() }
            } label: {
                HStack(spacing: 6) {
                    Image(systemName: "plus").font(.system(size: 12, weight: .bold)).foregroundStyle(model.look.accent)
                    Text(L("pack.import")).font(.system(size: 12.5, weight: .semibold)).foregroundStyle(.black)
                }
                .padding(.horizontal, 12).frame(height: 36)
                .background(model.look.card, in: Capsule())
                .overlay(Capsule().stroke(model.look.accent.opacity(hovering ? 1 : 0.35), lineWidth: 1.5))
            }
            .menuStyle(.borderlessButton).fixedSize()
            .onHover { hovering = $0 }
            .accessibilityLabel(L("pack.import"))
        }
    }
}

/// Modal roster overlay for browsing and searching pack characters by group.
struct CharacterPicker: View {
    @ObservedObject var model: Model
    @Binding var isPresented: Bool
    @State private var query = ""
    @FocusState private var searching: Bool

    private struct Group: Identifiable {
        let id: String
        var members: [PackCharacter]
    }

    private func matches(in pack: CharacterPack) -> [PackCharacter] {
        let terms = query.split(whereSeparator: \.isWhitespace)
        guard !terms.isEmpty else { return pack.characters }
        return pack.characters.filter { c in
            let labels = [c.chinese, c.japanese, c.english, c.group] + c.searchNames
            return terms.allSatisfy { term in
                term == String(c.id) || labels.contains { $0.localizedStandardContains(String(term)) }
            }
        }
    }

    private func groups(_ characters: [PackCharacter]) -> [Group] {
        var out: [Group] = []
        for c in characters {
            if let i = out.firstIndex(where: { $0.id == c.group }) { out[i].members.append(c) }
            else { out.append(Group(id: c.group, members: [c])) }
        }
        return out
    }

    private func select(_ c: PackCharacter) {
        model.selectCharacter(c.id)
        isPresented = false
    }

    var body: some View {
        if let pack = model.pack {
            let results = matches(in: pack), look = model.look
            ZStack {
                Color.black.opacity(0.24).ignoresSafeArea().onTapGesture { isPresented = false }
                VStack(spacing: 0) {
                    HStack(spacing: 10) {
                        Text(L("sekai.choose")).font(.system(size: 18, weight: .bold))
                        Text(String(results.count)).font(.system(size: 12, weight: .bold, design: .rounded))
                            .foregroundStyle(look.ink).padding(.horizontal, 8).frame(height: 21)
                            .background(look.accent, in: Capsule())
                        Spacer()
                        HStack(spacing: 6) {
                            Image(systemName: "magnifyingglass").foregroundStyle(look.soft)
                            TextField(L("sekai.search"), text: $query).textFieldStyle(.plain).focused($searching)
                                .onSubmit { if results.count == 1, let c = results.first { select(c) } }
                            if !query.isEmpty {
                                Button { query = ""; searching = true } label: {
                                    Image(systemName: "xmark.circle.fill").foregroundStyle(look.soft)
                                }.accessibilityLabel(L("sekai.clear"))
                            }
                        }
                        .font(.system(size: 13)).padding(.horizontal, 11).frame(width: 210, height: 32)
                        .background(.white, in: Capsule())
                        .overlay(Capsule().strokeBorder(look.accent.opacity(searching ? 0.55 : 0.2)))

                        Menu {
                            Button(L("pack.importZip")) { isPresented = false; DispatchQueue.main.async { model.importPackZipDialog() } }
                            Button(L("pack.importFolder")) { isPresented = false; DispatchQueue.main.async { model.choosePackFolderDialog() } }
                            Divider()
                            Button(L("pack.remove"), role: .destructive) { isPresented = false; model.unloadPack() }
                        } label: {
                            Text(L("pack.change")).font(.system(size: 12, weight: .semibold)).foregroundStyle(.black)
                                .padding(.horizontal, 11).frame(height: 30).background(.black.opacity(0.06), in: Capsule())
                        }.menuStyle(.borderlessButton).fixedSize()

                        Button { isPresented = false } label: {
                            Image(systemName: "xmark").font(.system(size: 12, weight: .bold))
                                .frame(width: 30, height: 30).background(.black.opacity(0.06), in: Circle())
                        }.accessibilityLabel(L("sekai.close")).keyboardShortcut(.cancelAction)
                    }.padding(.horizontal, 18).padding(.vertical, 14)
                    Divider().padding(.horizontal, 18)
                    if results.isEmpty {
                        Label(L("sekai.empty"), systemImage: "magnifyingglass")
                            .font(.system(size: 14, weight: .medium)).foregroundStyle(look.soft)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                    } else {
                        ScrollView {
                            VStack(spacing: 8) {
                                ForEach(groups(results)) { group in
                                    HStack(alignment: .top, spacing: 10) {
                                        Text(group.id.replacingOccurrences(of: "×", with: "×\n")).font(.system(size: 12.5, weight: .bold, design: .rounded))
                                            .foregroundStyle(look.soft).lineLimit(3).minimumScaleFactor(0.85)
                                            .frame(width: 122, alignment: .leading).padding(.top, 14).accessibilityAddTraits(.isHeader)
                                        LazyVGrid(columns: Array(repeating: GridItem(.fixed(142), spacing: 7), count: 4), spacing: 7) {
                                            ForEach(group.members) { c in
                                                CharacterTile(character: c, pack: pack, look: look, selected: model.current.isPack && model.current.characterID == c.id) { select(c) }
                                            }
                                        }
                                    }
                                }
                            }.padding(.horizontal, 18).padding(.vertical, 12)
                        }.scrollBounceBehavior(.basedOnSize).scrollIndicators(.hidden)
                    }
                }
                .frame(width: 768, height: 618).foregroundStyle(.black).buttonStyle(.plain)
                .background(RoundedRectangle(cornerRadius: 22).fill(look.card)
                    .shadow(color: .black.opacity(0.14), radius: 22, y: 8))
            }.onAppear { searching = true }
        }
    }
}

private struct CharacterTile: View {
    let character: PackCharacter
    let pack: CharacterPack
    let look: Look
    let selected: Bool
    let pick: () -> Void
    @State private var hovering = false

    var body: some View {
        let tint = Color.hex(character.color)
        let shape = RoundedRectangle(cornerRadius: 12)
        let labels = character.name.components(separatedBy: " · ")
        Button(action: pick) {
            HStack(spacing: 5) {
                Image(nsImage: character.portrait(in: pack)).resizable().scaledToFit().frame(width: 44, height: 44)
                    .background(tint.opacity(0.19)).clipShape(Circle())
                    .overlay(alignment: .bottomTrailing) {
                        if selected {
                            Image(systemName: "checkmark").font(.system(size: 9, weight: .heavy))
                                .foregroundStyle(look.ink).frame(width: 16, height: 16)
                                .background(look.accent, in: Circle()).overlay(Circle().stroke(.white, lineWidth: 1.5))
                        }
                    }
                VStack(alignment: .leading, spacing: 1) {
                    Text(labels[0]).font(.system(size: 12, weight: selected ? .bold : .semibold))
                        .lineLimit(2).minimumScaleFactor(0.78)
                    if labels.count == 2 {
                        Text(labels[1]).font(.system(size: 10.5, weight: .bold, design: .rounded)).foregroundStyle(look.soft)
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(.horizontal, 6).frame(height: 52)
            .background(look.tile, in: shape)
            .overlay(shape.strokeBorder(look.accent.opacity(selected ? 1 : hovering ? 0.55 : 0), lineWidth: 2))
            .contentShape(shape)
        }
        .onHover { hovering = $0 }
        .accessibilityLabel(character.name).accessibilityAddTraits(selected ? .isSelected : [])
        .help(character.name + " · " + character.group)
    }
}

/// Right-hand settings panel for 3D pack characters (expressions, solo/duet voice, outline, caption).
struct PackSettings: View {
    @ObservedObject var model: Model
    @Binding var tab: Int
    let audition: () -> Void
    @State private var faces = [PackExpression: NSImage]()

    private func loadFaces(for style: Style) {
        guard let pack = model.pack else { faces = [:]; return }
        var previews = [PackExpression: NSImage]()
        for e in PackExpression.allCases where e != .auto {
            var preview = style
            preview.expression = e.rawValue
            previews[e] = Still.head(preview, px: 96, pack: pack).map { NSImage(cgImage: $0, size: NSSize(width: 46, height: 46)) }
        }
        faces = previews
    }

    private var items: [Tiles.Item] {
        PackExpression.allCases.map { e in
            Tiles.Item(id: e.rawValue, label: L("pack." + e.rawValue),
                       symbol: e == .auto ? "sparkles" : nil,
                       picture: faces[e], on: model.current.packExpression == e,
                       pick: { model.edit { $0.expression = e == .auto ? nil : e.rawValue } })
        }
    }

    var body: some View {
        let s = model.current, look = model.look, open = tab == 5 ? 5 : 0
        VStack(spacing: 8) {
            HStack(spacing: 6) {
                forTab(0, "tab.style", "face.smiling")
                forTab(5, "tab.cursor", "cursorarrow")
            }
            ScrollView {
                if open == 5 { CursorSettings(model: model).padding(14) }
                else {
                    VStack(alignment: .leading, spacing: 14) {
                        Tiles(label: L("pack.expression"), look: look, tint: s.packExpression == .auto ? look.ink : look.accent, items: items, across: 3)
                        if let pack = model.pack {
                            PackVoiceControls(model: model, pack: pack, number: s.characterID, audition: audition).id("\(pack.root.path)-\(s.characterID)")
                        }
                        VStack(alignment: .leading, spacing: 5) {
                            Text(L("edit.name")).font(.system(size: 12.5, weight: .semibold))
                            TextField("", text: Binding(get: { model.current.titleFor(model.pack) }, set: { name in
                                if name != model.current.titleFor(model.pack) { model.edit { $0.name = name } }
                            })).textFieldStyle(.plain).font(.system(size: 13)).padding(.horizontal, 10).frame(height: 32)
                                .background(RoundedRectangle(cornerRadius: 10).fill(.white))
                                .overlay(RoundedRectangle(cornerRadius: 10).stroke(.black.opacity(0.16)))
                        }
                        StyleEditor(model: model, tab: 4)
                    }.padding(14)
                }
            }.id(open).background(RoundedRectangle(cornerRadius: 16).fill(look.card))
        }
        .onChange(of: "\(model.pack?.root.path ?? "")-\(s.characterID)", initial: true) { _, _ in loadFaces(for: s) }
    }

    private func forTab(_ index: Int, _ key: String, _ icon: String) -> some View {
        let selected = (index == 5) == (tab == 5)
        return Button { tab = index } label: {
            Label(L(key), systemImage: icon).font(.system(size: 13, weight: .semibold))
                .frame(maxWidth: .infinity).frame(height: 44)
                .foregroundStyle(selected ? model.look.ink : .black)
                .background(RoundedRectangle(cornerRadius: 14).fill(selected ? model.look.accent : model.look.card))
        }.buttonStyle(.plain)
    }
}

private struct PackVoiceControls: View {
    @ObservedObject var model: Model
    let pack: CharacterPack
    let number: Int
    let audition: () -> Void

    private func select(_ value: PackVoiceMode) {
        guard model.current.characterID == number else { return }
        model.chooseVoice(value, for: number)
        audition()
    }

    var body: some View {
        let mode = model.voiceMode(number), partners = pack.partners(number)
        let paired = !partners.isEmpty && mode != model.soloMode(number)
        VStack(spacing: 5) {
            HStack(spacing: 8) {
                Text(L("pack.voice")).font(.system(size: 12.5, weight: .semibold))
                if !partners.isEmpty {
                    Picker("", selection: Binding(get: { paired }, set: { pair in
                        let preferred = pack.byID[number]?.preferredPartner
                        let first = partners.first(where: { $0.id == preferred }) ?? partners[0]
                        select(pair ? (model.lastDuet(number) ?? .duet(first.id, nil)) : model.soloMode(number))
                    })) {
                        Text(L("sekai.solo")).tag(false)
                        Text(L("sekai.duet")).tag(true)
                    }.labelsHidden().pickerStyle(.segmented)
                } else { Spacer() }
                let title = L(model.voiceEnabled ? "sekai.preview" : "sekai.unmute")
                Button {
                    if !model.voiceEnabled { model.voiceEnabled = true }
                    audition()
                } label: {
                    Image(systemName: model.voiceEnabled ? "speaker.wave.2.fill" : "speaker.slash.fill")
                        .frame(width: 30, height: 30).foregroundStyle(model.look.ink)
                        .background(Circle().fill(model.look.accent))
                }.buttonStyle(.plain).accessibilityLabel(title).help(title)
            }
            if case .duet(let other, let key) = mode, let partnerChar = pack.byID[other] {
                HStack(spacing: 6) {
                    Image(nsImage: partnerChar.portrait(in: pack)).resizable().frame(width: 30, height: 30)
                        .background(.white).clipShape(Circle())
                    Picker(L("sekai.partner"), selection: Binding(get: { other }, set: { select(.duet($0, nil)) })) {
                        ForEach(partners) { partner in Text(partner.name).tag(partner.id) }
                    }.labelsHidden().frame(maxWidth: .infinity)
                    Picker(L("sekai.duet"), selection: Binding(get: { key ?? "random" }, set: {
                        select(.duet(other, $0 == "random" ? nil : $0))
                    })) {
                        Text(L("sekai.randomLine")).tag("random")
                        ForEach(pack.dialogue(number, other), id: \.key) { line in
                            Text(line.label).tag(line.key)
                        }
                    }.labelsHidden().frame(maxWidth: .infinity)
                }
            } else {
                Picker(L("pack.voice"), selection: Binding(get: { model.soloMode(number) }, set: select)) {
                    Text(L("pack.clipRandom")).tag(PackVoiceMode.random)
                    ForEach(pack.solos(number), id: \.self) { voice in
                        Text(voice.label).tag(PackVoiceMode.fixed(voice))
                    }
                }.labelsHidden().frame(maxWidth: .infinity)
            }
        }.pickerStyle(.menu).font(.system(size: 12.5))
    }
}
