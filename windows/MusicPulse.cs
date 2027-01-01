using System;
using System.Runtime.InteropServices;
using static M;

/// Real-time music activity and beat envelope passed from Overlay to Follower/Animator.
struct MusicState
{
    public bool Active;
    public float Energy;     // smoothed audio level 0..1
    public float BeatPulse;  // decaying pulse 0..1 triggered on beat onsets
    public float BeatSpeed;  // cheering swing angular speed in rad/s (~4.8..10.5)

    public static readonly MusicState Idle = new MusicState { Active = false, Energy = 0f, BeatPulse = 0f, BeatSpeed = 7.0f };
}

/// Pure, testable state machine that filters short notification pings and tracks beat onsets/tempo.
sealed class MusicTracker
{
    public const float ActivateSeconds = 1.6f;
    public const float ReleaseSeconds = 2.2f;
    public const float PeakThreshold = 0.015f;

    float onTimer, offTimer, fast, slow, sinceBeat = 1f, beatPulse, beatSpeed = 7.0f;
    bool active;

    public MusicState Current => new MusicState
    {
        Active = active,
        Energy = active ? clamp01(fast * 1.4f) : 0f,
        BeatPulse = active ? beatPulse : 0f,
        BeatSpeed = beatSpeed
    };

    public void Reset()
    {
        onTimer = offTimer = fast = slow = beatPulse = 0f;
        sinceBeat = 1f;
        beatSpeed = 7.0f;
        active = false;
    }

    public MusicState Step(float dt, float rawPeak, bool selfAudio)
    {
        dt = clamp(dt, 0.001f, 0.1f);
        float peak = rawPeak;
        if (selfAudio)
        {
            if (!active) peak = 0f;
            else
            {
                // Hold active state across our own double-click voice without letting voice peaks fake beats
                sinceBeat += dt;
                beatPulse *= (float)Math.Exp(-7.5f * dt);
                return Current;
            }
        }

        if (peak > PeakThreshold)
        {
            onTimer += dt;
            offTimer = 0f;
            if (!active && onTimer >= ActivateSeconds) active = true;
        }
        else
        {
            offTimer += dt;
            if (offTimer > 0.45f) onTimer = max(0f, onTimer - dt * 1.8f);
            if (active && offTimer >= ReleaseSeconds)
            {
                active = false;
                onTimer = 0f;
            }
        }

        // Fast vs slow envelope for lightweight beat onset detection (zero FFT dependencies)
        fast += (peak - fast) * (1f - (float)Math.Exp(-22f * dt));
        slow += (peak - slow) * (1f - (float)Math.Exp(-2.4f * dt));
        sinceBeat += dt;
        beatPulse *= (float)Math.Exp(-7.5f * dt);

        if (active)
        {
            float onset = fast - slow * 1.18f - 0.025f;
            if (onset > 0.018f && sinceBeat >= 0.24f)
            {
                beatPulse = clamp(0.48f + onset * 3.2f, 0.55f, 1.0f);
                if (sinceBeat <= 1.15f)
                {
                    // Half swing per beat => PI / beatInterval rad/s (120 BPM => ~6.28 rad/s)
                    float inst = clamp(PI / sinceBeat, 4.8f, 10.5f);
                    beatSpeed += (inst - beatSpeed) * 0.22f;
                }
                sinceBeat = 0f;
            }
            else if (sinceBeat > 2.5f)
            {
                beatSpeed += (7.0f - beatSpeed) * (1f - (float)Math.Exp(-1.2f * dt));
            }
        }
        else
        {
            beatPulse = 0f;
            beatSpeed += (7.0f - beatSpeed) * (1f - (float)Math.Exp(-2.0f * dt));
        }
        return Current;
    }
}

/// Zero-dependency Windows Core Audio output peak meter (IAudioMeterInformation) for music-reactive cheering.
sealed class SystemAudioMeter : IDisposable
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Enumerator { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IntPtr list);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice d);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }
    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMeter
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }

    IEnumerator enumerator;
    IMeter meter;
    double refreshIn;

    public float ReadPeak(double dt)
    {
        refreshIn -= dt;
        if (meter == null || refreshIn <= 0)
        {
            refreshIn = 2.0;
            Rebind();
        }
        if (meter == null) return 0f;
        try
        {
            if (meter.GetPeakValue(out float peak) == 0 && !float.IsNaN(peak) && !float.IsInfinity(peak))
                return clamp01(peak);
            ReleaseMeter();
        }
        catch (COMException) { ReleaseMeter(); }
        return 0f;
    }

    void Rebind()
    {
        ReleaseMeter();
        try
        {
            if (enumerator == null) enumerator = (IEnumerator)new Enumerator();
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out var dev) != 0 || dev == null) return;
            try
            {
                var iid = typeof(IMeter).GUID;
                if (dev.Activate(ref iid, 23, IntPtr.Zero, out var obj) == 0 && obj is IMeter m) meter = m;
            }
            finally { Marshal.ReleaseComObject(dev); }
        }
        catch (COMException)
        {
            ReleaseEnumerator();
        }
    }

    void ReleaseMeter()
    {
        if (meter != null) { try { Marshal.ReleaseComObject(meter); } catch (Exception) { } meter = null; }
    }

    void ReleaseEnumerator()
    {
        if (enumerator != null) { try { Marshal.ReleaseComObject(enumerator); } catch (Exception) { } enumerator = null; }
    }

    public void Dispose()
    {
        ReleaseMeter();
        ReleaseEnumerator();
    }
}
