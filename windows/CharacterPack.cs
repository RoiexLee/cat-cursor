using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

sealed class PackError : Exception
{
    public PackError(string message) : base(message) { }
}

sealed class PackCharacter
{
    public int Id;
    public string Chinese, Japanese, English, Color;
    public Dictionary<string, string> Groups;
    public string[] UnitSearchNames;
    public int? PreferredPartner;
    public float? PortraitSide, PortraitTop;
    public string Fur, Fur2, Accent;
    public string Directory;

    public string Name
    {
        get
        {
            string code = Lang.Now?.code ?? "en";
            if (code == "zh-Hans" || code == "zh-CN") return Chinese;
            if (code == "ja") return Japanese;
            return English;
        }
    }
    public string Group => CharacterPack.Localized(Groups) ?? "";
    public string ImagePath(string name) => Path.Combine(Directory, name + ".png");
}

enum PackPropKind { cheer, ball, plush, @float }

sealed class PackProp
{
    public string Id;
    public PackPropKind Kind;
    public Dictionary<string, string> Names;
    public string Image;
    public string Glow;
    public bool TintByCharacter;
    public string PerCharacter;
    public float Scale = 1f;

    public string Name => CharacterPack.Localized(Names) ?? Id;
}

sealed class PackRig
{
    public struct Joint { public string Name; public int Parent; public V3 Pivot; }
    public struct Sample { public float sway, height, leftY, leftZ, rightY, rightZ, nod, turn, leftArm, rightArm; }

    public const int RightHip = 38, LeftHip = 42, HumanoidCount = 46;
    static readonly string[] RequiredTracks = { "idle", "walk", "run", "pose", "surprise", "joy" };
    static readonly string[] Fingers = { "Thumb", "Index", "Middle", "Ring", "Pinky" };

    public int Number, Vertices;
    public int[] Counts;
    public Joint[] Joints;
    public int[] Hair;
    public Dictionary<string, Sample[]> Tracks;

    public static (PackRig rig, byte[] mesh) Load(string dir, int number)
    {
        string rigPath = Path.Combine(dir, "rig.json");
        var root = CharacterPack.ReadJsonObject(rigPath, 8_000_000);
        var rig = Parse(root, number);
        rig.Validate();

        int indexStart = rig.Vertices * 64;
        long total = indexStart + (long)(rig.Counts[0] + rig.Counts[1] + rig.Counts[2]) * 2;
        if (total <= 0 || total > int.MaxValue) throw new PackError($"Invalid mesh size for model {number}.");
        string meshPath = Path.Combine(dir, "mesh.bin");
        byte[] mesh = CharacterPack.ReadBytes(meshPath, (int)total);
        if (mesh.Length != (int)total) throw new PackError($"Truncated mesh for model {number}.");
        ValidateMesh(mesh, indexStart, rig.Vertices, rig.Joints.Length, number);
        return (rig, mesh);
    }

    static unsafe void ValidateMesh(byte[] mesh, int indexStart, int vertices, int jointCount, int number)
    {
        fixed (byte* p = mesh)
        {
            for (int off = 0; off < indexStart; off += 64)
            {
                float* f = (float*)(p + off);
                for (int i = 0; i < 12; i++)
                    if (float.IsNaN(f[i]) || float.IsInfinity(f[i])) throw new PackError($"Invalid vertex in model {number}.");
                uint* j = (uint*)(p + off + 48);
                for (int i = 0; i < 4; i++)
                    if (j[i] >= (uint)jointCount) throw new PackError($"Invalid joint index in model {number}.");
            }
            ushort* idx = (ushort*)(p + indexStart);
            int count = (mesh.Length - indexStart) / 2;
            for (int i = 0; i < count; i++)
                if (idx[i] >= vertices) throw new PackError($"Invalid triangle index in model {number}.");
        }
    }

