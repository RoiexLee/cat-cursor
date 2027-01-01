import AppKit
import AVFoundation
import Foundation
import ImageIO
import simd

struct PackError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

struct PackCharacter: Identifiable, Hashable, Decodable {
    let id: Int
    let chinese, japanese, english, color: String
    let groups: [String: String]
    let unitSearchNames: [String]?
    let preferredPartner: Int?
    let portraitSide, portraitTop: CGFloat?
    let fur, fur2, accent: String?

    var name: String {
        switch Lang.now?.code {
        case "zh-Hans", "zh-CN": return chinese
        case "ja": return japanese
        default: return english
        }
    }
    var group: String { CharacterPack.localized(groups) ?? "" }
    var searchNames: [String] { unitSearchNames ?? [] }

    func directory(in pack: CharacterPack) -> URL {
        pack.root.appendingPathComponent("Models/\(id)", isDirectory: true)
    }
    func portrait(in pack: CharacterPack) -> NSImage {
        pack.cachedImage(directory(in: pack).appendingPathComponent("portrait.png"))
    }
    func thumbnail(for s: Style, in pack: CharacterPack) -> NSImage? {
        guard s.isPack else { return nil }
        let base = Style.forPack(self, in: pack)
        guard s.packExpression == .auto && s.outline == base.outline && abs(s.outlineWidth - base.outlineWidth) < 0.01 else { return nil }
        return pack.cachedImage(directory(in: pack).appendingPathComponent("thumb.png"))
    }
}

enum PackPropKind: String, Decodable, Hashable {
    case cheer, ball, plush, float
}

struct PackProp: Identifiable, Hashable, Decodable {
    let id: String
    let kind: PackPropKind
    let names: [String: String]
    let image: String
    let glow: String?
    let tintByCharacter: Bool?
    let perCharacter: String?
    let scale: Float?

    var name: String { CharacterPack.localized(names) ?? id }
    var tint: Bool { tintByCharacter ?? false }
    var scaleFactor: Float { scale ?? 1 }
}

struct PackRig: Decodable {
    struct Joint: Decodable {
        let name: String, parent: Int, pivot: V3
    }
    struct Sample: Decodable {
        var sway, height, leftY, leftZ, rightY, rightZ, nod, turn, leftArm, rightArm: Float
    }
    static let rightHip = 38, leftHip = 42, humanoidCount = 46
    let number: Int, vertices: Int, counts: [Int], joints: [Joint], hair: [Int], tracks: [String: [Sample]]

    static func load(_ dir: URL, number: Int) throws -> (PackRig, Data) {
        let json = try CharacterPack.read(dir.appendingPathComponent("rig.json"), limit: 8_000_000)
        let rig = try JSONDecoder().decode(Self.self, from: json)
        guard rig.number == number else { throw PackError("Wrong rig in model \(number).") }
        try rig.validate()
        let indexStart = rig.vertices * 64
        let size = indexStart + rig.counts.reduce(0, +) * 2
        let mesh = try CharacterPack.read(dir.appendingPathComponent("mesh.bin"), limit: size)
        guard mesh.count == size else { throw PackError("Truncated mesh for model \(number).") }
        try mesh.withUnsafeBytes { (bytes: UnsafeRawBufferPointer) in
            for base in stride(from: 0, to: indexStart, by: 64) {
                for field in stride(from: 0, to: 48, by: 4) {
                    guard bytes.loadUnaligned(fromByteOffset: base + field, as: Float.self).isFinite else {
                        throw PackError("Invalid vertex in model \(number).")
                    }
                }
                for field in stride(from: 48, to: 64, by: 4) {
                    guard bytes.loadUnaligned(fromByteOffset: base + field, as: UInt32.self) < rig.joints.count else {
                        throw PackError("Invalid joint index in model \(number).")
                    }
                }
            }
            for offset in stride(from: indexStart, to: size, by: 2) {
                guard bytes.loadUnaligned(fromByteOffset: offset, as: UInt16.self) < rig.vertices else {
                    throw PackError("Invalid triangle index in model \(number).")
                }
            }
        }
        return (rig, mesh)
    }

