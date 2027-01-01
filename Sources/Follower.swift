import AppKit

/// One frame of mouse state. The live app reads it from the system; the self-test feeds a script.
struct MouseSample {
    var p = CGPoint.zero
    var left = false, right = false, other = false        // currently held
    var leftClicks = 0, rightClicks = 0, otherClicks = 0  // new presses since last frame
    var scroll: CGFloat = 0
    var volume: Float? = nil                              // set when the volume just changed
    var busy = false, small = false, typed = false
}

/// Decides what the cat does and where it stands. Position is the cat's feet, in screen points.
final class Follower {
    let anim = Animator()
    var pos = CGPoint(x: 400, y: 400)
    var size: CGFloat = 1                 // points per rig unit
    var allowSleep = true
    var perch = false
    var perchPoint = CGPoint(x: 600, y: 80)
    var musicCheer = true
    var music = MusicState.idle
    var toy = Plaything.none              // what it plays with when nothing happens
    var packPropWanted: String? = nil
    private(set) var shrink: CGFloat = 1
    private(set) var idle: Double = 0
    private(set) var gap: CGFloat = 0
    private(set) var cue: Act?            // set for the one frame where a move with a sound begins
    private var last: CGPoint?
    private var trail: CGPoint?           // dragged behind the pointer like a leash, so the cat faces where it is going
    private var velocity = 0.0
    private var wanted: Float = -2.3
    var pack: CharacterPack? {
        didSet {
            guard oldValue !== pack else { return }
            tapAt = nil
            anim.activeVoice = nil
            if anim.act == .meow { anim.play(.idle) }
        }
    }
    var characterID = 0 {
        didSet {
            guard oldValue != characterID else { return }
            tapAt = nil
            anim.activeVoice = nil
            if anim.act == .meow { anim.play(.idle) }
        }
    }
    var packVoice: PackVoiceMode? {
        didSet {
            if oldValue != packVoice { tapAt = nil }
            if packVoice == nil { anim.activeVoice = nil }
        }
    }
    private var isPack: Bool { pack != nil && packVoice != nil && characterID > 0 }
    private var tapAt: (p: CGPoint, t: Double)?
    private var downAt: CGPoint?, dragging = false, scrollIdle: Double = 9
    private var reversals: [(at: Double, speed: Double)] = [], dirX: CGFloat = 0, runX: CGFloat = 0, runStart: Double = 0
    private var clock: Double = 0, cooldown: Double = 0, nextStretch = 14.0
    private(set) var calm: Double = 0
    private var playFrom = 12.0, playFor = 15.0     // calm: no mouse and no keyboard