    static PackRig Parse(Dictionary<string, object> d, int expectedNumber)
    {
        int num = CharacterPack.ReqInt(d, "number", "rig.json");
        if (num != expectedNumber) throw new PackError($"Wrong rig in model {expectedNumber}.");
        int verts = CharacterPack.ReqInt(d, "vertices", "rig.json");
        var countsObj = CharacterPack.ReqList(d, "counts", "rig.json");
        var counts = countsObj.Select(x => CharacterPack.AsInt(x, "counts")).ToArray();
        var jointsObj = CharacterPack.ReqList(d, "joints", "rig.json");
        var joints = new Joint[jointsObj.Length];
        for (int i = 0; i < jointsObj.Length; i++)
        {
            var jd = CharacterPack.AsDict(jointsObj[i], "joint");
            var piv = CharacterPack.ReqList(jd, "pivot", "joint");
            if (piv.Length != 3) throw new PackError($"Invalid pivot in model {expectedNumber}.");
            joints[i] = new Joint
            {
                Name = CharacterPack.ReqStr(jd, "name", "joint"),
                Parent = CharacterPack.ReqInt(jd, "parent", "joint"),
                Pivot = new V3(CharacterPack.AsFloat(piv[0], "pivot"), CharacterPack.AsFloat(piv[1], "pivot"), CharacterPack.AsFloat(piv[2], "pivot"))
            };
        }
        var hair = CharacterPack.ReqList(d, "hair", "rig.json").Select(x => CharacterPack.AsInt(x, "hair")).ToArray();
        var tracksRaw = CharacterPack.ReqDict(d, "tracks", "rig.json");
        var tracks = new Dictionary<string, Sample[]>(tracksRaw.Count);
        foreach (var kv in tracksRaw)
        {
            var arr = CharacterPack.AsList(kv.Value, kv.Key);
            var list = new Sample[arr.Length];
            for (int i = 0; i < arr.Length; i++)
            {
                var sd = CharacterPack.AsDict(arr[i], kv.Key);
                list[i] = new Sample
                {
                    sway = CharacterPack.ReqFloat(sd, "sway", kv.Key),
                    height = CharacterPack.ReqFloat(sd, "height", kv.Key),
                    leftY = CharacterPack.ReqFloat(sd, "leftY", kv.Key),
                    leftZ = CharacterPack.ReqFloat(sd, "leftZ", kv.Key),
                    rightY = CharacterPack.ReqFloat(sd, "rightY", kv.Key),
                    rightZ = CharacterPack.ReqFloat(sd, "rightZ", kv.Key),
                    nod = CharacterPack.ReqFloat(sd, "nod", kv.Key),
                    turn = CharacterPack.ReqFloat(sd, "turn", kv.Key),
                    leftArm = CharacterPack.ReqFloat(sd, "leftArm", kv.Key),
                    rightArm = CharacterPack.ReqFloat(sd, "rightArm", kv.Key)
                };
            }
            tracks[kv.Key] = list;
        }
        return new PackRig { Number = num, Vertices = verts, Counts = counts, Joints = joints, Hair = hair, Tracks = tracks };
    }

    void Validate()
    {
        void Require(bool cond, string msg = "Invalid rig") { if (!cond) throw new PackError($"{msg} in model {Number}."); }
        Require(Number > 0 && Vertices > 0 && Vertices <= ushort.MaxValue + 1);
        Require(Counts.Length == 3 && Counts.All(c => c > 0 && c <= 3_000_000 && c % 3 == 0));
        Require(Joints.Length >= HumanoidCount && Joints.Length <= 1024);

        var expectedHair = new List<int>();
        var onHead = new bool[Joints.Length];
        for (int i = 0; i < Joints.Length; i++)
        {
            var j = Joints[i];
            Require(i == 0 ? j.Parent == -1 : (j.Parent >= 0 && j.Parent < i));
            Require(!float.IsNaN(j.Pivot.x) && !float.IsInfinity(j.Pivot.x) &&
                    !float.IsNaN(j.Pivot.y) && !float.IsInfinity(j.Pivot.y) &&
                    !float.IsNaN(j.Pivot.z) && !float.IsInfinity(j.Pivot.z));
            if (j.Name.Contains("_skirt_") && j.Name.EndsWith("_01", StringComparison.Ordinal))
                Require(j.Pivot.x * j.Pivot.x + j.Pivot.z * j.Pivot.z > 0);
            onHead[i] = i == 37 || (i > 0 && onHead[j.Parent]);
            if (onHead[i] && j.Name.IndexOf("hair", StringComparison.OrdinalIgnoreCase) >= 0 &&
                !j.Name.EndsWith("_offset", StringComparison.Ordinal) && !j.Name.EndsWith("_end", StringComparison.Ordinal))
                expectedHair.Add(i);
        }
        Require(Hair.SequenceEqual(expectedHair), $"Incorrect hair chains for {Number}");

        void Check(int i, string name, int parent) => Require(Joints[i].Name == name && Joints[i].Parent == parent, $"Unexpected joint {i} in {Number}");
        Check(0, "Hips", -1); Check(1, "Spine", 0); Check(2, "Spine1", 1); Check(37, "Head", 2);
        foreach (var (side, arm, hip) in new[] { ("Left", 3, LeftHip), ("Right", 20, RightHip) })
        {
            Check(arm, side + "Arm", 2); Check(arm + 1, side + "ForeArm", arm); Check(arm + 2, side + "Hand", arm + 1);
            for (int n = 0; n < Fingers.Length; n++)
            {
                int k = arm + 3 + n * 2;
                Check(k, side + "Hand" + Fingers[n] + "1", arm + 2);
                Check(k + 1, side + "Hand" + Fingers[n] + "2", k);
            }
            Check(hip, side + "UpLeg", 0); Check(hip + 1, side + "Leg", hip);
            Check(hip + 2, side + "Foot", hip + 1); Check(hip + 3, side + "Foot_end", hip + 2);
            for (int k = hip; k <= hip + 1; k++)
                Require(Joints[k].Pivot.y > Joints[k + 1].Pivot.y, $"Degenerate leg in {Number}");
        }
        foreach (var key in RequiredTracks)
            Require(Tracks.TryGetValue(key, out var t) && t.Length >= 2, $"Missing track {key}");
    }

