import Foundation
import simd

struct PackFrame {
    let number: Int
    var palette: [simd_float3x4]
    var anchors: RigFrame
    var face: V2
    var view: SIMD4<Float>
    var lift: Float
}

/// Solves humanoid rig poses, leg IK, hair/ponytail ground clearance and skirt flaring.
/// One instance per view so cursor overlay, Studio preview and duet partners never share blend state.
final class PackMotion {
    static let scale: Float = 107
    private static let unit = simd_quatf(real: 1, imag: .zero)
    private var boundNumber: Int?
    private var rotations = [simd_quatf]()
    private var hairGain = [Float]()
    private var tail = [V3?]()
    private var skirt = [(joint: Int, axis: V3, hem: Int?)]()
    private var kneeling = false
    private var offset = V3.zero
    private var last: Float?
    private var spin: Float = 0

    private func rx(_ a: Float) -> simd_quatf { simd_quatf(angle: a, axis: V3(1, 0, 0)) }
    private func ry(_ a: Float) -> simd_quatf { simd_quatf(angle: a, axis: V3(0, 1, 0)) }
    private func rz(_ a: Float) -> simd_quatf { simd_quatf(angle: a, axis: V3(0, 0, 1)) }

    private func bind(_ rig: PackRig) {
        boundNumber = rig.number
        rotations = [simd_quatf](repeating: Self.unit, count: rig.joints.count)
        offset = .zero; last = nil; spin = 0
        hairGain = [Float](repeating: 0, count: rig.joints.count)
        tail = [V3?](repeating: nil, count: rig.joints.count)
        for i in rig.hair {
            let joint = rig.joints[i], parentGain = hairGain[joint.parent]
            hairGain[i] = parentGain == 0 ? 1 : 0.55 * parentGain
            if parentGain > 0 && joint.pivot.y < 0.38 && joint.pivot.z < -0.1 {
                var k = joint.parent
                while hairGain[rig.joints[k].parent] > 0 { k = rig.joints[k].parent }
                let end = rig.joints.first { $0.parent == i && $0.name.hasSuffix("_end") }
                var tip = end?.pivot ?? (joint.pivot * 2 - rig.joints[joint.parent].pivot)
                tip.y = max(0.09, tip.y - 0.025)
                tail[k] = tip
            }
        }
        skirt.removeAll(keepingCapacity: true)
        kneeling = false
        for (i, j) in rig.joints.enumerated() where j.name.contains("_skirt_") && j.name.hasSuffix("_01") {
            let axis = V3(-j.pivot.z, 0, j.pivot.x)
            let hem = rig.joints.firstIndex { $0.parent == i && $0.name.hasSuffix("_02") }
            if j.pivot.y < 0.2 && hem != nil { kneeling = true }
            skirt.append((i, simd_normalize(axis), hem))
        }
    }