    private func validate() throws {
        func require(_ condition: Bool, _ message: String = "Invalid rig") throws {
            guard condition else { throw PackError("\(message) in model \(number).") }
        }
        try require(number > 0 && vertices > 0 && vertices <= Int(UInt16.max) + 1)
        try require(counts.count == 3 && counts.allSatisfy { $0 > 0 && $0 <= 3_000_000 && $0 % 3 == 0 })
        try require(joints.count >= Self.humanoidCount && joints.count <= 1024)
        var expectedHair = [Int]()
        var onHead = [Bool](repeating: false, count: joints.count)
        for (i, j) in joints.enumerated() {
            try require(i == 0 ? j.parent == -1 : (j.parent >= 0 && j.parent < i))
            try require(j.pivot.x.isFinite && j.pivot.y.isFinite && j.pivot.z.isFinite)
            if j.name.contains("_skirt_") && j.name.hasSuffix("_01") {
                try require(j.pivot.x * j.pivot.x + j.pivot.z * j.pivot.z > 0)
            }
            onHead[i] = i == 37 || (i > 0 && onHead[j.parent])
            if onHead[i] && j.name.lowercased().contains("hair") &&
                !j.name.hasSuffix("_offset") && !j.name.hasSuffix("_end") {
                expectedHair.append(i)
            }
        }
        try require(hair == expectedHair, "Incorrect hair chains for \(number)")
        func check(_ i: Int, _ name: String, _ parent: Int) throws {
            try require(joints[i].name == name && joints[i].parent == parent, "Unexpected joint \(i) in \(number)")
        }
        try check(0, "Hips", -1); try check(1, "Spine", 0); try check(2, "Spine1", 1); try check(37, "Head", 2)
        for (side, arm, hip) in [("Left", 3, Self.leftHip), ("Right", 20, Self.rightHip)] {
            try check(arm, side + "Arm", 2); try check(arm + 1, side + "ForeArm", arm); try check(arm + 2, side + "Hand", arm + 1)
            for (n, finger) in ["Thumb", "Index", "Middle", "Ring", "Pinky"].enumerated() {
                let i = arm + 3 + n * 2
                try check(i, side + "Hand" + finger + "1", arm + 2); try check(i + 1, side + "Hand" + finger + "2", i)
            }
            try check(hip, side + "UpLeg", 0); try check(hip + 1, side + "Leg", hip)
            try check(hip + 2, side + "Foot", hip + 1); try check(hip + 3, side + "Foot_end", hip + 2)
            for i in hip...(hip + 1) {
                try require(joints[i].pivot.y > joints[i + 1].pivot.y, "Degenerate leg in \(number)")
            }
        }
        for key in ["idle", "walk", "run", "pose", "surprise", "joy"] {
            try require((tracks[key]?.count ?? 0) >= 2, "Missing track \(key)")
        }
    }

    func sample(_ name: String, _ phase: Float) -> Sample {
        let track = tracks[name]!
        let u = clamp01(phase) * Float(track.count - 1)
        let i = min(Int(u), track.count - 2), a = track[i], b = track[i + 1]
        func v(_ k: KeyPath<Sample, Float>) -> Float { mix(a[keyPath: k], b[keyPath: k], u - Float(i)) }
        return Sample(sway: v(\.sway), height: v(\.height), leftY: v(\.leftY), leftZ: v(\.leftZ),
                      rightY: v(\.rightY), rightZ: v(\.rightZ), nod: v(\.nod), turn: v(\.turn),
                      leftArm: v(\.leftArm), rightArm: v(\.rightArm))
    }
}

/// Runtime-loaded Character Pack v1/v2 instance. Supports hot-loading folders or .zip archives and clean unloading.
final class CharacterPack: Equatable {
    struct Manifest: Decodable {
        let format, featured: Int
        let characters: [PackCharacter]
        let props: [PackProp]?
        let cheer: [String: String]
        let shortcut, reactions: [String: String]?
    }

    static var active: CharacterPack?

