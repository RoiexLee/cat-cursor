using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Threading;

/// Short built-in effects via winmm waveOut, plus external pack voice playback (WAV & M4A) via a dedicated STA MediaPlayer thread.
static class Sounds
{
    public static readonly string[] Names = new[] { "tap", "tap2", "roll", "purr", "fall" }.Concat(Style.EditableAnimals.Select(a => "voice-" + a)).ToArray();
    static string Name(Act a, Animal n)
    {
        switch (a)
        {
            case Act.leftPaw: case Act.bothPaws: return "tap";
            case Act.rightPaw: return "tap2";
            case Act.roll: case Act.purr: case Act.fall: return a.ToString();
            case Act.meow: return n == Animal.pack ? null : "voice-" + n;
            default: return null;
        }
    }
    [StructLayout(LayoutKind.Sequential, Pack = 2)] struct Format { public ushort tag, channels; public uint rate, bytes; public ushort align, bits, extra; }
    [StructLayout(LayoutKind.Sequential)] struct Header { public IntPtr data; public uint length, recorded; public IntPtr user; public uint flags, loops; public IntPtr next, reserved; }
    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr h, int device, ref Format f, IntPtr cb, IntPtr inst, int flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr h);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr h);

    sealed class Wave { public Format f; public short[] samples; }
    static readonly Dictionary<string, Wave> cache = new Dictionary<string, Wave>();
    static readonly Dictionary<string, DateTime> began = new Dictionary<string, DateTime>();
    static int playing;
    static long selfAudioUntilTicks;
    static volatile bool voiceActive;

    static void MarkSelfAudio(double seconds)
    {
        long target = DateTime.UtcNow.AddSeconds(seconds).Ticks;
        while (true)
        {
            long cur = Interlocked.Read(ref selfAudioUntilTicks);
            if (cur >= target) return;
            if (Interlocked.CompareExchange(ref selfAudioUntilTicks, target, cur) == cur) return;
        }
    }

    public static bool IsSelfAudioActive => voiceActive || DateTime.UtcNow.Ticks < Interlocked.Read(ref selfAudioUntilTicks);

    static Wave Load(string n)
    {
        lock (cache)
        {
            if (cache.TryGetValue(n, out var hit)) return hit;
            using (var r = new BinaryReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(n + ".wav") ?? throw new FileNotFoundException(n)))
            {
                var w = new Wave(); r.ReadBytes(12);
                while (w.samples == null)
                {
                    string id = new string(r.ReadChars(4)); int size = r.ReadInt32();
                    if (id == "fmt ") { w.f = new Format { tag = r.ReadUInt16(), channels = r.ReadUInt16(), rate = r.ReadUInt32(), bytes = r.ReadUInt32(), align = r.ReadUInt16(), bits = r.ReadUInt16() }; r.ReadBytes(size - 16); }
                    else if (id == "data") { var b = r.ReadBytes(size); w.samples = new short[b.Length / 2]; Buffer.BlockCopy(b, 0, w.samples, 0, w.samples.Length * 2); }
                    else r.ReadBytes(size);
                }
                return cache[n] = w;
            }
        }
    }
    public static void Play(Act a, Animal animal, double volume)
    {
        var n = Name(a, animal); if (n == null) return;
        lock (began)    // holding a volume key must not stutter
        {
            if (!n.StartsWith("tap") && began.TryGetValue(n, out var t) && (DateTime.UtcNow - t).TotalSeconds < 0.45) return;
            if (playing >= 6) return;
            began[n] = DateTime.UtcNow; playing++;
            MarkSelfAudio(0.6);
        }
        ThreadPool.QueueUserWorkItem(_ => { try { Out(n, volume); } finally { lock (began) playing--; } });      // waking the speakers must never stall the cat
    }
    static bool Out(string n, double volume)
    {
        var w = Load(n); var f = w.f; var s = Array.ConvertAll(w.samples, x => (short)(x * volume));
        if (waveOutOpen(out var h, -1, ref f, IntPtr.Zero, IntPtr.Zero, 0) != 0) return false;      // no speakers
        var pin = GCHandle.Alloc(s, GCHandleType.Pinned); int size = Marshal.SizeOf(typeof(Header)); var hdr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(new Header { data = pin.AddrOfPinnedObject(), length = (uint)s.Length * 2 }, hdr, false);
            if (waveOutPrepareHeader(h, hdr, size) != 0 || waveOutWrite(h, hdr, size) != 0) return false;
            var end = DateTime.UtcNow.AddSeconds((double)s.Length / f.channels / f.rate + 2);
            while ((((Header)Marshal.PtrToStructure(hdr, typeof(Header))).flags & 1) == 0 && DateTime.UtcNow < end) Thread.Sleep(15);
            return true;
        }
        finally { waveOutReset(h); waveOutUnprepareHeader(h, hdr, size); waveOutClose(h); pin.Free(); Marshal.FreeHGlobal(hdr); }
    }
    /// For the tests: the sounds that are missing or empty.
    public static string[] Broken() => Names.Where(n => { try { var w = Load(n); return w.samples.Length < 1000 || w.f.bits != 16; } catch (IOException) { return true; } }).ToArray();

    // ---- External pack voices (WAV & M4A) via a single dedicated STA MediaPlayer thread
    static readonly object voiceGate = new object();
    static Dispatcher voiceDisp;
    static MediaPlayer voicePlayer;
    static object voiceOwner;

    static Dispatcher EnsureVoiceHost()
    {
        lock (voiceGate)
        {
            if (voiceDisp != null) return voiceDisp;
            var ready = new ManualResetEventSlim(false);
            var th = new Thread(() =>
            {
                voiceDisp = Dispatcher.CurrentDispatcher;
                voicePlayer = new MediaPlayer();
                voicePlayer.MediaEnded += (o, e) => { voicePlayer.Stop(); voiceOwner = null; voiceActive = false; MarkSelfAudio(0.35); };
                voicePlayer.MediaFailed += (o, e) => { voicePlayer.Close(); voiceOwner = null; voiceActive = false; };
                ready.Set();
                Dispatcher.Run();
            }) { IsBackground = true, Name = "pack-voice" };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            ready.Wait(5000);
            return voiceDisp;
        }
    }

    public static void PlayVoice(string filePath, double volume, object owner = null)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;
        var disp = EnsureVoiceHost();
        if (disp == null) return;
        double v = Math.Max(0, Math.Min(1, volume));
        disp.BeginInvoke(new Action(() =>
        {
            try
            {
                voicePlayer.Stop();
                voicePlayer.Close();
                voiceOwner = owner;
                voicePlayer.Volume = v;
                voicePlayer.Open(new Uri(filePath));
                voiceActive = true;
                MarkSelfAudio(0.8);
                voicePlayer.Play();
            }
            catch (Exception) { voiceOwner = null; voiceActive = false; }
        }));
    }

    public static void CancelVoice(object owner = null)
    {
        Dispatcher disp;
        lock (voiceGate) disp = voiceDisp;
        if (disp == null) return;
        disp.BeginInvoke(new Action(() =>
        {
            if (owner != null && !ReferenceEquals(voiceOwner, owner)) return;
            try { voicePlayer.Stop(); voicePlayer.Close(); } catch (Exception) { }
            voiceOwner = null;
            voiceActive = false;
            MarkSelfAudio(0.25);
        }));
    }
}
