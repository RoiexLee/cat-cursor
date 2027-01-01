import CoreAudio
import Foundation

/// Real-time music activity and beat envelope passed from Overlay to Follower/Animator.
struct MusicState: Equatable {
    var active = false
    var energy: Float = 0      // smoothed audio level 0..1
    var beatPulse: Float = 0   // decaying pulse 0..1 triggered on beat onsets
    var beatSpeed: Float = 7.0 // cheering swing angular speed in rad/s (~4.8..10.5)

    static let idle = MusicState()
}

/// Pure, testable state machine that filters short pings and tracks sustained music playback & tempo.
final class MusicTracker {
    static let activateSeconds: Float = 1.6
    static let releaseSeconds: Float = 2.2
    static let peakThreshold: Float = 0.015

    private var onTimer: Float = 0
    private var offTimer: Float = 0
    private var fast: Float = 0
    private var slow: Float = 0
    private var sinceBeat: Float = 1
    private var synthClock: Float = 0
    private var beatPulse: Float = 0
    private var beatSpeed: Float = 7.0
    private var active = false

    var current: MusicState {
        MusicState(active: active,
                   energy: active ? clamp01(fast * 1.4) : 0,
                   beatPulse: active ? beatPulse : 0,
                   beatSpeed: beatSpeed)
    }

    func reset() {
        onTimer = 0; offTimer = 0; fast = 0; slow = 0
        sinceBeat = 1; synthClock = 0; beatPulse = 0; beatSpeed = 7.0; active = false
    }

    @discardableResult
    func step(dt rawDt: Float, peak rawPeak: Float, selfAudio: Bool) -> MusicState {
        let dt = min(max(rawDt, 0.001), 0.1)
        var peak = rawPeak
        if selfAudio {
            if !active { peak = 0 }
            else {
                sinceBeat += dt
                beatPulse *= exp(-7.5 * dt)
                return current
            }
        }

        if peak > Self.peakThreshold {
            onTimer += dt
            offTimer = 0
            if !active && onTimer >= Self.activateSeconds { active = true }
        } else {
            offTimer += dt
            if offTimer > 0.45 { onTimer = max(0, onTimer - dt * 1.8) }
            if active && offTimer >= Self.releaseSeconds {
                active = false
                onTimer = 0
            }
        }

        fast += (peak - fast) * (1 - exp(-22 * dt))
        slow += (peak - slow) * (1 - exp(-2.4 * dt))
        sinceBeat += dt
        beatPulse *= exp(-7.5 * dt)

        if active {
            let onset = fast - slow * 1.18 - 0.025
            if onset > 0.018 && sinceBeat >= 0.24 {
                beatPulse = min(1, max(0.55, 0.48 + onset * 3.2))
                if sinceBeat <= 1.15 {
                    let inst = min(10.5, max(4.8, Float.pi / sinceBeat))
                    beatSpeed += (inst - beatSpeed) * 0.22
                }
                sinceBeat = 0
            } else if sinceBeat > 2.5 {
                beatSpeed += (7.0 - beatSpeed) * (1 - exp(-1.2 * dt))
            }
        } else {
            beatPulse = 0
            beatSpeed += (7.0 - beatSpeed) * (1 - exp(-2.0 * dt))
        }
        return current
    }

    /// Used on macOS where public CoreAudio reports binary output-running state without audio capture permissions.
    @discardableResult
    func stepRunning(dt rawDt: Float, running: Bool, selfAudio: Bool) -> MusicState {
        let dt = min(max(rawDt, 0.001), 0.1)
        if running && !selfAudio {
            synthClock += dt
            // Gentle 125 BPM (0.48s) synthetic envelope so cheering still pulses with crisp rhythm
            let beatPhase = synthClock.truncatingRemainder(dividingBy: 0.48)
            let synthPeak: Float = beatPhase < 0.09 ? 0.62 : 0.28
            return step(dt: dt, peak: synthPeak, selfAudio: false)
        }
        synthClock = 0
        return step(dt: dt, peak: running ? 0.3 : 0, selfAudio: selfAudio)
    }
}

/// Zero-permission macOS CoreAudio probe using public kAudioDevicePropertyDeviceIsRunningSomewhere.
enum SystemAudioProbe {
    static func isOutputRunning() -> Bool {
        var dev = AudioDeviceID(0)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size, &dev) == noErr,
              dev != kAudioObjectUnknown else { return false }

        // Treat muted default output as silent so the character doesn't cheer silently.
        if let vol = SystemVolume.read(), vol <= 0.001 { return false }

        var running: UInt32 = 0
        size = UInt32(MemoryLayout<UInt32>.size)
        addr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectGetPropertyData(dev, &addr, 0, nil, &size, &running) == noErr else { return false }
        return running != 0
    }
}