    let root: URL
    let manifest: Manifest
    let lines: [VoiceLine]
    let byID: [Int: PackCharacter]
    let props: [PackProp]
    let propsByID: [String: PackProp]
    let voicesByFile: [String: VoiceLine]
    private let byRole: [Int: [Int: [VoiceLine]]]
    private let imageLock = NSLock()
    private var images: [URL: NSImage] = [:]
    private var cgImages: [URL: CGImage] = [:]

    var featured: Int { manifest.featured }
    var characters: [PackCharacter] { manifest.characters }
    var featuredCharacter: PackCharacter { byID[featured]! }
    var defaultTake: VoiceLine { solos(featured)[0] }

    func findProp(_ id: String?) -> PackProp? {
        guard let id, !id.isEmpty else { return nil }
        return propsByID[id]
    }
    var defaultBallProp: PackProp? { props.first { $0.kind == .ball } }
    var defaultCheerProp: PackProp? { props.first { $0.kind == .cheer } }

    func propImageURL(_ prop: PackProp, characterID: Int) -> URL? {
        if let template = prop.perCharacter, characterID > 0 {
            let rel = template.replacingOccurrences(of: "{id}", with: String(characterID))
            if let cand = try? Self.safeRelativeURL(root, rel), FileManager.default.fileExists(atPath: cand.path) {
                return cand
            }
        }
        return try? Self.safeRelativeURL(root, prop.image)
    }

    func propGlowURL(_ prop: PackProp) -> URL? {
        guard let glow = prop.glow, !glow.isEmpty else { return nil }
        return try? Self.safeRelativeURL(root, glow)
    }

    static func == (lhs: CharacterPack, rhs: CharacterPack) -> Bool { lhs.root == rhs.root }

    static func localized(_ texts: [String: String]) -> String? {
        let code = Lang.now?.code ?? "en"
        return texts[code == "zh-CN" ? "zh-Hans" : code] ?? texts["en"]
    }

