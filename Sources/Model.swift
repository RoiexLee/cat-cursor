import AppKit
import Combine
import ServiceManagement
import UniformTypeIdentifiers

private struct PackStateData: Codable {
    var solos: [String: String] = [:]
    var duets: [String: String] = [:]
    var lastDuets: [String: String] = [:]
    var muted: [Int] = []
    var characterStyles: [String: Style] = [:]
}

final class Model: ObservableObject {
    /// Tests set CATCURSOR_DIR and get their own settings, so they never touch the real ones.
    private let d = ProcessInfo.processInfo.environment["CATCURSOR_DIR"] == nil ? UserDefaults.standard : UserDefaults(suiteName: "local.catcursor.test")!
    private let file = Store.folder.appendingPathComponent("styles.json")
    private let packStateFile = Store.folder.appendingPathComponent("pack-state.json")
    @Published var custom: [Style] = [] { didSet { scheduleSave() } }
    @Published var selected: String {
        didSet {
            if oldValue != selected { Sounds.shared.cancelVoice() }
            d.set(selected, forKey: "selected")
            changed()
        }
    }
    @Published var enabled: Bool {
        didSet {
            if !enabled { Sounds.shared.cancelVoice() }
            d.set(enabled, forKey: "enabled")
            onToggle?(enabled)
        }
    }
    @Published var size: Double { didSet { d.set(size, forKey: "size") } }
    @Published var opacity: Double { didSet { d.set(opacity, forKey: "opacity") } }
    @Published var hidePointer: Bool { didSet { d.set(hidePointer, forKey: "hidePointer") } }
    @Published var showDot: Bool { didSet { d.set(showDot, forKey: "showDot") } }
    @Published var hideTyping: Bool { didSet { d.set(hideTyping, forKey: "hideTyping") } }
    @Published var naps: Bool { didSet { d.set(naps, forKey: "naps") } }
    @Published var sounds: Bool { didSet { d.set(sounds, forKey: "sounds") } }
    @Published var soundVolume: Double { didSet { d.set(soundVolume, forKey: "soundVolume") } }
    @Published var language: String { didSet { d.set(language, forKey: "language"); Lang.use(language); onLanguage?() } }     // "" follows the computer
    @Published var look: Look { didSet { d.set(look.rawValue, forKey: "look"); Look.now = look; onLook?() } }
    @Published var toy: Plaything { didSet { d.set(toy.rawValue, forKey: "toy") } }      // what it plays with when left alone
    @Published var packProp: String { didSet { d.set(packProp, forKey: "packProp") } }
    @Published var perch: Bool { didSet { d.set(perch, forKey: "perch") } }
    @Published var musicCheer: Bool { didSet { d.set(musicCheer, forKey: "musicCheer") } }
    @Published var loginError: String?
    @Published var pack: CharacterPack?
    var onToggle: ((Bool) -> Void)?, onStyle: (() -> Void)?, onLanguage: (() -> Void)?, onLook: (() -> Void)?
    private var saving: DispatchWorkItem?

    private var packSlots: [String: Style] = [:]
    private var solos: [Int: PackVoiceMode] = [:]
    private var duets: [Int: PackVoiceMode] = [:]
    private var lastDuets: [Int: PackVoiceMode] = [:]
    private var muted = Set<Int>()
    private var savedSlotStyles: [String: Style] = [:]
    private var rawSolos: [String: String] = [:]
    private var rawDuets: [String: String] = [:]
    private var rawLastDuets: [String: String] = [:]

    init() {
        d.register(defaults: ["selected": "midnight", "enabled": true, "size": 72, "opacity": 1, "hidePointer": true, "showDot": true, "hideTyping": true, "naps": true, "sounds": true, "soundVolume": 0.5, "packPath": "", "packProp": "", "perch": false, "musicCheer": true])
        selected = d.string(forKey: "selected") ?? "midnight"; enabled = d.bool(forKey: "enabled")
        size = d.double(forKey: "size"); opacity = d.double(forKey: "opacity")
        hidePointer = d.bool(forKey: "hidePointer"); showDot = d.bool(forKey: "showDot"); hideTyping = d.bool(forKey: "hideTyping"); naps = d.bool(forKey: "naps")
        sounds = d.bool(forKey: "sounds"); soundVolume = d.double(forKey: "soundVolume")
        look = Look(rawValue: d.string(forKey: "look") ?? "") ?? .yarn; toy = Plaything(rawValue: d.string(forKey: "toy") ?? "") ?? .yarn
        packProp = d.string(forKey: "packProp") ?? ""; perch = d.bool(forKey: "perch"); musicCheer = d.bool(forKey: "musicCheer")
        language = d.string(forKey: "language") ?? ""; Lang.use(language); Look.now = look
        if let x = try? Data(contentsOf: file) {
            if let l = try? JSONDecoder().decode([Style].self, from: x) { custom = l }
            else { try? FileManager.default.copyItem(at: file, to: Store.folder.appendingPathComponent("styles-unreadable-\(Int(Date().timeIntervalSince1970)).json")) }
        }
        loadPackState()
        let envPack = ProcessInfo.processInfo.environment["CATCURSOR_PACK"]
        let initialPath = (envPack?.isEmpty == false ? envPack : d.string(forKey: "packPath")) ?? ""
        if !initialPath.isEmpty {
            do {
                let loaded = try CharacterPack(root: URL(fileURLWithPath: initialPath), verifyMeshes: false)
                attachPack(loaded, persist: false)
            } catch {
                NSLog("Cat Cursor: skipped saved pack at %@: %@", initialPath, error.localizedDescription)
            }
        }
    }