    func step(_ dt: Double, _ m: MouseSample) {
        clock += dt; cooldown -= dt; cue = nil
        anim.activePack = pack
        anim.packPropWanted = packPropWanted
        let from = last ?? m.p; last = m.p
        let dx = m.p.x - from.x, moved = hypot(dx, m.p.y - from.y)
        let wasIdle = idle

        let nearBody = hypot(m.p.x - pos.x, m.p.y - (pos.y + 45 * size)) < 78 * size
        let engage = !perch || nearBody
        let leftClicks = engage ? m.leftClicks : 0
        let rightClicks = engage ? m.rightClicks : 0
        let otherClicks = engage ? m.otherClicks : 0
        let scroll: CGFloat = engage ? m.scroll : 0
        let leftHeld = engage && m.left
        let rightHeld = engage && m.right
        let otherHeld = engage && m.other
        let busy = !perch && m.busy
        let small = !perch && m.small
        let typed = !perch && m.typed

        let activity = perch
            ? (nearBody && (moved > 1.2 || leftClicks + rightClicks + otherClicks > 0 || scroll != 0))
            : (moved > 0.5 || leftClicks + rightClicks + otherClicks > 0 || scroll != 0)
        if activity { idle = 0 } else { idle += dt }
        if idle < wasIdle { nextStretch = .random(in: 12...17) }
        if idle == 0 || typed { if calm > 0 { playFrom = .random(in: 11...14); playFor = .random(in: 14...20) }; calm = 0 } else { calm += dt }
        shrink += ((small ? 0.62 : 1) - shrink) * CGFloat(1 - exp(-12 * dt))
        let k = size * shrink, act = anim.act

        // Shake: several quick left-right reversals. Speed tells petting from shaking.
        if engage, dx != 0 {
            if dx * dirX < 0 {
                if abs(runX) > 14, clock - runStart < 0.6 { reversals.append((clock, Double(abs(runX)) / max(0.01, clock - runStart))) }
                runX = 0; runStart = clock
            }
            if runX == 0 { runStart = clock - dt }
            runX += dx; dirX = dx
        }
        reversals.removeAll { clock - $0.at > 1.3 }
        var shake: Act?
        if engage, reversals.count >= 5, cooldown <= 0, !leftHeld {
            let v = reversals.map(\.speed).reduce(0, +) / Double(reversals.count)
            shake = v > 1100 ? .fall : .purr
            reversals.removeAll(); cooldown = 3
        }

        // Where to look and stand: paws just behind the pointer (or settled at the bottom edge when perched).
        let reach: Float = 33
        func paw(_ h: Float) -> CGPoint { let g = projectGround(cos(h) * reach, sin(h) * reach); return CGPoint(x: CGFloat(g.x) * k, y: CGFloat(g.y) * k - 1) }
        let to = CGPoint(x: m.p.x - pos.x, y: m.p.y - pos.y), dist = hypot(to.x, to.y)
        var ex: CGFloat = 0, ey: CGFloat = 0, err: CGFloat = 0
        if perch {
            ex = perchPoint.x - pos.x; ey = perchPoint.y - pos.y; err = hypot(ex, ey)
            if err > 12 * k {
                wanted = atan2(Float(ey) / 0.62, Float(ex))
                if isPack { wanted = wrapAngle(wanted - 0.42 * cos(wanted)) }
            } else if act != .fall, act != .purr {
                wanted = isPack ? -.pi / 2 : -2.25
            }
        } else {
            let tail = trail ?? m.p, pull = CGPoint(x: m.p.x - tail.x, y: m.p.y - tail.y), leash = hypot(pull.x, pull.y), reachLeash = 12 * k
            trail = tail
            if leash > reachLeash {
                trail = CGPoint(x: m.p.x - pull.x / leash * reachLeash, y: m.p.y - pull.y / leash * reachLeash)
                wanted = atan2(Float(pull.y) / 0.62, Float(pull.x))
                // Bias lateral travel toward a three-quarter view for 3D pack characters.
                if isPack { wanted = wrapAngle(wanted - 0.42 * cos(wanted)) }
            }
            else if idle > 0.35, !leftHeld, act != .fall, act != .purr {
                // Settle facing the viewer, so the body never hides what the pointer is on for long.
                wanted = cos(wanted) <= 0 ? -2.35 : -0.8
                if isPack { wanted = cos(wanted) <= 0 ? -1.9 : -1.24 }
            }
        }
        if isPack && ((act == .meow && !anim.finished) || (act == .play && anim.musicCheering)) { wanted = -.pi / 2 }
        let locked = (act == .fall || act == .purr) && !anim.finished
        if !locked {
            var turn = wrapAngle(wanted - anim.heading)
            // Turn around through the front, so the face stays in view.
            if abs(turn) > 2.2, sin(wanted) < 0.4, sin(anim.heading + turn / 2) > 0.1 { turn -= turn > 0 ? 2 * .pi : -2 * .pi }
            let maxTurn = Float(dt) * 15, now = max(-maxTurn, min(maxTurn, turn * Float(1 - exp(-18 * dt))))
            anim.heading = wrapAngle(anim.heading + now)
            anim.turnRate += (now / Float(dt) - anim.turnRate) * Float(1 - exp(-20 * dt))
        } else { anim.turnRate = 0 }
        if !perch {
            let q = paw(anim.heading), goal = CGPoint(x: m.p.x - q.x, y: m.p.y - q.y)
            ex = goal.x - pos.x; ey = goal.y - pos.y; err = hypot(ex, ey)
        }
        gap = perch ? err : dist
        var speed: CGFloat = 0
        // Busy spinning or purring: stay put, but glide along if the pointer leaves.
        let pullIn = locked ? max(0, 1 - 90 / max(err, 1)) : 1
        if pullIn > 0 {
            let f = CGFloat(1 - exp(-(leftHeld ? 22.0 : (perch ? 7.5 : 11.0)) * dt)) * pullIn
            pos.x += ex * f; pos.y += ey * f
            speed = err * f / CGFloat(dt)
        }
        let unit = speed / k   // rig units per second
        let push = (Double(unit) - velocity) * (1 - exp(-9 * dt)); velocity += push
        anim.push = max(-1, min(1, Float(push / dt) / 2200))

        let wantMusic = musicCheer && music.active && (perch || (idle > 1.5 && !typed))
        anim.musicEnergy = music.energy
        anim.beatPulse = music.beatPulse
        anim.beatSpeed = music.beatSpeed

        // Pick the move, most urgent first.
        anim.held = leftHeld || rightHeld || otherHeld
        if leftClicks > 0 { downAt = m.p }
        if !leftHeld { downAt = nil; dragging = false } else if let d = downAt, hypot(m.p.x - d.x, m.p.y - d.y) > 6 { dragging = true }
        if dragging || rightClicks > 0 || otherClicks > 0 || scroll != 0 || typed { tapAt = nil }
        scrollIdle = scroll != 0 ? 0 : scrollIdle + dt
        let moving = unit > 26 || err > 9 * k
        func stopMusicCheer() { if anim.musicCheering { anim.musicCheering = false } }
        if let s = shake {
            stopMusicCheer()
            if s == .fall { anim.heading = cos(anim.heading) <= 0 ? -2.75 : -0.4; wanted = anim.heading }
            anim.play(s, restart: true); cue = s
        }
        else if leftClicks > 0 {
            stopMusicCheer()
            var action = Act.leftPaw
            if isPack, let pack {
                if let lastTap = tapAt, clock - lastTap.t <= NSEvent.doubleClickInterval,
                   hypot(lastTap.p.x - m.p.x, lastTap.p.y - m.p.y) <= 5 { action = .meow }
                if leftClicks > 1 { action = .meow }
                if action == .meow { anim.activeVoice = packVoice?.pick(for: characterID, in: pack) }
                tapAt = action == .meow ? nil : (m.p, clock)
            } else { tapAt = nil }
            anim.play(action, restart: true); cue = action
        }
        else if rightClicks > 0 { stopMusicCheer(); anim.play(.rightPaw, restart: true); cue = .rightPaw }
        else if otherClicks > 0 { stopMusicCheer(); anim.play(.bothPaws, restart: true); cue = .bothPaws }
        else if dragging && !perch { stopMusicCheer(); anim.play(.drag) }
        else if !isPack, let v = m.volume {
            stopMusicCheer()
            anim.loudness = v
            let again = act == .meow
            anim.play(.meow, restart: true); cue = .meow
            if again { anim.step(0.13) }          // already talking: skip the pop-in
        }
        else if anim.duration != nil, !anim.finished, !(moving && (act == .stretch || act == .wake) && gap > 70 * k) { }
        else if scrollIdle < 0.32, abs(scroll) > 0 || act == .roll { stopMusicCheer(); if act != .roll { cue = .roll }; anim.play(.roll) }
        else if moving {
            stopMusicCheer()
            if act == .sleep, anim.t > 3, gap < 90 * k { anim.play(.wake) }
            else { anim.play(unit > (act == .run ? 190 : 260) ? .run : .walk) }
        }
        else if busy { stopMusicCheer(); anim.play(.loading) }
        else if act == .sleep, idle < 0.1 { stopMusicCheer(); anim.play(.wake) }
        else if wantMusic {
            if !anim.musicCheering || anim.act != .play {
                anim.musicCheering = true
                anim.play(.play, restart: true)
            }
        }
        else if idle > (toy == .none ? 40 : 80), allowSleep { stopMusicCheer(); anim.play(.sleep) }
        else if toy != .none, calm > playFrom {
            let wasMusic = anim.musicCheering
            stopMusicCheer()
            anim.toys = toy
            if calm < playFrom + playFor { anim.play(.play, restart: wasMusic) } else { playFrom = calm + .random(in: 8...14); playFor = .random(in: 14...20); anim.play(.sit) }
        }
        else if idle > 6 { stopMusicCheer(); if idle > nextStretch { nextStretch = idle + .random(in: 14...24); anim.play(.stretch, restart: true) } else { anim.play(.sit) } }
        else { stopMusicCheer(); anim.play(.idle) }

        anim.gait = anim.act == .run ? Float(min(3.4, max(2, unit / 120))) : Float(min(2.6, max(1.1, unit / 55)))
        if scroll != 0 { anim.rollSpeed = max(4, min(16, Float(abs(scroll)) * 1.1 + 4)) * (scroll > 0 ? -1 : 1) }
        anim.step(Float(dt))
    }
    func jump(to p: CGPoint) { pos = p; last = p; tapAt = nil }
}