    func solos(_ n: Int) -> [VoiceLine] { byRole[n]?[0] ?? [] }
    func dialogue(_ n: Int, _ p: Int) -> [VoiceLine] { byRole[n]?[p] ?? [] }
    func partners(_ n: Int) -> [PackCharacter] {
        guard let map = byRole[n], let role = byID[n] else { return [] }
        let cast = characters.filter { map[$0.id] != nil }
        return cast.filter { $0.group == role.group } + cast.filter { $0.group != role.group }
    }
    func voiceURL(_ line: VoiceLine) -> URL {
        root.appendingPathComponent("Voices/" + line.filename)
    }
    func cachedImage(_ url: URL) -> NSImage {
        imageLock.lock(); defer { imageLock.unlock() }
        if let hit = images[url] { return hit }
        let img = NSImage(contentsOf: url) ?? NSImage()
        images[url] = img
        return img
    }
    func cachedCGImage(_ url: URL) -> CGImage? {
        imageLock.lock(); defer { imageLock.unlock() }
        if let hit = cgImages[url] { return hit }
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil),
              let cg = CGImageSourceCreateImageAtIndex(src, 0, nil) else { return nil }
        cgImages[url] = cg
        return cg
    }

    /// Resolves a chosen folder, transparently entering a single wrapper subfolder if it contains pack.json.
    static func resolveDirectory(_ url: URL) throws -> URL {
        let fm = FileManager.default
        let resolved = url.standardizedFileURL.resolvingSymlinksInPath()
        var isDir: ObjCBool = false
        guard fm.fileExists(atPath: resolved.path, isDirectory: &isDir), isDir.boolValue else {
            throw PackError("Directory not found: \(resolved.path)")
        }
        if fm.fileExists(atPath: resolved.appendingPathComponent("pack.json").path) { return resolved }
        let subs = ((try? fm.contentsOfDirectory(at: resolved, includingPropertiesForKeys: [.isDirectoryKey])) ?? []).filter { u in
            let name = u.lastPathComponent
            guard !name.hasPrefix("."), name != "__MACOSX" else { return false }
            return (try? u.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true
        }
        if subs.count == 1, fm.fileExists(atPath: subs[0].appendingPathComponent("pack.json").path) {
            return subs[0]
        }
        return resolved
    }

    /// Safely extracts a .zip archive into Packs/<slug>.cursorpack using macOS built-in zipinfo + ditto.
    static func importZip(_ zipURL: URL, into packsDir: URL? = nil) throws -> CharacterPack {
        let fm = FileManager.default
        guard fm.fileExists(atPath: zipURL.path) else { throw PackError("Archive not found: \(zipURL.path)") }

        // 1. Inspect archive entries before extraction (anti-Zip-Slip & entry count cap)
        let listProc = Process()
        listProc.executableURL = URL(fileURLWithPath: "/usr/bin/zipinfo")
        listProc.arguments = ["-1", zipURL.path]
        let listPipe = Pipe()
        listProc.standardOutput = listPipe
        listProc.standardError = Pipe()
        try listProc.run()
        let listData = listPipe.fileHandleForReading.readDataToEndOfFile()
        listProc.waitUntilExit()
        guard listProc.terminationStatus == 0 else { throw PackError("Could not read zip archive.") }
        let entries = String(decoding: listData, as: UTF8.self).split(whereSeparator: \.isNewline).map(String.init)
        guard !entries.isEmpty && entries.count <= 20000 else {
            throw PackError("Archive is empty or contains too many entries.")
        }
        for e in entries {
            if e.hasPrefix("/") || e.split(separator: "/").contains("..") {
                throw PackError("Unsafe archive path: \(e)")
            }
        }

        // 2. Extract into temporary folder
        let baseDir = packsDir ?? Store.folder.appendingPathComponent("Packs", isDirectory: true)
        try fm.createDirectory(at: baseDir, withIntermediateDirectories: true)
        var stem = zipURL.deletingPathExtension().lastPathComponent
        if stem.lowercased().hasSuffix(".cursorpack") { stem = String(stem.dropLast(11)) }
        let slug = String(stem.unicodeScalars.filter { CharacterSet.alphanumerics.contains($0) || $0 == "-" || $0 == "_" }.map(Character.init))
        let dest = baseDir.appendingPathComponent((slug.isEmpty ? "imported" : slug) + ".cursorpack", isDirectory: true)
        let temp = baseDir.appendingPathComponent(".import-" + UUID().uuidString, isDirectory: true)
        try fm.createDirectory(at: temp, withIntermediateDirectories: true)
        defer { if fm.fileExists(atPath: temp.path) { try? fm.removeItem(at: temp) } }

        let unpack = Process()
        unpack.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        unpack.arguments = ["-x", "-k", zipURL.path, temp.path]
        unpack.standardOutput = Pipe(); unpack.standardError = Pipe()
        try unpack.run(); unpack.waitUntilExit()
        guard unpack.terminationStatus == 0 else { throw PackError("Failed to extract zip archive.") }

        let resolved = try resolveDirectory(temp)
        _ = try CharacterPack(root: resolved, verifyMeshes: true)

        // 3. Atomic swap into destination
        let backup = baseDir.appendingPathComponent(".old-" + UUID().uuidString, isDirectory: true)
        let hadOld = fm.fileExists(atPath: dest.path)
        do {
            if hadOld { try fm.moveItem(at: dest, to: backup) }
            try fm.moveItem(at: resolved, to: dest)
            if hadOld { try? fm.removeItem(at: backup) }
        } catch {
            if hadOld && !fm.fileExists(atPath: dest.path) && fm.fileExists(atPath: backup.path) {
                try? fm.moveItem(at: backup, to: dest)
            }
            throw error
        }
        return try CharacterPack(root: dest, verifyMeshes: false)
    }

    init(root: URL, verifyMeshes: Bool = true) throws {
        self.root = try Self.resolveDirectory(root)
        let json = JSONDecoder()
        let metadata = self.root.appendingPathComponent("pack.json")
        guard FileManager.default.fileExists(atPath: metadata.path) else {
            throw PackError("Missing \(metadata.path). Choose a valid character pack folder or .zip archive.")
        }
        manifest = try json.decode(Manifest.self, from: Self.read(metadata, limit: 1_000_000))
        let cast = manifest.characters, ids = Set(cast.map(\.id))
        guard (manifest.format == 1 || manifest.format == 2), (1...256).contains(cast.count), ids.count == cast.count,
              ids.contains(manifest.featured), manifest.cheer["en"]?.isEmpty == false else {
            throw PackError("Invalid pack format, featured character, cheer or duplicate character IDs.")
        }

        // Optional v2 custom props (fully backwards-compatible with v1 packs)
        let declaredProps = manifest.props ?? []
        guard declaredProps.count <= 32 else { throw PackError("Too many props in pack.json (max 32).") }
        var seenPropIDs = Set<String>()
        for prop in declaredProps {
            guard prop.id.wholeMatch(of: #/[A-Za-z0-9_-]{1,32}/#) != nil, seenPropIDs.insert(prop.id).inserted else {
                throw PackError("Invalid or duplicate prop id: \(prop.id)")
            }
            guard prop.names["en"]?.isEmpty == false else { throw PackError("Missing English name for prop \(prop.id).") }
            guard (0.4...2.2).contains(prop.scaleFactor) else { throw PackError("Invalid scale for prop \(prop.id).") }
            try Self.checkPng(try Self.safeRelativeURL(self.root, prop.image), limit: 16_000_000, maxDim: 2048)
            if let glow = prop.glow, !glow.isEmpty {
                try Self.checkPng(try Self.safeRelativeURL(self.root, glow), limit: 16_000_000, maxDim: 2048)
            }
            if let perChar = prop.perCharacter, !perChar.isEmpty {
                guard perChar.contains("{id}") else { throw PackError("perCharacter template for prop \(prop.id) must contain {id}.") }
                _ = try Self.safeRelativeURL(self.root, perChar.replacingOccurrences(of: "{id}", with: "1"))
                for c in cast {
                    let cand = try Self.safeRelativeURL(self.root, perChar.replacingOccurrences(of: "{id}", with: String(c.id)))
                    if FileManager.default.fileExists(atPath: cand.path) {
                        try Self.checkPng(cand, limit: 16_000_000, maxDim: 2048)
                    }
                }
            }
        }
        self.props = declaredProps
        self.propsByID = Dictionary(uniqueKeysWithValues: declaredProps.map { ($0.id, $0) })
        for name in ["Models", "Voices"] + cast.map({ "Models/\($0.id)" }) {
            let dir = self.root.appendingPathComponent(name, isDirectory: true)
            let info = try dir.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
            guard info.isDirectory == true, info.isSymbolicLink == false else {
                throw PackError("Expected a local directory at \(dir.path).")
            }
        }
        lines = try json.decode([VoiceLine].self, from: Self.read(
            self.root.appendingPathComponent("Voices/voices.json"), limit: 32_000_000))
        guard Set(lines).count == lines.count else { throw PackError("Duplicate voice keys.") }
        var solosSet = Set<Int>()
        for line in lines {
            try line.validate(ids)
            if !line.paired { solosSet.insert(line.number) }
            _ = try Self.fileSize(self.root.appendingPathComponent("Voices/" + line.filename), limit: 64_000_000)
        }
        guard ids == solosSet else { throw PackError("Each character needs at least one solo recording.") }

        for c in cast {
            guard (1...999999).contains(c.id), !c.english.isEmpty, !c.chinese.isEmpty, !c.japanese.isEmpty,
                  c.groups["en"]?.isEmpty == false, (1...220).contains(c.portraitSide ?? 72),
                  (1...220).contains(c.portraitTop ?? 168),
                  [c.color, c.fur, c.fur2, c.accent].compactMap({ $0 }).allSatisfy({
                      $0.wholeMatch(of: #/[0-9a-fA-F]{6}/#) != nil
                  }) else {
                throw PackError("Invalid character metadata for \(c.id).")
            }
            if let p = c.preferredPartner, !lines.contains(where: { $0.number == c.id && $0.partner == p && $0.paired }) {
                throw PackError("Character \(c.id) has no duet with preferred partner \(p).")
            }
            let dir = self.root.appendingPathComponent("Models/\(c.id)", isDirectory: true)
            if verifyMeshes {
                _ = try PackRig.load(dir, number: c.id)
            } else {
                _ = try Self.fileSize(dir.appendingPathComponent("rig.json"), limit: 8_000_000)
                _ = try Self.fileSize(dir.appendingPathComponent("mesh.bin"), limit: 32_000_000)
            }
            for name in ["body", "eye", "mouth", "eye_mask", "portrait", "thumb"] {
                let url = dir.appendingPathComponent(name + ".png")
                _ = try Self.fileSize(url, limit: 32_000_000)
                guard let source = CGImageSourceCreateWithURL(url as CFURL, nil),
                      let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
                      let w = props[kCGImagePropertyPixelWidth] as? Int, (1...4096).contains(w),
                      let h = props[kCGImagePropertyPixelHeight] as? Int, (1...4096).contains(h) else {
                    throw PackError("Invalid or oversized image at \(url.path).")
                }
            }
        }
        byID = Dictionary(uniqueKeysWithValues: cast.map { ($0.id, $0) })
        voicesByFile = Dictionary(uniqueKeysWithValues: lines.map { ($0.file, $0) })
        byRole = Dictionary(grouping: lines, by: \.number).mapValues { Dictionary(grouping: $0, by: \.partner) }
    }

    func checkAudio() throws {
        for line in lines {
            try autoreleasepool {
                let url = voiceURL(line)
                let player: AVAudioPlayer
                do { player = try AVAudioPlayer(contentsOf: url) }
                catch { throw PackError("Cannot read \(line.filename): \(error.localizedDescription)") }
                let tolerance = line.paired ? 2560.0 / 44100 : 0.0001
                guard player.numberOfChannels == 1, player.format.sampleRate == 44100,
                      abs(player.duration - Double(line.frames) / 44100) < tolerance else {
                    throw PackError("Audio format or duration mismatch in \(line.filename).")
                }
            }
        }
    }

    static func safeRelativeURL(_ root: URL, _ rel: String) throws -> URL {
        guard !rel.isEmpty, !rel.hasPrefix("/"), !rel.hasPrefix("\\"), !rel.contains(":") else {
            throw PackError("Unsafe pack relative path: \(rel)")
        }
        let parts = rel.split(whereSeparator: { $0 == "/" || $0 == "\\" }).map(String.init)
        guard !parts.isEmpty, !parts.contains(".."), !parts.contains(".") else {
            throw PackError("Unsafe pack relative path: \(rel)")
        }
        let base = root.standardizedFileURL.resolvingSymlinksInPath()
        let full = parts.reduce(base) { $0.appendingPathComponent($1) }.standardizedFileURL
        let prefix = base.path.hasSuffix("/") ? base.path : base.path + "/"
        guard full.path.hasPrefix(prefix) else { throw PackError("Pack path escapes root: \(rel)") }
        return full
    }

    static func checkPng(_ url: URL, limit: Int = 32_000_000, maxDim: Int = 4096) throws {
        _ = try Self.fileSize(url, limit: limit)
        guard let source = CGImageSourceCreateWithURL(url as CFURL, nil),
              let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let w = props[kCGImagePropertyPixelWidth] as? Int, (1...maxDim).contains(w),
              let h = props[kCGImagePropertyPixelHeight] as? Int, (1...maxDim).contains(h) else {
            throw PackError("Invalid or oversized image at \(url.path).")
        }
    }

    static func fileSize(_ url: URL, limit: Int) throws -> Int {
        let info = try url.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey, .isSymbolicLinkKey])
        guard info.isRegularFile == true, info.isSymbolicLink == false,
              let size = info.fileSize, (1...limit).contains(size) else {
            throw PackError("Missing, empty or oversized pack file at \(url.path).")
        }
        return size
    }
    static func read(_ url: URL, limit: Int) throws -> Data {
        _ = try fileSize(url, limit: limit)
        return try Data(contentsOf: url)
    }
}