    private func loadPackState() {
        guard let data = try? Data(contentsOf: packStateFile),
              let state = try? JSONDecoder().decode(PackStateData.self, from: data) else { return }
        rawSolos = state.solos; rawDuets = state.duets; rawLastDuets = state.lastDuets
        muted = Set(state.muted); savedSlotStyles = state.characterStyles
    }

    private func attachPack(_ loaded: CharacterPack?, persist: Bool) {
        pack = loaded
        CharacterPack.active = loaded
        packSlots.removeAll(); solos.removeAll(); duets.removeAll(); lastDuets.removeAll()
        if let loaded {
            for c in loaded.characters {
                var def = Style.forPack(c, in: loaded)
                if let saved = savedSlotStyles[def.id], saved.id == def.id, saved.isPack, saved.characterID == c.id {
                    def = saved
                }
                packSlots[def.id] = def
                let key = String(c.id)
                if let rs = rawSolos[key], let m = PackVoiceMode(saved: rs, for: c.id, in: loaded) {
                    if case .duet = m { } else { solos[c.id] = m }
                }
                if let rd = rawDuets[key], let m = PackVoiceMode(saved: rd, for: c.id, in: loaded), case .duet = m {
                    duets[c.id] = m
                }
                if let rl = rawLastDuets[key], let m = PackVoiceMode(saved: rl, for: c.id, in: loaded), case .duet = m {
                    lastDuets[c.id] = m
                }
            }
            if persist { d.set(loaded.root.path, forKey: "packPath") }
        } else if persist {
            d.set("", forKey: "packPath")
        }
    }

    @discardableResult
    func loadPackDirectory(_ url: URL) throws -> CharacterPack {
        let loaded = try CharacterPack(root: url, verifyMeshes: true)
        Sounds.shared.cancelVoice()
        PackRenderer.shared.clearModels()
        attachPack(loaded, persist: true)
        selected = "pack-\(loaded.featured)"
        if !loaded.props.isEmpty && packProp.isEmpty && toy == .yarn { packProp = loaded.props[0].id }
        scheduleSave()
        return loaded
    }

    @discardableResult
    func importPackZip(_ url: URL) throws -> CharacterPack {
        let loaded = try CharacterPack.importZip(url)
        Sounds.shared.cancelVoice()
        PackRenderer.shared.clearModels()
        attachPack(loaded, persist: true)
        selected = "pack-\(loaded.featured)"
        if !loaded.props.isEmpty && packProp.isEmpty && toy == .yarn { packProp = loaded.props[0].id }
        scheduleSave()
        return loaded
    }

    func importPackZipDialog() {
        let p = NSOpenPanel()
        p.allowedContentTypes = [.zip]
        p.canChooseFiles = true; p.canChooseDirectories = false
        p.message = L("pack.importZip")
        guard p.runModal() == .OK, let u = p.url else { return }
        do {
            let loaded = try importPackZip(u)
            tell(L("pack.loaded", ["count": "\(loaded.characters.count)"]))
        } catch {
            tell(L("pack.bad", ["reason": error.localizedDescription]))
        }
    }

    func choosePackFolderDialog() {
        let p = NSOpenPanel()
        p.canChooseFiles = false; p.canChooseDirectories = true
        p.message = L("pack.importFolder")
        guard p.runModal() == .OK, let u = p.url else { return }
        do {
            let loaded = try loadPackDirectory(u)
            tell(L("pack.loaded", ["count": "\(loaded.characters.count)"]))
        } catch {
            tell(L("pack.bad", ["reason": error.localizedDescription]))
        }
    }

    func unloadPack() {
        Sounds.shared.cancelVoice()
        PackRenderer.shared.clearModels()
        let wasPack = current.isPack
        attachPack(nil, persist: true)
        if !packProp.isEmpty { packProp = "" }
        if wasPack { selected = "midnight" } else { changed() }
        scheduleSave()
    }