    public Sample SampleTrack(string name, float phase)
    {
        var track = Tracks[name];
        float u = M.clamp01(phase) * (track.Length - 1);
        int i = Math.Min((int)u, track.Length - 2);
        float t = u - i;
        var a = track[i]; var b = track[i + 1];
        return new Sample
        {
            sway = M.mix(a.sway, b.sway, t),
            height = M.mix(a.height, b.height, t),
            leftY = M.mix(a.leftY, b.leftY, t),
            leftZ = M.mix(a.leftZ, b.leftZ, t),
            rightY = M.mix(a.rightY, b.rightY, t),
            rightZ = M.mix(a.rightZ, b.rightZ, t),
            nod = M.mix(a.nod, b.nod, t),
            turn = M.mix(a.turn, b.turn, t),
            leftArm = M.mix(a.leftArm, b.leftArm, t),
            rightArm = M.mix(a.rightArm, b.rightArm, t)
        };
    }
}

/// Validates and indexes one external Character Pack v1/v2 directory.
sealed class CharacterPack
{
    static readonly Regex Hex6 = new Regex("^[0-9a-fA-F]{6}$", RegexOptions.Compiled);
    static readonly Regex PropIdRx = new Regex("^[A-Za-z0-9_-]{1,32}$", RegexOptions.Compiled);
    static readonly string[] ImageNames = { "body", "eye", "mouth", "eye_mask", "portrait", "thumb" };
    static readonly byte[] PngSig = { 137, 80, 78, 71, 13, 10, 26, 10 };

    public string Root { get; private set; }
    public int Format { get; private set; }
    public int Featured { get; private set; }
    public PackCharacter[] Characters { get; private set; }
    public Dictionary<int, PackCharacter> ById { get; private set; }
    public PackProp[] Props { get; private set; } = Array.Empty<PackProp>();
    public Dictionary<string, PackProp> PropsById { get; private set; } = new Dictionary<string, PackProp>(StringComparer.Ordinal);
    public Dictionary<string, string> Cheer, Shortcut, Reactions;
    public VoiceLine[] Lines { get; private set; }
    public Dictionary<string, VoiceLine> VoicesByFile { get; private set; }
    readonly Dictionary<int, Dictionary<int, List<VoiceLine>>> byRole = new Dictionary<int, Dictionary<int, List<VoiceLine>>>();

    public VoiceLine DefaultTake => Solos(Featured)[0];
    public PackCharacter FeaturedCharacter => ById[Featured];

    public PackProp FindProp(string id) => !string.IsNullOrEmpty(id) && PropsById.TryGetValue(id, out var p) ? p : null;
    public PackProp DefaultBallProp() => Props.FirstOrDefault(p => p.Kind == PackPropKind.ball);
    public PackProp DefaultCheerProp() => Props.FirstOrDefault(p => p.Kind == PackPropKind.cheer);

    public string PropImagePath(PackProp prop, int characterId)
    {
        if (prop == null) return null;
        if (!string.IsNullOrEmpty(prop.PerCharacter) && characterId > 0)
        {
            string rel = prop.PerCharacter.Replace("{id}", characterId.ToString(CultureInfo.InvariantCulture));
            string cand = SafeResolveRelative(Root, rel, throwOnBad: false);
            if (cand != null && File.Exists(cand)) return cand;
        }
        return SafeResolveRelative(Root, prop.Image, throwOnBad: false);
    }

    public string PropGlowPath(PackProp prop) =>
        prop == null || string.IsNullOrEmpty(prop.Glow) ? null : SafeResolveRelative(Root, prop.Glow, throwOnBad: false);

    public IReadOnlyList<VoiceLine> Solos(int id) => byRole[id][0];
    public IReadOnlyList<VoiceLine> Dialogue(int id, int partner) =>
        byRole.TryGetValue(id, out var map) && map.TryGetValue(partner, out var list) ? (IReadOnlyList<VoiceLine>)list : Array.Empty<VoiceLine>();

    public List<PackCharacter> Partners(int id)
    {
        if (!byRole.TryGetValue(id, out var map)) return new List<PackCharacter>();
        string group = ById[id].Group;
        var same = new List<PackCharacter>();
        var other = new List<PackCharacter>();
        foreach (var c in Characters)
        {
            if (!map.ContainsKey(c.Id)) continue;
            if (c.Group == group) same.Add(c); else other.Add(c);
        }
        same.AddRange(other);
        return same;
    }

    public string VoicePath(VoiceLine line) => Path.Combine(Root, "Voices", line.Filename);
    public string VoicePath(string fileKey) => VoicesByFile.TryGetValue(fileKey, out var line) ? VoicePath(line) : null;

    public static string Localized(Dictionary<string, string> texts)
    {
        if (texts == null) return null;
        string code = Lang.Now?.code ?? "en";
        if (code == "zh-CN") code = "zh-Hans";
        if (texts.TryGetValue(code, out var hit) && !string.IsNullOrEmpty(hit)) return hit;
        return texts.TryGetValue("en", out var en) ? en : null;
    }

