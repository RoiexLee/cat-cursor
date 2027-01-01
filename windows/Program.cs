using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Threading;

static class Program
{
    public static readonly string Exe = Process.GetCurrentProcess().MainModule.FileName;
    const string Id = @"Local\CatCursor.App";
    static Tray tray;

    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    [STAThread]
    static int Main(string[] args)
    {
        string After(string flag) { int i = Array.IndexOf(args, flag); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        if (After("--guard") is string pid) return Guard(int.Parse(pid));
        bool testing = args.Any(a => a.EndsWith("test") || a == "--sheet" || a == "--icon" || a == "--check-pack");
        try
        {
            if (args.Contains("--check-pack")) return CheckPack(After("--check-pack") ?? Environment.GetEnvironmentVariable("CATCURSOR_PACK"));
            if (After("--packtest") is string packOut) return PackTest.Run(packOut) ? 0 : 1;
            if (After("--packuitest") is string uiOut) return PackTest.Ui(uiOut) ? 0 : 1;
            if (After("--sheet") is string sheet) { Still.Sheet(sheet); Toys.Sheet(Path.ChangeExtension(sheet, null) + "-toys.png"); return 0; }
            if (After("--icon") is string icon) { Still.Ico(Style.Builtins[0], icon); return 0; }
            if (After("--logictest") is string log) return SelfTest.Logic(log) ? 0 : 1;
            if (After("--screentest") is string shots) return SelfTest.Screen(shots) ? 0 : 1;
            if (After("--studiotest") is string win) return SelfTest.StudioTest(win) ? 0 : 1;
            return Run(args);
        }
        catch (Exception e)
        {
            SystemPointer.Restore();
            if (testing) { File.AppendAllText(Path.Combine(Path.GetTempPath(), "catcursor-error.txt"), e + "\n"); return 3; }
            Oops(e); return 2;
        }
    }

    static int Run(string[] args)
    {
        using (var one = new Mutex(true, Id, out bool first)) using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, Id + ".Show"))
        {
            if (!first) { show.Set(); return 0; }       // already running: just open its window
            AppDomain.CurrentDomain.UnhandledException += (o, e) => SystemPointer.Restore(true);
            AppDomain.CurrentDomain.ProcessExit += (o, e) => SystemPointer.Restore();
            Process.Start(new ProcessStartInfo(Exe, "--guard " + Process.GetCurrentProcess().Id) { UseShellExecute = false });
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            var model = new Model(); var overlay = new Overlay(model); tray = new Tray(model, overlay, app);
            model.Toggled += () => { if (model.set.enabled) overlay.Start(); else overlay.Stop(); };
            if (model.set.enabled) overlay.Start();
            if (!args.Contains("--background")) tray.OpenStudio();
            app.SessionEnding += (o, e) => { overlay.Stop(); model.Save(); };
            var wait = ThreadPool.RegisterWaitForSingleObject(show, (o, t) => app.Dispatcher.BeginInvoke(new Action(tray.OpenStudio)), null, -1, false);
            app.Run();
            wait.Unregister(null); overlay.Stop(); model.Save(); tray.Dispose(); return 0;
        }
    }

    /// A second, sleeping copy of the app that gives the arrow back if the first one is killed.
    static int Guard(int pid)
    {
        try { using (var p = Process.GetProcessById(pid)) p.WaitForExit(); } catch (ArgumentException) { }
        Thread.Sleep(150);
        if (!Mutex.TryOpenExisting(Id, out var again)) SystemPointer.Restore(true); else again.Dispose();     // unless it was started anew
        return 0;
    }

    static int CheckPack(string path)
    {
        AttachConsole(-1);
        string outFile = Environment.GetEnvironmentVariable("CATCURSOR_CHECK_OUT");
        void Report(string msg)
        {
            Console.WriteLine(msg);
            if (!string.IsNullOrEmpty(outFile)) File.WriteAllText(outFile, msg + "\n");
        }
        try
        {
            if (string.IsNullOrWhiteSpace(path)) throw new PackError("No pack path provided. Pass a directory or .zip after --check-pack or set CATCURSOR_PACK.");
            CharacterPack pack;
            string tempDir = null;
            if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                tempDir = Path.Combine(Path.GetTempPath(), "catcursor-check-" + Guid.NewGuid().ToString("N"));
                pack = CharacterPack.ImportZip(path, tempDir);
            }
            else pack = CharacterPack.Load(path, verifyMeshes: true);
            try
            {
                pack.CheckAudio();
                int pairs = pack.Lines.Count(l => l.Paired);
                Report($"Pack OK: format=v{pack.Format}, characters={pack.Characters.Length}, props={pack.Props.Length}, solos={pack.Lines.Length - pairs}, duets={pairs}");
                return 0;
            }
            finally { if (tempDir != null && Directory.Exists(tempDir)) try { Directory.Delete(tempDir, true); } catch (IOException) { } }
        }
        catch (Exception e)
        {
            Report("Character pack: " + e.Message);
            return 2;
        }
    }

    static int told;
    public static void Oops(Exception e)
    {
        try { File.AppendAllText(Path.Combine(Store.Folder, "errors.txt"), DateTime.Now + " " + e + "\n\n"); } catch (IOException) { }
        if (Interlocked.Exchange(ref told, 1) == 0 && Environment.GetEnvironmentVariable("CATCURSOR_DIR") == null)
            MessageBox.Show(Lang.L("error.stopped", "reason", e.Message) + "\n\n" + Lang.L("error.details", "file", Path.Combine(Store.Folder, "errors.txt")), "Cat Cursor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}

/// The icon in the corner of the taskbar, its menu, and the shortcut.
sealed class Tray : NativeWindow, IDisposable
{
    readonly Model model; readonly Overlay overlay; readonly System.Windows.Application app; readonly NotifyIcon icon; Studio studio; string drawn; IntPtr handle;

    public Tray(Model m, Overlay o, System.Windows.Application a)
    {
        model = m; overlay = o; app = a; CreateHandle(new CreateParams());
        Native.RegisterHotKey(Handle, 1, 0x4000 | 1 | 2 | 4, 'C');       // Ctrl + Alt + Shift + C
        icon = new NotifyIcon { Text = "Cat Cursor", ContextMenuStrip = new ContextMenuStrip { ImageScalingSize = new Size(28, 28) } };
        icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) OpenStudio(); };
        icon.ContextMenuStrip.Opening += (s, e) => { Fill(icon.ContextMenuStrip.Items); e.Cancel = false; };
        Fill(icon.ContextMenuStrip.Items); Draw(); icon.Visible = true; model.Changed += Draw;
    }
    protected override void WndProc(ref Message m) { if (m.Msg == 0x312) model.Toggle(!model.set.enabled); base.WndProc(ref m); }

    /// The icon follows the chosen style.
    void Draw()
    {
        var s = model.Current; string key = (model.Pack?.Root ?? "") + "|" + s.Key; if (drawn == key) return; drawn = key;
        using (var b = Still.Head(s, Math.Max(16, SystemInformation.SmallIconSize.Width), model.Pack)) { var h = b.GetHicon(); icon.Icon = Icon.FromHandle(h); if (handle != IntPtr.Zero) Native.DestroyIcon(handle); handle = h; }
    }
    void Fill(ToolStripItemCollection l)
    {
        void Add(string t, Action a, bool on = false, string keys = null, bool ok = true) => l.Add(new ToolStripMenuItem(t, null, (s, e) => a()) { Checked = on, ShortcutKeyDisplayString = keys, Enabled = ok });
        l.Clear();
        Add(Lang.L(model.set.enabled ? "menu.off" : "menu.on"), () => model.Toggle(!model.set.enabled), false, "Ctrl+Alt+Shift+C"); l.Add(new ToolStripSeparator());
        var styles = new ToolStripMenuItem(Lang.L("menu.style")); ((ToolStripDropDownMenu)styles.DropDown).ImageScalingSize = new Size(28, 28);
        foreach (var s in model.Gallery) { string id = s.id; styles.DropDownItems.Add(new ToolStripMenuItem(s.TitleFor(model.Pack).Replace("&", "&&"), Studio.ThumbPicture(s, 56, model.Pack), (o, e) => model.Select(id)) { Checked = id == model.Current.id }); }
        l.Add(styles);
        if (model.Pack != null)
        {
            var cast = new ToolStripMenuItem(Lang.L("sekai.choose"));
            foreach (var c in model.Pack.Characters) { int cid = c.Id; cast.DropDownItems.Add(new ToolStripMenuItem(c.Name.Replace("&", "&&"), null, (o, e) => model.SelectCharacter(cid)) { Checked = model.Current.IsPack && model.Current.CharacterId == cid }); }
            l.Add(cast);
        }
        var packMenu = new ToolStripMenuItem(Lang.L(model.Pack != null ? "pack.change" : "pack.import"));
        packMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.L("pack.importZip"), null, (o, e) => PackActions.ImportZipDialog(studio, model)));
        packMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.L("pack.importFolder"), null, (o, e) => PackActions.ChooseFolderDialog(studio, model)));
        if (model.Pack != null)
        {
            packMenu.DropDownItems.Add(new ToolStripSeparator());
            packMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.L("pack.remove"), null, (o, e) => { PackImages.Clear(); model.UnloadPack(); }));
        }
        l.Add(packMenu);
        Add(Lang.L("menu.perch"), () => { model.set.perch = !model.set.perch; model.SaveSoon(); }, model.set.perch, ok: model.set.enabled);
        Add(Lang.L("menu.music"), () => { model.set.musicCheer = !model.set.musicCheer; model.SaveSoon(); }, model.set.musicCheer, ok: model.set.enabled);
        Add(Lang.L(overlay.HasYarn ? "menu.yarnAway" : "menu.yarnThrow"), overlay.ToggleYarn, ok: model.set.enabled);
        if (model.Current.IsPack && model.Pack != null)
            Add(Lang.L("pack.voice"), () => { model.VoiceEnabled = !model.VoiceEnabled; model.Sound(Act.meow); }, model.VoiceEnabled);
        Add(Lang.L("menu.sounds"), () => { model.set.sounds = !model.set.sounds; model.SaveSoon(); model.Sound(model.Current.IsPack ? Act.leftPaw : Act.meow); }, model.set.sounds); l.Add(new ToolStripSeparator());
        Add(Lang.L("menu.customize"), OpenStudio); Add(Lang.L("menu.quit"), app.Shutdown);
    }
    public void OpenStudio()
    {
        if (studio == null) { studio = new Studio(model); studio.Closed += (o, e) => studio = null; System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(studio); }
        if (studio.WindowState == System.Windows.WindowState.Minimized) studio.WindowState = System.Windows.WindowState.Normal;
        studio.Show(); studio.Activate();
    }
    public void Dispose() { Native.UnregisterHotKey(Handle, 1); icon.Visible = false; icon.Dispose(); DestroyHandle(); }
}
