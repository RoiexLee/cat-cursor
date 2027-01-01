using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

static class Store
{
    /// Tests set CATCURSOR_DIR and get their own settings, so they never touch the real ones.
    public static readonly string Folder = Environment.GetEnvironmentVariable("CATCURSOR_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cat Cursor");
    static Store() { Directory.CreateDirectory(Folder); }
    public static void Write(string name, object o)
    {
        string p = Path.Combine(Folder, name), t = p + ".new";
        var js = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        File.WriteAllText(t, js.Serialize(o));
        if (File.Exists(p)) File.Replace(t, p, null); else File.Move(t, p);
    }
}

sealed class Settings
{
    public string selected = "midnight", language = "", look = "yarn", toy = "yarn", packPath = "";       // no language follows the computer
    public bool enabled = true, hidePointer = true, showDot = true, hideTyping = true, naps = true, sounds = true, perch = false, musicCheer = true;
    public double size = 72, opacity = 1, soundVolume = 0.5;
}

/// Per-character customizations and voice preferences for loaded external packs.
sealed class PackStateData
{
    public Dictionary<string, string> solos = new Dictionary<string, string>();
    public Dictionary<string, string> duets = new Dictionary<string, string>();
    public Dictionary<string, string> lastDuets = new Dictionary<string, string>();
    public List<int> muted = new List<int>();
    public Dictionary<string, Dictionary<string, object>> characterStyles = new Dictionary<string, Dictionary<string, object>>();
}

sealed class Model
{
    public Settings set = new Settings();
    /// The chosen design, for drawings that don't know the model.
    public static volatile bool Red = true;
    public static string Accent => Red ? "C23A54" : "E5B437";
    public void Dress(string look) { set.look = look; Red = look != "parts"; SaveSoon(); }
    public readonly List<Style> custom = new List<Style>();

    volatile CharacterPack pack;
    public CharacterPack Pack => pack;
    readonly Dictionary<string, Style> packSlots = new Dictionary<string, Style>();
    readonly Dictionary<int, PackVoiceMode> solos = new Dictionary<int, PackVoiceMode>();
    readonly Dictionary<int, PackVoiceMode> duets = new Dictionary<int, PackVoiceMode>();
    readonly Dictionary<int, PackVoiceMode> lastDuets = new Dictionary<int, PackVoiceMode>();
    readonly HashSet<int> muted = new HashSet<int>();
    readonly Dictionary<string, Dictionary<string, object>> rawSlotStyles = new Dictionary<string, Dictionary<string, object>>();
    readonly Dictionary<string, string> rawSolos = new Dictionary<string, string>();
    readonly Dictionary<string, string> rawDuets = new Dictionary<string, string>();
    readonly Dictionary<string, string> rawLastDuets = new Dictionary<string, string>();
    public string PackLoadError { get; private set; }

    volatile Style now = Style.Builtins[0];
    public Style Current => now;                    // the cat's thread reads this, so a style is replaced, never changed in place
    public event Action Changed;                    // the style, pack, or the list of styles
    public event Action Toggled, Spoke;             // Spoke: another language was chosen
    Timer saving;