    private func isStyleAvailable(_ s: Style) -> Bool {
        !s.isPack || (pack?.byID[s.characterID] != nil)
    }
    private var availableCustom: [Style] { custom.filter(isStyleAvailable) }

    var all: [Style] {
        guard let pack else { return Style.builtins + availableCustom }
        return Style.builtins + pack.characters.compactMap { packSlots["pack-\($0.id)"] } + availableCustom
    }
    var current: Style {
        if pack != nil, let slot = packSlots[selected] { return slot }
        return availableCustom.first { $0.id == selected } ?? Style.builtins.first { $0.id == selected } ?? Style.builtins[0]
    }
    var gallery: [Style] {
        var list: [Style] = []
        if let pack {
            let slotKey = current.isPack && packSlots[current.characterSlot] != nil ? current.characterSlot : "pack-\(pack.featured)"
            if let lead = packSlots[slotKey] { list.append(lead) }
        }
        list.append(contentsOf: availableCustom.reversed())
        list.append(contentsOf: Style.builtins)
        return list
    }

    func selectCharacter(_ id: Int) {
        guard pack?.byID[id] != nil else { return }
        selected = "pack-\(id)"
    }

    func packDefaults(_ target: Style? = nil) -> Style {
        let active = target ?? current
        guard active.isPack, let pack, let c = pack.byID[active.characterID] else { return Style.builtins[0] }
        var def = Style.forPack(c, in: pack)
        if !active.isPackSlot { def.id = active.id; def.name = active.name }
        return def
    }

    func resetPackStyle() {
        guard current.isPack, pack != nil else { return }
        let def = packDefaults(current)
        edit {
            $0.name = def.name; $0.fur = def.fur; $0.fur2 = def.fur2; $0.outline = def.outline
            $0.outlineWidth = def.outlineWidth; $0.accent = def.accent; $0.word = def.word; $0.expression = def.expression
        }
    }

    /// Changing a built-in style makes a copy first, so the originals always stay.
    /// Each loaded pack character keeps its own editable slot.
    func edit(_ change: (inout Style) -> Void) {
        var s = current; let old = s; change(&s)
        guard s != old else { return }
        if old.isPackSlot, let pack, packSlots[old.id] != nil {
            guard s.id == old.id, s.characterID == old.characterID else { return }
            objectWillChange.send()
            packSlots[old.id] = s
            let def = Style.forPack(pack.byID[old.characterID]!, in: pack)
            if s == def { savedSlotStyles.removeValue(forKey: old.id) } else { savedSlotStyles[old.id] = s }
            scheduleSave(); changed()
            return
        }
        if s.isBuiltin { s.id = UUID().uuidString; if s.name == old.name { s.name = L("edit.copyName", ["name": old.titleFor(pack)]) }; custom.append(s); selected = s.id }
        else if let i = custom.firstIndex(where: { $0.id == s.id }) { custom[i] = s; changed() }
    }
    func add(_ s: Style) { custom.append(s); selected = s.id }
    func duplicate() { var s = current; s.id = UUID().uuidString; s.name = Model.copyName(current.titleFor(pack)); add(s) }
    /// "My Fox", and not "My My Fox" for a copy of a copy.
    static func copyName(_ n: String) -> String {
        let around = L("edit.copyName").components(separatedBy: "{name}"), a = around.first ?? "", b = around.last ?? ""
        return !(a + b).isEmpty && n.hasPrefix(a) && n.hasSuffix(b) && n.count > a.count + b.count ? n : L("edit.copyName", ["name": n])
    }
    func remove(_ s: Style) {
        custom.removeAll { $0.id == s.id }
        if selected == s.id {
            selected = s.isPack && pack != nil && packSlots[s.characterSlot] != nil ? s.characterSlot : "midnight"
        }
    }

    // ---- Voice preferences for pack characters
    func soloMode(_ id: Int) -> PackVoiceMode {
        if let m = solos[id] { return m }
        if let pack, id == pack.featured { return .fixed(pack.defaultTake) }
        return .random
    }
    func lastDuet(_ id: Int) -> PackVoiceMode? { duets[id] ?? lastDuets[id] }
    func voiceMode(_ id: Int) -> PackVoiceMode { duets[id] ?? soloMode(id) }
    var activeVoice: PackVoiceMode? {
        guard current.isPack, let pack, pack.byID[current.characterID] != nil else { return nil }
        return voiceMode(current.characterID)
    }