    func frame(_ a: Animator, _ rig: PackRig, pack: CharacterPack, bones: Bool = false) -> PackFrame {
        if boundNumber != rig.number { bind(rig) }
        let duet = a.act == .meow && a.activeVoice?.paired == true ? a.activeVoice : nil
        let guest = duet?.partner == rig.number
        let talking = duet?.speaking(rig.number, at: a.t) ?? true
        let act: Act = talking ? a.act : .idle
        let t = a.t, time = a.time, run = act == .run
        let moving = run || act == .walk || act == .drag
        let step = frac(a.phase), beat = 2 * Float.pi * step
        let breath = sin(time * 2.55), sway = sin(time * 1.67)
        let surprise = act == .rightPaw || act == .fall
        let posing = act == .meow || act == .bothPaws
        let track: PackRig.Sample
        if moving { track = rig.sample(run ? "run" : "walk", step) }
        else if surprise { track = rig.sample("surprise", t / (act == .fall ? 0.67 : 0.42)) }
        else if posing { track = rig.sample("pose", frac(t)) }
        else { track = rig.sample(act == .idle ? "idle" : "joy", frac(time * 0.66)) }

        let tap = act == .leftPaw || act == .rightPaw || act == .bothPaws
        let pop = tap ? sin(Float.pi * clamp01(t / (act.duration ?? 0.42))) : 0
        let voice = a.activeVoice ?? pack.defaultTake
        let cheer = act == .meow ? voice.lift(t) : 0
        let stretch = act == .stretch ? sin(Float.pi * clamp01(t / 1.3)) : 0
        let dizzy = act == .fall ? smooth((t - 0.52) / 0.42) * smooth((2.55 - t) / 0.52) : 0
        let sitting: Float = act == .sleep || act == .sit ? 1 : act == .wake ? 1 - smooth(t / 0.65) : dizzy
        let sleeping = act == .sleep ? smooth(t * 1.7) : act == .wake ? 1 - smooth(t * 2) : 0
        let activeProp = act == .play ? pack.findProp(a.activePackProp) : nil
        let cheeringProp = activeProp?.kind == .cheer || (act == .play && a.musicCheering)
        let cheerBeat = a.musicCheering ? a.musicPhase : 7.2 * t
        let pulse: Float = a.musicCheering ? a.beatPulse : 0
        let skip = act == .play ? (cheeringProp ? abs(sin(cheerBeat)) * (1.08 + 0.35 * pulse) + 0.32 * pulse : abs(sin(5.5 * t))) : 0
        let jump = pop * (act == .rightPaw ? 0.08 : 0.125) + 0.07 * skip + 0.09 * cheer
        let bob = moving ? (track.height - 1) * 0.235 + (run ? 0.022 : 0) : breath * 0.005 - 0.007
        let root = V3(track.sway * 0.16 + (moving ? 0 : sway * 0.006), bob + jump - sitting * 0.164, 0)

        var target = [simd_quatf](repeating: Self.unit, count: rig.joints.count)
        let lean: Float = run ? 0.205 : act == .drag ? 0.16 : 0.02
        let bank = max(-0.18, min(0.18, a.turnRate * 0.013))
        let twist = moving ? 0.13 * sin(beat - 1.3) : 0.035 * sway
        target[1] = rx(lean + sleeping * 0.13 - stretch * 0.15) * ry(twist) * rz(bank)
        target[2] = rz(dizzy * 0.24 - 0.03 * sway + cheer * 0.16)
        let tilt: Float = act == .loading ? 0.24 * sin(t * 3) : act == .purr ? 0.16 * sin(t * 6) : cheeringProp ? 0.15 * sin(cheerBeat) : 0.038 * sway
        let pitch = -0.1 - lean * 0.68 + 0.33 * sleeping - 0.085 * cheer + 0.10 * track.nod
        target[37] = rx(pitch + (moving ? 0.034 * sin(2 * beat) : 0.02 * breath)) *
            ry(track.turn * 0.28 - twist * 0.68 + 0.055 * sin(time * 1.2) - (moving ? 0.18 * cos(a.heading) : 0)) *
            rz(tilt + 0.19 * sleeping - 0.15 * pop)

        let flick: Float = moving ? 0.085 * sin(beat * 2 - 0.8) : 0.028 * breath
        for i in rig.hair {
            let side: Float = rig.joints[i].pivot.x < 0 ? -1 : 1
            let gain = hairGain[i]
            let swing = gain * (flick - a.wind * 0.09)
            target[i] = rx(swing) * rz(gain * (0.34 * bank + side * (0.09 * pop + flick * 0.4)))
        }

        var forwardBend: Float = 0
        for left in [true, false] {
            let side: Float = left ? -1 : 1, shoulder = left ? 3 : 20, hip = left ? PackRig.leftHip : PackRig.rightHip
            let stride = (left ? track.leftZ : track.rightZ) + 0.1
            let footY = (left ? track.leftY : track.rightY) + track.height
            let arm = left ? track.leftArm : track.rightArm
            var drop = 1.16 + 0.036 * breath, swing: Float = 0.02, bend: Float = 0.17
            var curl: Float = 0.28
            if moving {
                swing = -stride * (run ? 1.7 : 1.14) - (arm - 0.33) * 0.5
                bend = run ? 0.93 : 0.27
                drop = run ? 1.21 : 1.13
                curl = run ? 1.05 : 0.52
            }
            switch act {
            case .leftPaw, .rightPaw, .bothPaws:
                let up = act == .bothPaws || (act == .leftPaw) == left
                drop -= (up ? 1.42 : 0.82) * pop
                bend += (surprise ? 0.43 - 0.38 * arm : 0.06) * pop
                curl *= 1 - pop
            case .drag:
                drop = 1.36; swing = 1.14 + 0.05 * cos(beat * 2); bend = 0.28; curl = 0.92
            case .meow:
                drop -= (1.45 - 0.45 * arm) * cheer; swing = 0.12 * cheer; bend = 0.09; curl = 0.04
            case .roll, .fall, .purr:
                drop = 0.18 + 0.22 * sin(t * 6) + dizzy; bend = 0.25
            case .stretch:
                drop -= 1.49 * stretch; swing = 0.06 * stretch
            case .sit, .sleep, .wake:
                swing = 0.63 * sitting; bend = 0.25
            case .loading:
                if left { drop = 1.28; swing = 0.33; bend = 1.63; curl = 0.69 }
            case .play:
                if cheeringProp {
                    let wave = sin(cheerBeat)
                    drop = 0.22 + side * (0.34 + 0.08 * pulse) * wave
                    swing = 0.72 + 0.18 * cos(cheerBeat) + 0.12 * pulse
                    bend = 0.52
                    curl = 0.95
                } else {
                    drop = 0.46 + side * 0.81 * sin(5.5 * t); swing = 0.53; bend = 0.46
                }
            default: break
            }
            target[shoulder] = rx(-swing) * rz(-side * drop)
            target[shoulder + 1] = ry(-side * bend)
            target[shoulder + 2] = rz(side * (0.12 + 0.3 * pop))
            for finger in (shoulder + 5)...(shoulder + 12) { target[finger] = rz(-side * curl) }

            let forward = moving ? stride * (run ? 0.19 : 0.18) : 0
            let rise = moving ? max(0, footY - 0.009) * 0.218 : 0
            let u = rig.joints[hip + 1].pivot - rig.joints[hip].pivot
            let l = rig.joints[hip + 2].pivot - rig.joints[hip + 1].pivot
            let upper = hypot(u.y, u.z), lower = hypot(l.y, l.z)
            let down = -(u.y + l.y) + bob - rise
            let d = min(upper + lower, max(abs(upper - lower), 0.0001, hypot(forward, down)))
            func angle(_ l: Float, _ r: Float) -> Float {
                acos(max(-1, min(1, (l * l + d * d - r * r) / (2 * l * d))))
            }
            let flex = angle(upper, lower), bindThigh = atan2(u.z, -u.y)
            let thigh = atan2(forward, down) + flex - bindThigh
            let knee = flex + angle(lower, upper) + atan2(l.z, -l.y) - bindThigh
            let kick = pop * (left ? 0.13 : 0.66) + skip * (left ? 0.55 : 0.25)
            let leg = mix(thigh + kick, kneeling ? 0.95 : 1.64, sitting)
            let shin = mix(knee + kick * 1.65, kneeling ? 1.88 : 0.39, sitting)
            forwardBend = max(forwardBend, thigh + kick - 0.28)
            target[hip] = rz(side * (0.035 + 0.085 * sitting)) * rx(-leg)
            target[hip + 1] = rx(shin)
            target[hip + 2] = rx(leg - shin - sitting * (kneeling ? 0.15 : 0.65) + rise * 4)
        }

        for (i, axis, hem) in skirt {
            let front = max(0, -axis.x)
            let stride = min(0.95, forwardBend) * (1 - sitting)
            let flare: Float
            if kneeling, let hem {
                flare = sitting * (0.66 + 0.66 * front) + stride * (0.3 + front)
                target[hem] = simd_quatf(angle: -sitting * (0.25 + 0.85 * front), axis: axis)
            } else {
                let lowWaist = smooth((0.27 - rig.joints[i].pivot.y) / 0.08)
                flare = sitting * (0.85 + 0.41 * lowWaist) + front * (0.32 * stride + 0.17 * sitting)
            }
            target[i] = simd_quatf(angle: flare, axis: axis)
        }

        let delta = last.map { time - $0 } ?? 1
        let dt = delta < 0 ? 1 : delta
        let blend = 1 - exp(-dt * (tap ? 44 : sitting > 0 ? 12 : moving ? 32 : 21))
        offset += (root - offset) * blend
        let roll = act == .roll ? a.rollAngle : a.spin
        if act == .roll || a.spin != 0 { spin = roll }
        else { spin = wrapAngle(spin) * exp(-dt * 15) }
        last = time
        for i in rotations.indices { rotations[i] = simd_slerp(rotations[i], target[i], blend) }

        var translation = offset
        for hip in [PackRig.rightHip, PackRig.leftHip] {
            let h = rig.joints[hip].pivot, k = rig.joints[hip + 1].pivot, foot = rig.joints[hip + 2].pivot
            let ankle = h + rotations[hip].act(k - h + rotations[hip + 1].act(foot - k))
            translation.y = max(translation.y, foot.y - ankle.y)
        }

        var skin = [simd_float4x4](), palette = [simd_float3x4]()
        skin.reserveCapacity(rig.joints.count); palette.reserveCapacity(rig.joints.count)
        for (i, j) in rig.joints.enumerated() {
            var r = rotations[i]
            if let tip = tail[i] {
                let parent = skin[j.parent]
                let v = r.act(tip - j.pivot), up = parent.transpose.columns.1
                let h = (parent * SIMD4(j.pivot, 1)).y + v.x * up.x
                let ca = v.y * up.y + v.z * up.z, cb = v.y * up.z - v.z * up.y
                if h + ca < 0.02 {
                    let ang = acos(max(-1, min(1, (h - 0.02) / max(0.0001, hypot(ca, cb))))) - atan2(cb, -ca)
                    r = rx(min(0.9, max(0, ang)) * smooth((0.02 - h - ca) / 0.025)) * r
                }
            }
            var m = simd_float4x4(r)
            m.columns.3 = SIMD4(j.pivot - r.act(j.pivot) + (j.parent < 0 ? translation : .zero), 1)
            if j.parent >= 0 { m = skin[j.parent] * m }
            skin.append(m)
            let rows = m.transpose.columns
            palette.append(simd_float3x4(rows.0, rows.1, rows.2))
        }

        let yaw: Float
        if let duet {
            let handoff = smooth((t - duet.leadEnd + 0.09) / 0.28)
            yaw = guest ? mix(-0.53, -0.21, handoff) : mix(0.21, 0.53, handoff)
        } else { yaw = a.heading + .pi / 2 + spin }
        let view = SIMD4<Float>(cos(yaw), sin(yaw), cos(0.18), sin(0.18))
        func project(_ i: Int, _ local: V3 = .zero) -> V2 {
            let p = skin[i] * SIMD4(rig.joints[i].pivot + local, 1)
            let depth = p.x * view.y + p.z * view.x
            return originU + V2(p.z * view.y - p.x * view.x, p.y * view.z - depth * view.w) * Self.scale
        }
        var f = RigFrame()
        f.head = project(37, V3(0, 0.21, 0)); f.earTop = project(37, V3(0, 0.46, 0))
        f.paw = originU + projectGround(33 * cos(a.heading), 33 * sin(a.heading))
        if bones {
            f.bones = [[0, 1, 2, 37], [2, 3, 4, 5, 9], [2, 20, 21, 22, 26], [0, 38, 39, 40, 41], [0, 42, 43, 44, 45]].map { $0.map { project($0) } }
            f.bones.append([project(37), f.head, f.earTop])
        }
        var face = V2(0, 5)
        switch act {
        case .leftPaw: face = V2(23, 7)
        case .rightPaw: face = V2(27, 3)
        case .bothPaws: face = V2(29, 7)
        case .meow: face = V2(29, voice.tile(t))
        case .purr, .stretch: face = V2(7, 6)
        case .fall: face = V2(19, 11)
        case .loading: face = V2(8, 15)
        case .drag: face = V2(1, 9)
        case .sleep, .wake: face = sleeping > 0.23 ? V2(4, 12) : V2(0, 6)
        case .run: face = V2(0, 6)
        case .play: face = V2(29, 6)
        case .roll: face = V2(7, 7)
        default: break
        }
        if face.x == 0 && a.pose.eyeOpen < 0.48 { face.x = 4 }
        return PackFrame(number: rig.number, palette: palette, anchors: f, face: face, view: view, lift: max(0, translation.y))
    }
}
