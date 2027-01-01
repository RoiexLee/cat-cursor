using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

/// Offline verification suite for external 3D character packs (--packtest <outDir>).
/// Validates skeleton rigidity/hierarchy, expressions, D3D11 pixel coverage, cat coexistence and writes visual sheets.
static class PackTest
{
    public static bool Run(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new StringBuilder();
        bool ok = true;
        void Check(string name, bool pass, object note = null) { log.AppendLine((pass ? "PASS " : "FAIL ") + name + "  " + note); ok &= pass; }

        string packPath = Environment.GetEnvironmentVariable("CATCURSOR_PACK");
        if (string.IsNullOrWhiteSpace(packPath)) { File.WriteAllText(Path.Combine(dir, "packtest.txt"), "FAIL CATCURSOR_PACK not set\n"); return false; }

        var pack = CharacterPack.Load(packPath, verifyMeshes: true);
        Check("pack loaded", pack.Characters.Length >= 1, $"format=v{pack.Format}, chars={pack.Characters.Length}, props={pack.Props.Length}, featured={pack.Featured}");

        var featured = pack.FeaturedCharacter;
        var baseStyle = Style.ForPack(featured, pack);
        var rig = PackRenderer.Shared.RigFor(pack, featured.Id);
        var motion = new PackMotion();
        var anim = new Animator();

        // 1. Skeleton rigidity + parent-child continuity across all acts & angles
        int samples = 0, rigidBad = 0, hierBad = 0, faceBad = 0;
        foreach (Act act in Enum.GetValues(typeof(Act)))
        {
            anim.activeVoice = act == Act.meow ? pack.DefaultTake : null;
            anim.play(act, true);
            for (int j = 0; j < 24; j++)
            {
                anim.heading = j * M.PI / 12f;
                anim.step(1f / 60f);
                var f = motion.Frame(anim, rig, pack, bones: true);
                samples++;
                if (f.Face.x < 0 || f.Face.x >= 32 || f.Face.y < 0 || f.Face.y >= 16) faceBad++;
                for (int k = 0; k < f.Palette.Length; k++)
                {
                    if (Math.Abs(f.Palette[k].Det3x3() - 1f) > 0.001f) rigidBad++;
                    int parent = rig.Joints[k].Parent;
                    if (parent >= 0)
                    {
                        var p0 = f.Palette[k].Point(rig.Joints[k].Pivot);
                        var p1 = f.Palette[parent].Point(rig.Joints[k].Pivot);
                        if ((p0 - p1).Length > 0.001f) hierBad++;
                    }
                }
            }
        }
        Check("skeleton rigidity & hierarchy", rigidBad == 0 && hierBad == 0 && faceBad == 0, $"{samples} samples, rigidBad={rigidBad}, hierBad={hierBad}, faceBad={faceBad}");

        // 2. Render featured character expressions and verify all fixed expressions differ visually
        var exprHashes = new HashSet<string>();
        int exprOob = 0;
        var exprSheet = new Bitmap(240 * 3, 220 * 2, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(exprSheet))
        {
            g.Clear(Color.FromArgb(244, 244, 242));
            int idx = 0;
            foreach (PackExpression e in Enum.GetValues(typeof(PackExpression)))
            {
                var s = baseStyle.Copy(); s.expression = e == PackExpression.auto ? null : e.ToString();
                using (var bmp = Still.Image(s, Act.idle, 0.3f, -M.PI / 2f, scale: 1f, shadow: 0f, pack: pack))
                {
                    var (solid, center, clipped, hash) = Inspect(bmp);
                    if (solid < 2400 || solid > 9000 || center < 1000 || clipped) exprOob++;
                    if (e != PackExpression.auto) exprHashes.Add(hash);
                    g.DrawImage(bmp, (idx % 3) * 240, (idx / 3) * 220);
                }
                idx++;
            }
        }
        exprSheet.Save(Path.Combine(dir, "expressions.png"), ImageFormat.Png);
        exprSheet.Dispose();
        Check("expressions distinct and well-framed", exprHashes.Count == 5 && exprOob == 0, $"unique={exprHashes.Count}/5, bad={exprOob}");

        // 3. Render featured character action + angle contact sheet (front/side/back + key actions + bones)
        var poses = new (string label, Act act, float t, float h, bool bones)[]
        {
            ("front", Act.idle, 0.4f, -M.PI / 2f, false),
            ("3quarter", Act.idle, 0.4f, -1.9f, false),
            ("side", Act.idle, 0.4f, 0f, false),
            ("back", Act.idle, 0.4f, M.PI / 2f, false),
            ("walk", Act.walk, 0.18f, -1.9f, false),
            ("run", Act.run, 0.11f, -1.9f, false),
            ("sit", Act.sit, 0.6f, -M.PI / 2f, false),
            ("sleep", Act.sleep, 2.3f, -M.PI / 2f, false),
            ("wave", Act.leftPaw, 0.18f, -1.8f, false),
            ("startle", Act.rightPaw, 0.18f, -1.8f, false),
            ("cheer", Act.meow, 0.45f, -M.PI / 2f, false),
            ("dizzy", Act.fall, 1.4f, -1.9f, false),
            ("purr", Act.purr, 0.6f, -1.9f, false),
            ("roll", Act.roll, 0.4f, -1.9f, false),
            ("play", Act.play, 0.6f, -1.9f, false),
            ("bones", Act.idle, 0.4f, -1.9f, true)
        };
        int poseBad = 0;
        const int cw = 240, ch = 220;
        using (var sheet = new Bitmap(cw * 4, ch * 4, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(240, 240, 238));
            for (int i = 0; i < poses.Length; i++)
            {
                var p = poses[i];
                using (var bmp = Still.Image(baseStyle, p.act, p.t, p.h, scale: 1f, bones: p.bones, pack: pack))
                {
                    var (solid, center, clipped, _) = Inspect(bmp);
                    if (solid < 2200 || center < 900) poseBad++;
                    g.DrawImage(bmp, (i % 4) * cw, (i / 4) * ch);
                }
            }
            sheet.Save(Path.Combine(dir, "featured-poses.png"), ImageFormat.Png);
        }
        Check("featured 16-pose contact sheet", poseBad == 0, $"bad={poseBad}");

        // 4. Render all characters in the pack and verify every character renders cleanly & uniquely,
        //    plus verify alternating back to built-in Cat SDF works with zero D3D11 state corruption.
        var castHashes = new HashSet<string>();
        int castBad = 0;
        int cols = 8, rows = (pack.Characters.Length + cols - 1) / cols;
        using (var castSheet = new Bitmap(cols * 180, rows * 165, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(castSheet))
        {
            g.Clear(Color.FromArgb(244, 244, 242));
            for (int i = 0; i < pack.Characters.Length; i++)
            {
                var c = pack.Characters[i];
                var s = Style.ForPack(c, pack);
                using (var bmp = Still.Image(s, Act.idle, 0.35f, -1.75f, scale: 0.75f, pack: pack))
                {
                    var (solid, center, _, hash) = Inspect(bmp);
                    if (solid < 1100 || center < 500) castBad++;
                    castHashes.Add(hash);
                    g.DrawImage(bmp, (i % cols) * 180, (i / cols) * 165);
                }
            }
            castSheet.Save(Path.Combine(dir, "cast-all.png"), ImageFormat.Png);
        }
        Check("all pack characters render uniquely", castBad == 0 && castHashes.Count == pack.Characters.Length, $"rendered={castHashes.Count}/{pack.Characters.Length}, bad={castBad}");

        // 5. Alternating D3D11 coexistence: Cat -> Pack -> Cat -> Pack
        using (var catBefore = Still.Image(Style.Builtins[0], Act.idle, 0.2f, -2.3f, scale: 1f))
        using (var packMid = Still.Image(baseStyle, Act.idle, 0.2f, -1.75f, scale: 1f, pack: pack))
        using (var catAfter = Still.Image(Style.Builtins[0], Act.idle, 0.2f, -2.3f, scale: 1f))
        {
            var (_, _, _, h1) = Inspect(catBefore);
            var (sp, _, _, _) = Inspect(packMid);
            var (_, _, _, h2) = Inspect(catAfter);
            Check("D3D11 state clean between Cat and Pack", h1 == h2 && sp > 2200, $"catMatch={h1 == h2}, packSolid={sp}");
            catAfter.Save(Path.Combine(dir, "cat-after-pack.png"), ImageFormat.Png);
        }

        // 6. Badge & AppIcon check
        using (var badge = Still.Badge(baseStyle, 144, pack))
        using (var icon = Still.AppIcon(baseStyle, 256, pack))
        {
            badge.Save(Path.Combine(dir, "badge.png"), ImageFormat.Png);
            icon.Save(Path.Combine(dir, "appicon.png"), ImageFormat.Png);
            var (sb, _, _, _) = Inspect(badge);
            var (si, _, _, _) = Inspect(icon);
            Check("badge and app icon", sb > 10000 && si > 40000, $"badge={sb}, icon={si}");
        }

        // 7. Follower double-click, anti-false-trigger, 3/4 walk heading and mouth sequence
        var flw = new Follower { pack = pack, CharacterId = featured.Id, PackVoice = PackVoiceMode.Fixed(pack.DefaultTake) };
        flw.jump(new P2(500, 350));
        void Step(MouseSample ms, int n = 1) { for (int i = 0; i < n; i++) { flw.step(1.0 / 60.0, ms); ms.leftClicks = ms.rightClicks = ms.otherClicks = 0; } }
        Step(new MouseSample { p = new P2(500, 350), volume = 0.7f });
        bool volIgnored = flw.cue == null && flw.anim.act != Act.meow;
        Step(new MouseSample { p = new P2(500, 350), leftClicks = 1 });
        Step(new MouseSample { p = new P2(500, 350), rightClicks = 1 });
        Step(new MouseSample { p = new P2(500, 350), leftClicks = 1 });
        bool rightResets = flw.cue == Act.leftPaw;
        Step(new MouseSample { p = new P2(520, 350), leftClicks = 1 });
        bool farResets = flw.cue == Act.leftPaw;
        int waitFrames = (int)Math.Ceiling(System.Windows.Forms.SystemInformation.DoubleClickTime / 1000.0 * 60.0) + 2;
        Step(new MouseSample { p = new P2(520, 350) }, waitFrames);
        Step(new MouseSample { p = new P2(520, 350), leftClicks = 1 });
        bool slowResets = flw.cue == Act.leftPaw;
        Step(new MouseSample { p = new P2(520, 350) }, 3);
        Step(new MouseSample { p = new P2(520, 350), leftClicks = 1 });
        bool dblTriggers = flw.cue == Act.meow && Equals(flw.anim.activeVoice, pack.DefaultTake);
        int extraCues = 0, totalFrames = (int)Math.Ceiling(pack.DefaultTake.Duration * 60.0);
        float midHeading = 0;
        for (int i = 0; i < totalFrames + 5; i++)
        {
            flw.step(1.0 / 60.0, new MouseSample { p = new P2(520, 350) });
            if (flw.cue != null) extraCues++;
            if (i == totalFrames - 2) midHeading = flw.anim.heading;
        }
        bool cheerEnds = flw.anim.act != Act.meow && extraCues == 0 && Math.Abs(midHeading + M.PI / 2f) < 0.08f;
        Check("double-click voice & filtering", volIgnored && rightResets && farResets && slowResets && dblTriggers && cheerEnds,
            $"vol={volIgnored}, r={rightResets}, far={farResets}, slow={slowResets}, dbl={dblTriggers}, end={cheerEnds}");

        bool walkAngleOk = true;
        foreach (double sign in new[] { -1.0, 1.0 })
        {
            var w = new Follower { pack = pack, CharacterId = featured.Id, PackVoice = PackVoiceMode.Fixed(pack.DefaultTake) };
            w.jump(new P2(0, 0));
            for (int j = 0; j < 120; j++) w.step(1.0 / 60.0, new MouseSample { p = new P2(j * sign * 2, 0) });
            if (w.anim.act != Act.walk || Math.Cos(w.anim.heading) * sign <= 0.7 || Math.Sin(w.anim.heading) >= -0.2) walkAngleOk = false;
        }
        Check("3/4 walk heading bias", walkAngleOk);

        // 8. Voice round-trip, speaker boundaries & duet rendering sheet
        int voiceBad = 0;
        foreach (var line in pack.Lines)
        {
            var mode = line.Paired ? PackVoiceMode.Duet(line.Partner, line.Key) : PackVoiceMode.Fixed(line);
            if (!Equals(PackVoiceMode.Parse(mode.RawValue, line.Number, pack), mode)) voiceBad++;
            if (!line.Speaking(line.Number, line.LeadEnd * 0.5f)) voiceBad++;
            if (line.Paired)
            {
                float midGap = line.LeadEnd + 0.05f, replyMid = (line.GuestStart + line.Duration) * 0.5f;
                if (line.Speaking(line.Number, midGap) || line.Speaking(line.Partner, midGap)) voiceBad++;
                if (line.Speaking(line.Number, replyMid) || !line.Speaking(line.Partner, replyMid)) voiceBad++;
            }
        }
        Check("all voices round-trip & speaker boundaries", voiceBad == 0, $"lines={pack.Lines.Length}, bad={voiceBad}");

        // Render duet 4-stage contact sheet (entering, lead speaking, handoff pause, partner speaking)
        var duetLine = pack.Lines.FirstOrDefault(l => l.Paired && l.Number == featured.Id) ?? pack.Lines.FirstOrDefault(l => l.Paired);
        if (duetLine != null)
        {
            var leadStyle = Style.ForPack(pack.ById[duetLine.Number], pack);
            float[] times = { 0.08f, duetLine.LeadEnd * 0.45f, duetLine.LeadEnd + 0.05f, (duetLine.GuestStart + duetLine.Duration) * 0.5f };
            int duetBad = 0;
            using (var duetSheet = new Bitmap(480 * 2, 440 * 2, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(duetSheet))
            using (var surf = new Surface(480, 440))
            using (var viewState = new PackViewState())
            {
                g.Clear(Color.FromArgb(244, 244, 242));
                var da = new Animator { heading = -M.PI / 2f, activeVoice = duetLine };
                da.play(Act.meow, true);
                for (int i = 0; i < times.Length; i++)
                {
                    da.seek(times[i]);
                    Still.Live(surf, da, leadStyle, 2f, 0, 0, false, pack, viewState);
                    var (solid, _, _, _) = Inspect(surf.bmp);
                    if (solid < 10000) duetBad++;
                    g.DrawImage(surf.bmp, (i % 2) * 480, (i / 2) * 440);
                }
                duetSheet.Save(Path.Combine(dir, "duet-frames.png"), ImageFormat.Png);
            }
            Check("duet 4-frame composite sheet", duetBad == 0, $"pair={duetLine.Number}+{duetLine.Partner}, bad={duetBad}");

            // Silent smoke test for WAV and M4A playback via STA MediaPlayer
            Sounds.PlayVoice(pack.VoicePath(pack.DefaultTake), 0, anim);
            System.Threading.Thread.Sleep(150);
            Sounds.PlayVoice(pack.VoicePath(duetLine), 0, anim);
            System.Threading.Thread.Sleep(150);
            Sounds.CancelVoice(anim);
            Check("WAV & M4A STA MediaPlayer smoke", true, $"{pack.DefaultTake.Filename} + {duetLine.Filename}");
        }

        // 9. v2 custom props rendering, per-character tinting and perch mode verification
        if (pack.Props.Length > 0)
        {
            int propBad = 0;
            using (var propSheet = new Bitmap(240 * pack.Props.Length, 220, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(propSheet))
            using (var surf = new Surface(240, 220))
            using (var vs = new PackViewState())
            {
                g.Clear(Color.FromArgb(244, 244, 242));
                for (int i = 0; i < pack.Props.Length; i++)
                {
                    var prop = pack.Props[i];
                    var pa = new Animator { heading = -M.PI / 2f, activePack = pack, packPropWanted = prop.Id };
                    pa.play(Act.play, true);
                    pa.seek(0.45f);
                    Still.Live(surf, pa, baseStyle, 1f, 0, 0, false, pack, vs);
                    var (solid, center, _, _) = Inspect(surf.bmp);
                    if (solid < 2400 || center < 900) propBad++;
                    g.DrawImage(surf.bmp, i * 240, 0);
                }
                propSheet.Save(Path.Combine(dir, "props-play.png"), ImageFormat.Png);
            }
            Check("v2 custom props render cleanly", propBad == 0, $"props={pack.Props.Length}, bad={propBad}");
        }

        // Perch mode: walks to perchPoint, ignores distant mouse/clicks, still responds to nearby clicks
        var pf = new Follower { pack = pack, CharacterId = featured.Id, PackVoice = PackVoiceMode.Fixed(pack.DefaultTake), perch = true, perchPoint = new P2(800, -500) };
        pf.jump(new P2(500, -500));
        for (int i = 0; i < 120; i++) pf.step(1.0 / 60.0, new MouseSample { p = new P2(100, -100) });
        bool reachedPerch = M.hypot(pf.pos.x - 800, pf.pos.y + 500) < 4.0;
        pf.step(1.0 / 60.0, new MouseSample { p = new P2(100, -100), leftClicks = 1 });
        bool ignoresFarClick = pf.cue == null;
        pf.step(1.0 / 60.0, new MouseSample { p = new P2(800, -460), leftClicks = 1 });
        bool respondsNearClick = pf.cue == Act.leftPaw;
        Check("perch mode stays anchored & responds nearby", reachedPerch && ignoresFarClick && respondsNearClick,
            $"reached={reachedPerch}, ignoreFar={ignoresFarClick}, nearClick={respondsNearClick}");

        // 10. Music cheer tracker (anti-ping, anti-self-trigger, beat pulse, auto-cheer prop, release) + render sheet
        var mt = new MusicTracker();
        for (int i = 0; i < 30; i++) mt.Step(1f / 60f, 0.7f, false); // 0.5s notification ping
        bool pingIgnored = !mt.Current.Active;
        mt.Reset();
        for (int i = 0; i < 120; i++) mt.Step(1f / 60f, 0.8f, true); // 2.0s self voice
        bool selfIgnored = !mt.Current.Active;
        mt.Reset();
        float maxBeat = 0f;
        for (int i = 0; i < 180; i++) // 3.0s rhythmic ~130 BPM track (beat every 0.46s)
        {
            float sec = i / 60f;
            float beatPeak = (sec % 0.46f) < 0.08f ? 0.85f : 0.22f;
            var st = mt.Step(1f / 60f, beatPeak, false);
            if (st.BeatPulse > maxBeat) maxBeat = st.BeatPulse;
        }
        bool musicOn = mt.Current.Active && maxBeat > 0.5f && mt.Current.BeatSpeed > 5.5f && mt.Current.BeatSpeed < 8.5f;

        // Perched follower with toy=none must still auto-cheer with pack's cheer prop when music is active
        var mf = new Follower { pack = pack, CharacterId = featured.Id, PackVoice = PackVoiceMode.Fixed(pack.DefaultTake), perch = true, perchPoint = new P2(800, -500), toy = Plaything.none, musicCheer = true, music = mt.Current };
        mf.jump(new P2(800, -500));
        for (int i = 0; i < 20; i++) mf.step(1.0 / 60.0, new MouseSample { p = new P2(100, -100) });
        var cheerProp = pack.DefaultCheerProp();
        bool autoCheerProp = mf.anim.act == Act.play && mf.anim.musicCheering && (cheerProp == null || mf.anim.activePackProp == cheerProp.Id);

        for (int i = 0; i < 150; i++) mt.Step(1f / 60f, 0f, false); // 2.5s silence
        bool musicOff = !mt.Current.Active;
        mf.music = mt.Current;
        for (int i = 0; i < 10; i++) mf.step(1.0 / 60.0, new MouseSample { p = new P2(100, -100) });
        bool cheerStopped = !mf.anim.musicCheering && mf.anim.act != Act.play;
        Check("music cheer tracker & auto cheer prop", pingIgnored && selfIgnored && musicOn && autoCheerProp && musicOff && cheerStopped,
            $"ping={pingIgnored}, self={selfIgnored}, on={musicOn}, maxBeat={maxBeat:0.00}, speed={mt.Current.BeatSpeed:0.00}, autoProp={autoCheerProp}, off={musicOff}, stop={cheerStopped}");

        // Real COM STA regression: SystemVolume.Read + SystemAudioMeter.ReadPeak on consecutive STA threads must never throw InvalidCastException
        Exception comErr = null;
        float samplePeak = -1f;
        for (int round = 0; round < 2 && comErr == null; round++)
        {
            var th = new System.Threading.Thread(() =>
            {
                try
                {
                    var v1 = SystemVolume.Read();
                    using (var am = new SystemAudioMeter())
                    {
                        samplePeak = am.ReadPeak(0.016);
                        samplePeak = am.ReadPeak(2.1); // triggers Rebind
                    }
                    var v2 = SystemVolume.Read();
                }
                catch (Exception ex) { comErr = ex; }
            });
            th.SetApartmentState(System.Threading.ApartmentState.STA);
            th.Start();
            th.Join(5000);
        }
        Check("Core Audio STA volume + meter interop", comErr == null && samplePeak >= 0f && samplePeak <= 1f,
            comErr != null ? comErr.ToString() : $"peak={samplePeak:0.000}");

        // Render 3-panel music cheer showcase: Emu (pink), Miku (teal if present), Midnight Cat (built-in)
        using (var sheet = new Bitmap(240 * 3, 220, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(sheet))
        using (var surf = new Surface(240, 220))
        using (var vs = new PackViewState())
        {
            g.Clear(Color.FromArgb(244, 244, 242));
            var mikuChar = pack.ById.TryGetValue(121, out var mc) ? mc : featured;
            var showcase = new[] { baseStyle, Style.ForPack(mikuChar, pack), Style.Builtins[0] };
            for (int i = 0; i < showcase.Length; i++)
            {
                var ma = new Animator
                {
                    heading = i == 2 ? -2.2f : -M.PI / 2f,
                    activePack = i == 2 ? null : pack,
                    musicCheering = true,
                    musicEnergy = 0.85f,
                    beatPulse = 0.92f,
                    beatSpeed = 7.4f
                };
                ma.play(Act.play, true);
                ma.seek(0.42f);
                Still.Live(surf, ma, showcase[i], 1f, 0, 0, false, i == 2 ? null : pack, vs);
                g.DrawImage(surf.bmp, i * 240, 0);
            }
            sheet.Save(Path.Combine(dir, "music-cheer.png"), ImageFormat.Png);
        }

        File.WriteAllText(Path.Combine(dir, "packtest.txt"), log.ToString());
        return ok;
    }

    /// Opens the real WPF Studio window with and without a pack, exercises pack UI flows and saves screenshots for visual review.
    public static bool Ui(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new StringBuilder();
        bool ok = true;
        void Check(string name, bool pass, object note = null) { log.AppendLine((pass ? "PASS " : "FAIL ") + name + "  " + note); ok &= pass; }

        string packPath = Environment.GetEnvironmentVariable("CATCURSOR_PACK");
        if (string.IsNullOrWhiteSpace(packPath)) { File.WriteAllText(Path.Combine(dir, "packui.txt"), "FAIL CATCURSOR_PACK not set\n"); return false; }

        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        Exception bad = null;
        app.DispatcherUnhandledException += (o, e) => { bad = e.Exception; e.Handled = true; };
        void Wait(double secs)
        {
            var f = new System.Windows.Threading.DispatcherFrame();
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(secs) };
            t.Tick += (o, e) => { t.Stop(); f.Continue = false; };
            t.Start();
            System.Windows.Threading.Dispatcher.PushFrame(f);
        }

        // 1. Start without pack (clear env temporarily)
        Environment.SetEnvironmentVariable("CATCURSOR_PACK", null);
        var model = new Model();
        model.set.sounds = false;
        model.Speak("zh-Hans");
        var studio = new Studio(model);
        studio.Show();
        Wait(0.8);
        studio.Snap(Path.Combine(dir, "ui-no-pack.png"));
        Check("studio opens cleanly without pack", bad == null && model.Pack == null);

        // 2. Load pack dynamically at runtime
        model.LoadPackDirectory(packPath);
        model.VoiceEnabled = false;
        Wait(0.8);
        studio.Snap(Path.Combine(dir, "ui-pack-emu.png"));
        Check("runtime pack load switches to featured character", bad == null && model.Pack != null && model.Current.IsPack && model.Current.CharacterId == model.Pack.Featured);

        // 3. Switch to duet mode and audition
        var partners = model.Pack.Partners(model.Current.CharacterId);
        if (partners.Count > 0)
        {
            model.ChooseVoice(PackVoiceMode.Duet(partners[0].Id, null), model.Current.CharacterId);
            Wait(0.4);
            studio.Snap(Path.Combine(dir, "ui-pack-duet.png"));
            Check("duet voice panel renders", bad == null && model.ActiveVoice?.Kind == PackVoiceKind.Duet);
        }

        // 4. Open roster overlay (All view + click a group tab)
        studio.OpenRoster(true);
        Wait(0.4);
        studio.Snap(Path.Combine(dir, "ui-pack-roster.png"));
        var tabBtn = FindButtonByName(studio, "25点，Nightcord见。");
        if (tabBtn != null)
        {
            tabBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Wait(0.3);
            studio.Snap(Path.Combine(dir, "ui-pack-roster-tab.png"));
        }
        Check("roster overlay opens & group tab switches", bad == null && studio.RosterOpen && tabBtn != null);
        studio.OpenRoster(false);
        Wait(0.2);

        // 5. Cursor tab for pack character (shows v2 props + perch toggle) and live cheer prop stage
        studio.OpenTab(5);
        Wait(0.4);
        if (model.Pack.Props.Length > 0)
        {
            var firstProp = FindButtonByName(studio, Lang.L("toy.packGroup") + ": " + model.Pack.Props[0].Name);
            firstProp?.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }
        Wait(0.45);
        studio.Snap(Path.Combine(dir, "ui-pack-cursor-tab.png"));
        Check("pack cursor tab renders", bad == null);

        // 6. Unload pack dynamically and verify safe fallback to cat
        model.UnloadPack();
        Wait(0.4);
        Check("runtime unload falls back cleanly", bad == null && model.Pack == null && !model.Current.IsPack);

        studio.Close();
        Wait(0.2);
        Check("studio closes without errors", bad == null, bad);
        File.WriteAllText(Path.Combine(dir, "packui.txt"), log.ToString());
        return ok;
    }

    static System.Windows.Controls.Button FindButtonByName(System.Windows.DependencyObject root, string name)
    {
        if (root == null) return null;
        if (root is System.Windows.Controls.Button b && System.Windows.Automation.AutomationProperties.GetName(b) == name) return b;
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>())
        {
            var found = FindButtonByName(child, name);
            if (found != null) return found;
        }
        return null;
    }

    static unsafe (int solid, int center, bool clipped, string hash) Inspect(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height, solid = 0, center = 0;
        bool clipped = false;
        ulong h1 = 14695981039346656037UL;
        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int x0 = (int)(w * 0.35), x1 = (int)(w * 0.65), y0 = (int)(h * 0.30), y1 = (int)(h * 0.78);
            for (int y = 0; y < h; y++)
            {
                byte* row = (byte*)bd.Scan0 + y * bd.Stride;
                for (int x = 0; x < w; x++)
                {
                    byte b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2], a = row[x * 4 + 3];
                    h1 ^= (ulong)(b | (g << 8) | (r << 16) | (a << 24));
                    h1 *= 1099511628211UL;
                    if (a > 0 && (x == 0 || x == w - 1 || y == 0 || y == h - 1)) clipped = true;
                    if (a > 127) solid++;
                    if (a > 240 && x >= x0 && x < x1 && y >= y0 && y < y1) center++;
                }
            }
        }
        finally { bmp.UnlockBits(bd); }
        return (solid, center, clipped, h1.ToString("X16"));
    }
}