    /// Resolves a chosen folder, transparently entering a single wrapper subfolder if it contains pack.json.
    public static string ResolveDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) throw new PackError("Character pack path cannot be empty.");
        string full = Path.GetFullPath(dir);
        if (!Directory.Exists(full)) throw new PackError($"Directory not found: {full}");
        if (File.Exists(Path.Combine(full, "pack.json"))) return full;
        var subs = Directory.GetDirectories(full).Where(d => !Path.GetFileName(d).StartsWith(".", StringComparison.Ordinal) && !string.Equals(Path.GetFileName(d), "__MACOSX", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (subs.Length == 1 && File.Exists(Path.Combine(subs[0], "pack.json"))) return subs[0];
        return full;
    }

    /// Safely extracts a .zip character pack into Store.Folder\Packs\<name>, validates it, and returns the loaded pack.
    public static CharacterPack ImportZip(string zipPath, string packsFolder = null)
    {
        if (!File.Exists(zipPath)) throw new PackError($"Archive not found: {zipPath}");
        string baseDir = packsFolder ?? Path.Combine(Store.Folder, "Packs");
        Directory.CreateDirectory(baseDir);
        string stem = Path.GetFileNameWithoutExtension(zipPath);
        if (stem.EndsWith(".cursorpack", StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(0, stem.Length - 11);
        string slug = new string(stem.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
        if (string.IsNullOrEmpty(slug)) slug = "imported";
        string dest = Path.Combine(baseDir, slug + ".cursorpack");
        string temp = Path.Combine(baseDir, ".import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            const long maxTotalBytes = 1024L * 1024 * 1024; // 1 GB safety limit
            const int maxEntries = 20000;
            long totalBytes = 0;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                if (zip.Entries.Count == 0 || zip.Entries.Count > maxEntries) throw new PackError("Archive is empty or contains too many entries.");
                var files = zip.Entries.Where(e => !e.FullName.EndsWith("/", StringComparison.Ordinal) && !e.FullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)).ToList();
                // Strip a common single top-level directory (e.g. "active.cursorpack/")
                string prefix = "";
                var roots = files.Select(e => e.FullName.Split('/')[0]).Distinct(StringComparer.Ordinal).ToArray();
                if (roots.Length == 1 && files.All(e => e.FullName.Contains("/"))) prefix = roots[0] + "/";

                string fullTemp = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
                foreach (var entry in files)
                {
                    string rel = entry.FullName.Substring(prefix.Length).Replace('/', Path.DirectorySeparatorChar);
                    if (string.IsNullOrEmpty(rel) || Path.IsPathRooted(rel)) throw new PackError($"Unsafe archive path: {entry.FullName}");
                    string target = Path.GetFullPath(Path.Combine(temp, rel));
                    if (!target.StartsWith(fullTemp, StringComparison.OrdinalIgnoreCase)) throw new PackError($"Archive path escapes target: {entry.FullName}");
                    totalBytes += entry.Length;
                    if (totalBytes > maxTotalBytes) throw new PackError("Archive exceeds maximum unpacked size.");
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var src = entry.Open()) using (var dst = File.Create(target)) src.CopyTo(dst);
                }
            }
            string resolved = ResolveDirectory(temp);
            var probe = Load(resolved);
            // Move into final slot atomically (replace previous import of the same name)
            string backup = dest + ".old-" + Guid.NewGuid().ToString("N");
            bool hadOld = Directory.Exists(dest);
            try
            {
                if (hadOld) Directory.Move(dest, backup);
                Directory.Move(resolved, dest);
                if (hadOld) try { Directory.Delete(backup, true); } catch (IOException) { }
            }
            catch
            {
                if (hadOld && !Directory.Exists(dest) && Directory.Exists(backup)) Directory.Move(backup, dest);
                throw;
            }
            if (Directory.Exists(temp)) try { Directory.Delete(temp, true); } catch (IOException) { }
            return Load(dest);
        }
        catch
        {
            if (Directory.Exists(temp)) try { Directory.Delete(temp, true); } catch (IOException) { }
            throw;
        }
    }

    public static CharacterPack Load(string path, bool verifyMeshes = true)
    {
        string root = ResolveDirectory(path);
        var pack = new CharacterPack { Root = root };
        string manifestPath = Path.Combine(root, "pack.json");
        if (!File.Exists(manifestPath))
            throw new PackError($"Missing {manifestPath}. Select a valid character pack folder or .zip archive.");

        var m = ReadJsonObject(manifestPath, 1_000_000);
        pack.Format = ReqInt(m, "format", "pack.json");
        pack.Featured = ReqInt(m, "featured", "pack.json");
        pack.Cheer = ReqStringMap(m, "cheer", "pack.json");
        pack.Shortcut = OptStringMap(m, "shortcut");
        pack.Reactions = OptStringMap(m, "reactions");

        var charsRaw = ReqList(m, "characters", "pack.json");
        var cast = new List<PackCharacter>(charsRaw.Length);
        var ids = new HashSet<int>();
        foreach (var item in charsRaw)
        {
            var cd = AsDict(item, "character");
            int id = ReqInt(cd, "id", "character");
            var c = new PackCharacter
            {
                Id = id,
                Chinese = ReqStr(cd, "chinese", "character"),
                Japanese = ReqStr(cd, "japanese", "character"),
                English = ReqStr(cd, "english", "character"),
                Color = ReqStr(cd, "color", "character"),
                Groups = ReqStringMap(cd, "groups", "character"),
                UnitSearchNames = OptStringList(cd, "unitSearchNames"),
                PreferredPartner = OptInt(cd, "preferredPartner"),
                PortraitSide = OptFloat(cd, "portraitSide"),
                PortraitTop = OptFloat(cd, "portraitTop"),
                Fur = OptStr(cd, "fur"),
                Fur2 = OptStr(cd, "fur2"),
                Accent = OptStr(cd, "accent"),
                Directory = Path.Combine(root, "Models", id.ToString(CultureInfo.InvariantCulture))
            };
            cast.Add(c);
            ids.Add(id);
        }

        if ((pack.Format != 1 && pack.Format != 2) || cast.Count < 1 || cast.Count > 256 || ids.Count != cast.Count ||
            !ids.Contains(pack.Featured) || !pack.Cheer.TryGetValue("en", out var enCheer) || string.IsNullOrEmpty(enCheer))
            throw new PackError("Invalid pack format, featured character, cheer or duplicate character IDs.");

        pack.Characters = cast.ToArray();
        pack.ById = cast.ToDictionary(c => c.Id);

        // Optional v2 custom props (fully backwards-compatible with v1 packs)
        if (m.TryGetValue("props", out var propsObj) && propsObj != null)
        {
            var propsRaw = AsList(propsObj, "pack.json.props");
            if (propsRaw.Length > 32) throw new PackError("Too many props in pack.json (max 32).");
            var propList = new List<PackProp>(propsRaw.Length);
            var propIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in propsRaw)
            {
                var pd = AsDict(item, "prop");
                string pid = ReqStr(pd, "id", "prop");
                if (!PropIdRx.IsMatch(pid) || !propIds.Add(pid)) throw new PackError($"Invalid or duplicate prop id: {pid}");
                string kindStr = ReqStr(pd, "kind", "prop");
                PackPropKind kind;
                if (kindStr == "cheer") kind = PackPropKind.cheer;
                else if (kindStr == "ball") kind = PackPropKind.ball;
                else if (kindStr == "plush") kind = PackPropKind.plush;
                else if (kindStr == "float") kind = PackPropKind.@float;
                else throw new PackError($"Unsupported prop kind '{kindStr}' for prop {pid}.");
                var names = ReqStringMap(pd, "names", "prop");
                if (!names.TryGetValue("en", out var enName) || string.IsNullOrEmpty(enName))
                    throw new PackError($"Missing English name for prop {pid}.");
                string img = ReqStr(pd, "image", "prop");
                string glow = OptStr(pd, "glow");
                string perChar = OptStr(pd, "perCharacter");
                bool tint = pd.TryGetValue("tintByCharacter", out var tv) && tv is bool tb && tb;
                float sc = OptFloat(pd, "scale") ?? 1f;
                if (sc < 0.4f || sc > 2.2f) throw new PackError($"Invalid scale for prop {pid}.");

                CheckPng(SafeResolveRelative(root, img, throwOnBad: true), 16_000_000, 2048);
                if (!string.IsNullOrEmpty(glow)) CheckPng(SafeResolveRelative(root, glow, throwOnBad: true), 16_000_000, 2048);
                if (!string.IsNullOrEmpty(perChar))
                {
                    if (!perChar.Contains("{id}")) throw new PackError($"perCharacter template for prop {pid} must contain {{id}}.");
                    SafeResolveRelative(root, perChar.Replace("{id}", "1"), throwOnBad: true);
                    foreach (var ch in cast)
                    {
                        string pcPath = SafeResolveRelative(root, perChar.Replace("{id}", ch.Id.ToString(CultureInfo.InvariantCulture)), throwOnBad: true);
                        if (File.Exists(pcPath)) CheckPng(pcPath, 16_000_000, 2048);
                    }
                }
                propList.Add(new PackProp
                {
                    Id = pid, Kind = kind, Names = names, Image = img, Glow = glow,
                    TintByCharacter = tint, PerCharacter = perChar, Scale = sc
                });
            }
            pack.Props = propList.ToArray();
            pack.PropsById = propList.ToDictionary(x => x.Id, StringComparer.Ordinal);
        }

        CheckDir(Path.Combine(root, "Models"));
        CheckDir(Path.Combine(root, "Voices"));
        foreach (var c in cast) CheckDir(c.Directory);

        var voicesList = ReadJsonList(Path.Combine(root, "Voices", "voices.json"), 32_000_000);
        var lines = new List<VoiceLine>(voicesList.Length);
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        var solos = new HashSet<int>();
        foreach (var item in voicesList)
        {
            var vd = AsDict(item, "voice");
            var line = ParseVoice(vd);
            line.Validate(ids);
            if (!seenFiles.Add(line.File)) throw new PackError($"Duplicate voice key: {line.File}");
            if (!line.Paired) solos.Add(line.Number);
            CheckFileSize(Path.Combine(root, "Voices", line.Filename), 64_000_000);
            lines.Add(line);
        }
        if (solos.Count != ids.Count) throw new PackError("Each character needs at least one solo recording.");

        pack.Lines = lines.ToArray();
        pack.VoicesByFile = lines.ToDictionary(l => l.File, StringComparer.Ordinal);
        foreach (var l in lines)
        {
            if (!pack.byRole.TryGetValue(l.Number, out var map)) pack.byRole[l.Number] = map = new Dictionary<int, List<VoiceLine>>();
            if (!map.TryGetValue(l.Partner, out var list)) map[l.Partner] = list = new List<VoiceLine>();
            list.Add(l);
        }

        foreach (var c in cast)
        {
            float pSide = c.PortraitSide ?? 72f, pTop = c.PortraitTop ?? 168f;
            if (c.Id < 1 || c.Id > 999999 || string.IsNullOrEmpty(c.English) || string.IsNullOrEmpty(c.Chinese) || string.IsNullOrEmpty(c.Japanese) ||
                !c.Groups.TryGetValue("en", out var enGrp) || string.IsNullOrEmpty(enGrp) ||
                pSide < 1 || pSide > 220 || pTop < 1 || pTop > 220 ||
                !HexOk(c.Color) || (c.Fur != null && !HexOk(c.Fur)) || (c.Fur2 != null && !HexOk(c.Fur2)) || (c.Accent != null && !HexOk(c.Accent)))
                throw new PackError($"Invalid character metadata for {c.Id}.");
            if (c.PreferredPartner is int pp && !lines.Any(l => l.Number == c.Id && l.Partner == pp && l.Paired))
                throw new PackError($"Character {c.Id} has no duet with preferred partner {pp}.");
            if (verifyMeshes) _ = PackRig.Load(c.Directory, c.Id);
            else { CheckFileSize(Path.Combine(c.Directory, "rig.json"), 8_000_000); CheckFileSize(Path.Combine(c.Directory, "mesh.bin"), 32_000_000); }
            foreach (var name in ImageNames) CheckPng(c.ImagePath(name));
        }
        return pack;
    }

    static bool HexOk(string s) => s != null && Hex6.IsMatch(s);

    static VoiceLine ParseVoice(Dictionary<string, object> d)
    {
        var line = new VoiceLine
        {
            Number = ReqInt(d, "number", "voice"),
            Partner = ReqInt(d, "partner", "voice"),
            Key = ReqStr(d, "key", "voice"),
            Frames = ReqInt(d, "frames", "voice"),
            Lead = ReqInt(d, "lead", "voice"),
            Reply = ReqInt(d, "reply", "voice"),
            Mouth = ReqList(d, "mouth", "voice").Select(x => (byte)AsInt(x, "mouth")).ToArray(),
            Captions = OptStringMap(d, "captions"),
            Titles = OptStringMap(d, "titles")
        };
        if (d.TryGetValue("motion", out var mo) && mo != null)
        {
            var md = AsDict(mo, "motion");
            line.Motion = new VoiceMotion
            {
                Start = ReqFloat(md, "start", "motion"),
                OffsetFrames = ReqInt(md, "offsetFrames", "motion"),
                Until = ReqList(md, "until", "motion").Select(x => AsFloat(x, "until")).ToArray(),
                Tiles = ReqList(md, "tiles", "motion").Select(x => (byte)AsInt(x, "tiles")).ToArray()
            };
        }
        return line;
    }

    /// Deep audio check for --check-pack: verifies 44.1 kHz mono headers and duration match for WAV and M4A.
    public void CheckAudio()
    {
        foreach (var line in Lines)
        {
            string p = VoicePath(line);
            if (!line.Paired) CheckWav(p, line);
            else CheckM4a(p, line);
        }
    }

    static void CheckWav(string path, VoiceLine line)
    {
        using (var fs = File.OpenRead(path)) using (var r = new BinaryReader(fs))
        {
            if (fs.Length < 44 || new string(r.ReadChars(4)) != "RIFF") throw new PackError($"Cannot read {line.Filename}: invalid RIFF header.");
            r.ReadInt32();
            if (new string(r.ReadChars(4)) != "WAVE") throw new PackError($"Cannot read {line.Filename}: invalid WAVE header.");
            ushort channels = 0, bits = 0; uint rate = 0; int dataBytes = -1;
            while (fs.Position + 8 <= fs.Length)
            {
                string id = new string(r.ReadChars(4)); int sz = r.ReadInt32();
                if (sz < 0 || fs.Position + sz > fs.Length) throw new PackError($"Cannot read {line.Filename}: truncated chunk.");
                if (id == "fmt ")
                {
                    if (sz < 16) throw new PackError($"Cannot read {line.Filename}: short fmt chunk.");
                    r.ReadUInt16(); channels = r.ReadUInt16(); rate = r.ReadUInt32(); r.ReadUInt32(); r.ReadUInt16(); bits = r.ReadUInt16();
                    if (sz > 16) fs.Position += sz - 16;
                }
                else if (id == "data") { dataBytes = sz; fs.Position += sz; }
                else fs.Position += sz;
                if ((sz & 1) == 1 && fs.Position < fs.Length) fs.Position++;
            }
            if (channels != 1 || rate != 44100 || bits == 0 || dataBytes < 0)
                throw new PackError($"Audio format mismatch in {line.Filename}.");
            double dur = (double)dataBytes / (channels * (bits / 8) * rate);
            if (Math.Abs(dur - line.Frames / 44100.0) >= 0.0001)
                throw new PackError($"Audio duration mismatch in {line.Filename}.");
        }
    }

    static void CheckM4a(string path, VoiceLine line)
    {
        byte[] data = File.ReadAllBytes(path);
        if (data.Length < 16 || Encoding.ASCII.GetString(data, 4, 4) != "ftyp")
            throw new PackError($"Cannot read {line.Filename}: invalid M4A/MP4 header.");
        uint timescale = 0; ulong durUnits = 0; ushort channels = 0; uint sampleRate = 0;
        void Walk(int start, int end)
        {
            int pos = start;
            while (pos + 8 <= end)
            {
                uint sz32 = BE32(data, pos);
                string type = Encoding.ASCII.GetString(data, pos + 4, 4);
                int hdr = 8; long sz = sz32;
                if (sz32 == 1 && pos + 16 <= end) { sz = (long)BE64(data, pos + 8); hdr = 16; }
                else if (sz32 == 0) sz = end - pos;
                if (sz < hdr || pos + sz > end) break;
                int body = pos + hdr, next = (int)(pos + sz);
                if (type == "moov" || type == "trak" || type == "mdia" || type == "minf" || type == "stbl") Walk(body, next);
                else if (type == "mdhd" && body + 24 <= next)
                {
                    byte ver = data[body];
                    if (ver == 0 && body + 20 <= next) { timescale = BE32(data, body + 12); durUnits = BE32(data, body + 16); }
                    else if (ver == 1 && body + 32 <= next) { timescale = BE32(data, body + 20); durUnits = BE64(data, body + 24); }
                }
                else if (type == "stsd" && body + 16 <= next)
                {
                    int entry = body + 8;
                    if (entry + 36 <= next && Encoding.ASCII.GetString(data, entry + 4, 4) == "mp4a")
                    {
                        channels = BE16(data, entry + 24);
                        sampleRate = BE32(data, entry + 32) >> 16;
                    }
                }
                pos = next;
            }
        }
        Walk(0, data.Length);
        if (timescale == 0 || channels != 1 || sampleRate != 44100)
            throw new PackError($"Audio format mismatch in {line.Filename}.");
        double dur = (double)durUnits / timescale;
        // AAC containers may include one priming/padding frame (~1024-2112 samples).
        if (Math.Abs(dur - line.Frames / 44100.0) >= 2560.0 / 44100.0)
            throw new PackError($"Audio duration mismatch in {line.Filename} (file {dur:0.000}s vs {line.Frames / 44100.0:0.000}s).");
    }

    static ushort BE16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
    static uint BE32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
    static ulong BE64(byte[] b, int o) => ((ulong)BE32(b, o) << 32) | BE32(b, o + 4);

    static void CheckDir(string path)
    {
        if (!Directory.Exists(path)) throw new PackError($"Expected a local directory at {path}.");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new PackError($"Symlinked directory not allowed: {path}.");
    }
    public static long CheckFileSize(string path, int limit)
    {
        if (!File.Exists(path)) throw new PackError($"Missing pack file at {path}.");
        var fi = new FileInfo(path);
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length < 1 || fi.Length > limit)
            throw new PackError($"Empty, symlinked or oversized pack file at {path}.");
        return fi.Length;
    }
    public static byte[] ReadBytes(string path, int limit) { CheckFileSize(path, limit); return File.ReadAllBytes(path); }
    static string SafeResolveRelative(string root, string rel, bool throwOnBad)
    {
        if (string.IsNullOrWhiteSpace(rel) || rel.IndexOf(':') >= 0 || rel.StartsWith("/", StringComparison.Ordinal) || rel.StartsWith("\\", StringComparison.Ordinal))
        {
            if (throwOnBad) throw new PackError($"Unsafe pack relative path: {rel}");
            return null;
        }
        var parts = rel.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p == ".." || p == "."))
        {
            if (throwOnBad) throw new PackError($"Unsafe pack relative path: {rel}");
            return null;
        }
        string fullRoot = Path.GetFullPath(root);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)) fullRoot += Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(fullRoot, string.Join(Path.DirectorySeparatorChar.ToString(), parts)));
        if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (throwOnBad) throw new PackError($"Pack path escapes root: {rel}");
            return null;
        }
        return combined;
    }

    static void CheckPng(string path, int maxBytes = 32_000_000, uint maxDim = 4096)
    {
        CheckFileSize(path, maxBytes);
        byte[] hdr = new byte[24];
        using (var fs = File.OpenRead(path)) if (fs.Read(hdr, 0, 24) < 24) throw new PackError($"Invalid PNG at {path}.");
        for (int i = 0; i < 8; i++) if (hdr[i] != PngSig[i]) throw new PackError($"Invalid PNG signature at {path}.");
        if (Encoding.ASCII.GetString(hdr, 12, 4) != "IHDR") throw new PackError($"Invalid PNG header at {path}.");
        uint w = BE32(hdr, 16), h = BE32(hdr, 20);
        if (w < 1 || w > maxDim || h < 1 || h > maxDim) throw new PackError($"Oversized PNG ({w}x{h}) at {path}.");
    }

    static JavaScriptSerializer Json() => new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024, RecursionLimit = 64 };
    public static Dictionary<string, object> ReadJsonObject(string path, int limit)
    {
        string text = Encoding.UTF8.GetString(ReadBytes(path, limit)).TrimStart('\uFEFF');
        try { return Json().DeserializeObject(text) as Dictionary<string, object> ?? throw new PackError($"Expected JSON object in {path}."); }
        catch (Exception e) when (e is ArgumentException || e is InvalidOperationException) { throw new PackError($"Invalid JSON in {path}: {e.Message}"); }
    }
    static object[] ReadJsonList(string path, int limit)
    {
        string text = Encoding.UTF8.GetString(ReadBytes(path, limit)).TrimStart('\uFEFF');
        try { return Json().DeserializeObject(text) as object[] ?? throw new PackError($"Expected JSON array in {path}."); }
        catch (Exception e) when (e is ArgumentException || e is InvalidOperationException) { throw new PackError($"Invalid JSON in {path}: {e.Message}"); }
    }

    // Strict JSON field helpers
    public static Dictionary<string, object> AsDict(object o, string ctx) => o as Dictionary<string, object> ?? throw new PackError($"Expected object for {ctx}.");
    public static object[] AsList(object o, string ctx) => o as object[] ?? throw new PackError($"Expected array for {ctx}.");
    public static int AsInt(object o, string ctx)
    {
        if (o is int i) return i;
        if (o is long l && l >= int.MinValue && l <= int.MaxValue) return (int)l;
        if (o is decimal dm && dm == Math.Truncate(dm)) return (int)dm;
        throw new PackError($"Expected integer for {ctx}.");
    }
    public static float AsFloat(object o, string ctx)
    {
        if (o is int || o is long || o is float || o is double || o is decimal)
        {
            float v = Convert.ToSingle(o, CultureInfo.InvariantCulture);
            if (!float.IsNaN(v) && !float.IsInfinity(v)) return v;
        }
        throw new PackError($"Expected finite number for {ctx}.");
    }
    public static Dictionary<string, object> ReqDict(Dictionary<string, object> d, string k, string ctx) =>
        d.TryGetValue(k, out var v) ? AsDict(v, $"{ctx}.{k}") : throw new PackError($"Missing {k} in {ctx}.");
    public static object[] ReqList(Dictionary<string, object> d, string k, string ctx) =>
        d.TryGetValue(k, out var v) ? AsList(v, $"{ctx}.{k}") : throw new PackError($"Missing {k} in {ctx}.");
    public static int ReqInt(Dictionary<string, object> d, string k, string ctx) =>
        d.TryGetValue(k, out var v) ? AsInt(v, $"{ctx}.{k}") : throw new PackError($"Missing {k} in {ctx}.");
    public static float ReqFloat(Dictionary<string, object> d, string k, string ctx) =>
        d.TryGetValue(k, out var v) ? AsFloat(v, $"{ctx}.{k}") : throw new PackError($"Missing {k} in {ctx}.");
    public static string ReqStr(Dictionary<string, object> d, string k, string ctx) =>
        d.TryGetValue(k, out var v) && v is string s ? s : throw new PackError($"Missing string {k} in {ctx}.");
    static string OptStr(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) ? v as string : null;
    static int? OptInt(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && v != null ? AsInt(v, k) : (int?)null;
    static float? OptFloat(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && v != null ? AsFloat(v, k) : (float?)null;
    static string[] OptStringList(Dictionary<string, object> d, string k) =>
        d.TryGetValue(k, out var v) && v is object[] arr ? arr.OfType<string>().ToArray() : Array.Empty<string>();
    static Dictionary<string, string> ReqStringMap(Dictionary<string, object> d, string k, string ctx) =>
        ToStringMap(ReqDict(d, k, ctx));
    static Dictionary<string, string> OptStringMap(Dictionary<string, object> d, string k) =>
        d.TryGetValue(k, out var v) && v is Dictionary<string, object> map ? ToStringMap(map) : null;
    static Dictionary<string, string> ToStringMap(Dictionary<string, object> map)
    {
        var r = new Dictionary<string, string>(map.Count);
        foreach (var kv in map) if (kv.Value is string s) r[kv.Key] = s;
        return r;
    }
}