    func chooseVoice(_ value: PackVoiceMode, for id: Int) {
        guard pack != nil else { return }
        objectWillChange.send()
        let key = String(id)
        if case .duet = value {
            duets[id] = value; rawDuets[key] = value.rawValue
        } else {
            if let prev = duets[id] { lastDuets[id] = prev; rawLastDuets[key] = prev.rawValue }
            duets.removeValue(forKey: id); rawDuets.removeValue(forKey: key)
            solos[id] = value; rawSolos[key] = value.rawValue
        }
        scheduleSave(); changed()
    }

    var voiceEnabled: Bool {
        get { current.isPack ? !muted.contains(current.characterID) : sounds }
        set {
            if current.isPack {
                objectWillChange.send()
                if newValue { muted.remove(current.characterID) }
                else { muted.insert(current.characterID); Sounds.shared.cancelVoice() }
                scheduleSave(); changed()
                return
            }
            sounds = newValue
        }
    }

    func canPlay(_ a: Act) -> Bool { a == .meow ? voiceEnabled : sounds }
    func actionLabel(_ a: Act) -> String {
        if a == .meow, case .duet = activeVoice { return L("sekai.duet") }
        return current.moveLabel(a, pack: pack)
    }

    func choosePicture() {
        let p = NSOpenPanel(); p.allowedContentTypes = [.png, .jpeg, .gif, .webP, .heic, .tiff]; p.message = L("picture.pick")
        guard p.runModal() == .OK, let u = p.url else { return }
        let name = UUID().uuidString + "." + u.pathExtension
        do { try FileManager.default.copyItem(at: u, to: Store.folder.appendingPathComponent(name)); edit { $0.animal = .picture; $0.imageFile = name } }
        catch { NSAlert(error: error).runModal() }
    }

    // ---- languages
    func addLanguage() {
        let p = NSOpenPanel(); p.allowedContentTypes = [.json]; p.message = L("language.pick")
        guard p.runModal() == .OK, let u = p.url else { return }
        do {
            let l = try Lang.add(u), e = Lang.english?.texts ?? [:], total = e.keys.filter { Language.base($0) == $0 }.count
            language = l.id; tell(L("language.added", ["name": l.name, "done": "\(l.texts.keys.filter { e[$0] != nil && Language.base($0) == $0 }.count)", "total": "\(total)"]))
        } catch { tell(L("language.bad", ["reason": (error as? Language.Problem).map { L($0 == .json ? "language.badJson" : "language.badEmpty") } ?? error.localizedDescription])) }
    }
    func createLanguage() {
        let p = NSSavePanel(); p.allowedContentTypes = [.json]; p.nameFieldStringValue = "my-language.json"
        guard p.runModal() == .OK, let u = p.url else { return }
        do { try Lang.template().write(to: u, atomically: true, encoding: .utf8); NSWorkspace.shared.activateFileViewerSelecting([u]); tell(L("language.created")) } catch { NSAlert(error: error).runModal() }
    }
    func removeLanguage() { if let l = Lang.now, l.file != nil { do { try Lang.remove(l); language = "" } catch { NSAlert(error: error).runModal() } } }
    private func tell(_ s: String) { let a = NSAlert(); a.messageText = s; a.runModal() }

    var atLogin: Bool {
        get { SMAppService.mainApp.status == .enabled }
        set {
            objectWillChange.send(); loginError = nil
            do { if newValue { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() } } catch { loginError = error.localizedDescription }
        }
    }
    func sound(_ a: Act, animator: Animator? = nil) {
        guard canPlay(a) else { return }
        if a == .meow, current.isPack, let pack, pack.byID[current.characterID] != nil {
            let voice = (animator?.activeVoice?.number == current.characterID ? animator?.activeVoice : nil)
                ?? activeVoice?.pick(for: current.characterID, in: pack)
            if let voice {
                Sounds.shared.playVoice(pack.voiceURL(voice), volume: soundVolume, owner: animator.map(ObjectIdentifier.init))
            }
            return
        }
        Sounds.shared.play(a, current.animal, volume: soundVolume)
    }
    private func changed() { onStyle?() }
    private func scheduleSave() {
        saving?.cancel(); let w = DispatchWorkItem { [weak self] in self?.save() }; saving = w
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.4, execute: w)
    }
    func save() {
        if let x = try? JSONEncoder().encode(custom) { try? x.write(to: file, options: .atomic) }
        let hasPackState = !savedSlotStyles.isEmpty || !rawSolos.isEmpty || !rawDuets.isEmpty || !rawLastDuets.isEmpty || !muted.isEmpty
        if hasPackState || FileManager.default.fileExists(atPath: packStateFile.path) {
            let state = PackStateData(solos: rawSolos, duets: rawDuets, lastDuets: rawLastDuets, muted: Array(muted), characterStyles: savedSlotStyles)
            if let x = try? JSONEncoder().encode(state) { try? x.write(to: packStateFile, options: .atomic) }
        }
    }
}