    public Model()
    {
        var js = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        string s = Path.Combine(Store.Folder, "settings.json"), l = Path.Combine(Store.Folder, "styles.json"), p = Path.Combine(Store.Folder, "pack-state.json");
        try { if (File.Exists(s)) set = js.Deserialize<Settings>(File.ReadAllText(s)) ?? set; } catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is IOException) { }
        set.size = Math.Max(36, Math.Min(150, set.size)); set.opacity = Math.Max(0.3, Math.Min(1, set.opacity)); set.soundVolume = Math.Max(0.05, Math.Min(1, set.soundVolume));
        Lang.Use(set.language); Red = set.look != "parts";
        try { if (File.Exists(l)) custom.AddRange(js.Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(l)).Select(Style.FromJson)); }
        catch (Exception e) when (!(e is OutOfMemoryException)) { custom.Clear(); try { File.Copy(l, Path.Combine(Store.Folder, "styles-unreadable-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".json")); } catch (IOException) { } }
        LoadPackState(js, p);

        string envPack = Environment.GetEnvironmentVariable("CATCURSOR_PACK");
        string initialPack = !string.IsNullOrWhiteSpace(envPack) ? envPack : set.packPath;
        if (!string.IsNullOrWhiteSpace(initialPack))
        {
            try { AttachPack(CharacterPack.Load(initialPack, verifyMeshes: false), persist: false); }
            catch (Exception e) when (e is PackError || e is IOException || e is UnauthorizedAccessException) { PackLoadError = e.Message; }
        }
        now = Find();
    }

    void LoadPackState(JavaScriptSerializer js, string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var data = js.Deserialize<PackStateData>(File.ReadAllText(path));
            if (data == null) return;
            if (data.solos != null) foreach (var kv in data.solos) rawSolos[kv.Key] = kv.Value;
            if (data.duets != null) foreach (var kv in data.duets) rawDuets[kv.Key] = kv.Value;
            if (data.lastDuets != null) foreach (var kv in data.lastDuets) rawLastDuets[kv.Key] = kv.Value;
            if (data.muted != null) foreach (int id in data.muted) muted.Add(id);
            if (data.characterStyles != null) foreach (var kv in data.characterStyles) rawSlotStyles[kv.Key] = kv.Value;
        }
        catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is IOException) { }
    }

    void AttachPack(CharacterPack loaded, bool persist)
    {
        Toys.ClearPropCache();
        pack = loaded;
        PackLoadError = null;
        packSlots.Clear(); solos.Clear(); duets.Clear(); lastDuets.Clear();
        if (loaded != null)
        {
            foreach (var c in loaded.Characters)
            {
                var def = Style.ForPack(c, loaded);
                if (rawSlotStyles.TryGetValue(def.id, out var raw))
                {
                    try
                    {
                        var saved = Style.FromJson(raw);
                        if (saved.id == def.id && saved.IsPack && saved.CharacterId == c.Id) def = saved;
                    }
                    catch (Exception) { }
                }
                packSlots[def.id] = def;
                string k = c.Id.ToString();
                if (rawSolos.TryGetValue(k, out var rs))
                {
                    var m = PackVoiceMode.Parse(rs, c.Id, loaded);
                    if (m != null && m.Kind != PackVoiceKind.Duet) solos[c.Id] = m;
                }
                if (rawDuets.TryGetValue(k, out var rd))
                {
                    var m = PackVoiceMode.Parse(rd, c.Id, loaded);
                    if (m != null && m.Kind == PackVoiceKind.Duet) duets[c.Id] = m;
                }
                if (rawLastDuets.TryGetValue(k, out var rl))
                {
                    var m = PackVoiceMode.Parse(rl, c.Id, loaded);
                    if (m != null && m.Kind == PackVoiceKind.Duet) lastDuets[c.Id] = m;
                }
            }
            if (persist) set.packPath = loaded.Root;
        }
        else if (persist) set.packPath = "";
    }

    public CharacterPack LoadPackDirectory(string dir)
    {
        var loaded = CharacterPack.Load(dir, verifyMeshes: true);
        AttachPack(loaded, persist: true);
        set.selected = "pack-" + loaded.Featured;
        if (loaded.Props.Length > 0 && string.Equals(set.toy, "yarn", StringComparison.Ordinal))
            set.toy = Toys.PackPrefix + loaded.Props[0].Id;
        Touch();
        return loaded;
    }

    public CharacterPack ImportPackZip(string zipPath)
    {
        var loaded = CharacterPack.ImportZip(zipPath);
        AttachPack(loaded, persist: true);
        set.selected = "pack-" + loaded.Featured;
        if (loaded.Props.Length > 0 && string.Equals(set.toy, "yarn", StringComparison.Ordinal))
            set.toy = Toys.PackPrefix + loaded.Props[0].Id;
        Touch();
        return loaded;
    }

    public void UnloadPack()
    {
        Sounds.CancelVoice();
        PackRenderer.Shared.ClearModels();
        AttachPack(null, persist: true);
        if (Toys.ReadPackPropId(set.toy) != null) set.toy = "yarn";
        if (now.IsPack) set.selected = "midnight";
        Touch();
    }

    bool IsStyleAvailable(Style s) => !s.IsPack || (pack != null && pack.ById.ContainsKey(s.CharacterId));
    IEnumerable<Style> AvailableCustom => custom.Where(IsStyleAvailable);

    Style Find()
    {
        if (pack != null && packSlots.TryGetValue(set.selected, out var slot)) return slot;
        return AvailableCustom.Concat(Style.Builtins).FirstOrDefault(x => x.id == set.selected) ?? Style.Builtins[0];
    }

    public IEnumerable<Style> All =>
        pack == null
            ? Style.Builtins.Concat(AvailableCustom)
            : Style.Builtins.Concat(pack.Characters.Select(c => packSlots["pack-" + c.Id])).Concat(AvailableCustom);

    /// Shelf order: active pack slot first (if a pack is loaded), then user copies newest-first, then built-in animals.
    public List<Style> Gallery
    {
        get
        {
            var list = new List<Style>();
            if (pack != null)
            {
                string key = now.IsPack && packSlots.ContainsKey(now.CharacterSlot) ? now.CharacterSlot : "pack-" + pack.Featured;
                if (packSlots.TryGetValue(key, out var lead)) list.Add(lead);
            }
            list.AddRange(AvailableCustom.Reverse());
            list.AddRange(Style.Builtins);
            return list;
        }
    }

    void Touch()
    {
        var prev = now;
        now = Find();
        if (prev.CharacterId != now.CharacterId) Sounds.CancelVoice();
        SaveSoon();
        Changed?.Invoke();
    }
    public void Select(string id) { set.selected = id; Touch(); }
    public void SelectCharacter(int id)
    {
        if (pack == null || !pack.ById.ContainsKey(id)) return;
        Select("pack-" + id);
    }

    public Style PackDefaults(Style target = null)
    {
        var active = target ?? now;
        if (!active.IsPack || pack == null || !pack.ById.TryGetValue(active.CharacterId, out var c)) return Style.Builtins[0];
        var def = Style.ForPack(c, pack);
        if (!active.IsPackSlot) { def.id = active.id; def.name = active.name; }
        return def;
    }
    public void ResetPackStyle()
    {
        if (!now.IsPack || pack == null) return;
        var def = PackDefaults(now);
        Edit(s =>
        {
            s.name = def.name; s.fur = def.fur; s.fur2 = def.fur2; s.outline = def.outline;
            s.outlineWidth = def.outlineWidth; s.accent = def.accent; s.word = def.word; s.expression = def.expression;
        });
    }

    /// Changing a built-in animal makes a copy first; each pack character has its own editable slot.
    public void Edit(Action<Style> change)
    {
        var old = now; var s = old.Copy(); change(s);
        if (s.Key == old.Key) return;
        if (old.IsPackSlot && pack != null && packSlots.ContainsKey(old.id))
        {
            if (s.id != old.id || s.CharacterId != old.CharacterId) return;
            packSlots[old.id] = s;
            var def = Style.ForPack(pack.ById[old.CharacterId], pack);
            if (s.Key == def.Key) rawSlotStyles.Remove(old.id); else rawSlotStyles[old.id] = s.ToJson();
            Touch();
            return;
        }
        if (s.IsBuiltin) { s.id = NewId(); if (s.name == old.name) s.name = Lang.L("edit.copyName", "name", old.TitleFor(pack)); custom.Add(s); set.selected = s.id; }
        else { int i = custom.FindIndex(x => x.id == s.id); if (i < 0) return; custom[i] = s; }
        Touch();
    }
    static string NewId() => Guid.NewGuid().ToString().ToUpperInvariant();
    public void Add(Style s) { custom.Add(s); Select(s.id); }
    public void Duplicate() { var s = now.Copy(); s.id = NewId(); s.name = CopyName(now.TitleFor(pack)); Add(s); }
    /// "My Fox", and not "My My Fox" for a copy of a copy.
    public static string CopyName(string n)
    {
        var around = Lang.L("edit.copyName").Split(new[] { "{name}" }, StringSplitOptions.None); string a = around[0], b = around[around.Length - 1];
        return (a + b) != "" && n.StartsWith(a, StringComparison.Ordinal) && n.EndsWith(b, StringComparison.Ordinal) && n.Length > a.Length + b.Length ? n : Lang.L("edit.copyName", "name", n);
    }
    public void Speak(string id) { set.language = id; Lang.Use(id); SaveSoon(); Spoke?.Invoke(); }
    public void Remove(Style s)
    {
        custom.RemoveAll(x => x.id == s.id);
        if (set.selected == s.id) set.selected = s.IsPack && pack != null && packSlots.ContainsKey(s.CharacterSlot) ? s.CharacterSlot : "midnight";
        Touch();
    }
    public void UsePicture(string file) { string n = NewId() + Path.GetExtension(file); File.Copy(file, Path.Combine(Store.Folder, n)); Edit(s => { s.animal = Animal.picture; s.imageFile = n; }); }

    // ---- Voice preferences for pack characters
    public PackVoiceMode SoloMode(int id)
    {
        if (solos.TryGetValue(id, out var m)) return m;
        if (pack != null && id == pack.Featured) return PackVoiceMode.Fixed(pack.DefaultTake);
        return PackVoiceMode.Random;
    }
    public PackVoiceMode LastDuet(int id) => duets.TryGetValue(id, out var a) ? a : lastDuets.TryGetValue(id, out var b) ? b : null;
    public PackVoiceMode VoiceMode(int id) => duets.TryGetValue(id, out var d) ? d : SoloMode(id);
    public PackVoiceMode ActiveVoice => now.IsPack && pack != null && pack.ById.ContainsKey(now.CharacterId) ? VoiceMode(now.CharacterId) : null;

    public void ChooseVoice(PackVoiceMode value, int id)
    {
        if (pack == null || value == null) return;
        string k = id.ToString();
        if (value.Kind == PackVoiceKind.Duet)
        {
            duets[id] = value; rawDuets[k] = value.RawValue;
        }
        else
        {
            if (duets.TryGetValue(id, out var prev)) { lastDuets[id] = prev; rawLastDuets[k] = prev.RawValue; }
            duets.Remove(id); rawDuets.Remove(k);
            solos[id] = value; rawSolos[k] = value.RawValue;
        }
        SaveSoon(); Changed?.Invoke();
    }

    public bool VoiceEnabled
    {
        get => now.IsPack ? !muted.Contains(now.CharacterId) : set.sounds;
        set
        {
            if (now.IsPack)
            {
                if (value) muted.Remove(now.CharacterId);
                else { muted.Add(now.CharacterId); Sounds.CancelVoice(); }
                SaveSoon(); Changed?.Invoke();
                return;
            }
            set.sounds = value; SaveSoon(); Changed?.Invoke();
        }
    }

    public bool CanPlay(Act a) => a == Act.meow ? VoiceEnabled : set.sounds;
    public string ActionLabel(Act a)
    {
        if (a == Act.meow && ActiveVoice?.Kind == PackVoiceKind.Duet) return Lang.L("sekai.duet");
        return now.MoveLabel(a, pack);
    }

    public void Toggle(bool on) { if (set.enabled == on) return; set.enabled = on; if (!on) Sounds.CancelVoice(); SaveSoon(); Toggled?.Invoke(); }
    public void Sound(Act a, Animator animator = null)
    {
        if (!CanPlay(a)) return;
        if (a == Act.meow && now.IsPack && pack != null && pack.ById.ContainsKey(now.CharacterId))
        {
            var voice = animator != null && animator.activeVoice != null && animator.activeVoice.Number == now.CharacterId
                ? animator.activeVoice
                : ActiveVoice?.Pick(now.CharacterId, pack);
            if (voice != null) Sounds.PlayVoice(pack.VoicePath(voice), set.soundVolume, animator);
            return;
        }
        Sounds.Play(a, now.animal, set.soundVolume);
    }

    public void SaveSoon() { if (saving == null) saving = new Timer(_ => Save()); saving.Change(400, Timeout.Infinite); }
    public void Save()
    {
        lock (custom) try
        {
            Store.Write("settings.json", set);
            Store.Write("styles.json", custom.ToArray().Select(s => s.ToJson()).ToArray());
            if (rawSlotStyles.Count > 0 || rawSolos.Count > 0 || rawDuets.Count > 0 || rawLastDuets.Count > 0 || muted.Count > 0)
            {
                Store.Write("pack-state.json", new PackStateData
                {
                    solos = new Dictionary<string, string>(rawSolos),
                    duets = new Dictionary<string, string>(rawDuets),
                    lastDuets = new Dictionary<string, string>(rawLastDuets),
                    muted = muted.ToList(),
                    characterStyles = new Dictionary<string, Dictionary<string, object>>(rawSlotStyles)
                });
            }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }        // disk full or locked: try again at the next change
    }

    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public bool AtLogin
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(Run)) return k?.GetValue("Cat Cursor") is string s && s.IndexOf(Program.Exe, StringComparison.OrdinalIgnoreCase) >= 0; }
        set { using (var k = Registry.CurrentUser.CreateSubKey(Run)) if (value) k.SetValue("Cat Cursor", "\"" + Program.Exe + "\" --background"); else k.DeleteValue("Cat Cursor", false); }
    }
}
