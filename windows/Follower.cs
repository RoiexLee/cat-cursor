using System;
using System.Collections.Generic;
using System.Linq;
using static M;

struct P2 { public double x, y; public P2(double x, double y) { this.x = x; this.y = y; } }

/// One frame of mouse state. The live app reads it from Windows; the self-test feeds a script. y points up.
struct MouseSample
{
    public P2 p;
    public bool left, right, other;                     // currently held
    public int leftClicks, rightClicks, otherClicks;    // new presses since last frame
    public double scroll;
    public float? volume;                               // set when the volume just changed
    public bool busy, small, typed;
}

/// Decides what the cat does and where it stands. Position is the cat's feet.
sealed class Follower
{
    public readonly Animator anim = new Animator();
    public P2 pos = new P2(400, 400);
    public double size = 1;             // points per rig unit
    public bool allowSleep = true;
    public bool perch = false;
    public P2 perchPoint = new P2(600, -400);
    public bool musicCheer = true;
    public MusicState music = MusicState.Idle;
    public Plaything toy = Plaything.none;      // what it plays with when nothing happens
    public string packPropWanted;
    public double calm; double playFrom = 12, playFor = 15;   // calm: no mouse and no keyboard
    public double shrink = 1, idle, gap;
    public Act? cue;                    // set for the one frame where a move with a sound begins
    P2? last, trail, downAt;            // trail: dragged behind the pointer like a leash, so the cat faces where it is going
    double velocity, scrollIdle = 9, dirX, runX, runStart, clock, cooldown, nextStretch = 14;
    float wanted = -2.3f; bool dragging;
    readonly List<(double at, double speed)> reversals = new List<(double, double)>();
    public CharacterPack pack;
    int characterId;
    public int CharacterId
    {
        get => characterId;
        set
        {
            if (characterId == value) return;
            characterId = value; tapAt = null; anim.activeVoice = null;
            if (anim.act == Act.meow) anim.play(Act.idle);
        }
    }
    PackVoiceMode packVoice;
    public PackVoiceMode PackVoice
    {
        get => packVoice;
        set
        {
            if (Equals(packVoice, value)) return;
            packVoice = value; tapAt = null;
            if (value == null) anim.activeVoice = null;
        }
    }
    bool IsPack => packVoice != null && pack != null && characterId > 0;
    (P2 p, double t)? tapAt;

    public void step(double dt, MouseSample m)
    {
        clock += dt; cooldown -= dt; cue = null;
        anim.activePack = pack;
        anim.packPropWanted = packPropWanted;
        var from = last ?? m.p; last = m.p;
        double dx = m.p.x - from.x, moved = hypot(dx, m.p.y - from.y), wasIdle = idle;

        bool nearBody = hypot(m.p.x - pos.x, m.p.y - (pos.y + 45 * size)) < 78 * size;
        bool engage = !perch || nearBody;
        int leftClicks = engage ? m.leftClicks : 0;
        int rightClicks = engage ? m.rightClicks : 0;
        int otherClicks = engage ? m.otherClicks : 0;
        double scroll = engage ? m.scroll : 0;
        bool leftHeld = engage && m.left;
        bool rightHeld = engage && m.right;
        bool otherHeld = engage && m.other;
        bool busy = !perch && m.busy;
        bool small = !perch && m.small;
        bool typed = !perch && m.typed;

        bool activity = perch
            ? (nearBody && (moved > 1.2 || leftClicks + rightClicks + otherClicks > 0 || scroll != 0))
            : (moved > 0.5 || leftClicks + rightClicks + otherClicks > 0 || scroll != 0);
        if (activity) idle = 0; else idle += dt;
        if (idle < wasIdle) nextStretch = random(12, 17);
        if (idle == 0 || typed) { if (calm > 0) { playFrom = random(11, 14); playFor = random(14, 20); } calm = 0; } else calm += dt;
        shrink += ((small ? 0.62 : 1) - shrink) * (1 - Math.Exp(-12 * dt));
        double k = size * shrink; var act = anim.act;

        // Shake: several quick left-right reversals. Speed tells petting from shaking.
        if (engage && dx != 0)
        {
            if (dx * dirX < 0)
            {
                if (Math.Abs(runX) > 14 && clock - runStart < 0.6) reversals.Add((clock, Math.Abs(runX) / Math.Max(0.01, clock - runStart)));
                runX = 0; runStart = clock;
            }
            if (runX == 0) runStart = clock - dt;
            runX += dx; dirX = dx;
        }
        reversals.RemoveAll(r => clock - r.at > 1.3);
        Act? shake = null;
        if (engage && reversals.Count >= 5 && cooldown <= 0 && !leftHeld) { shake = reversals.Average(r => r.speed) > 1100 ? Act.fall : Act.purr; reversals.Clear(); cooldown = 3; }

        // Where to look and stand: paws just behind the pointer (or settled at the bottom screen edge when perched).
        P2 to = new P2(m.p.x - pos.x, m.p.y - pos.y); double dist = hypot(to.x, to.y);
        double ex, ey, err, speed = 0;
        if (perch)
        {
            ex = perchPoint.x - pos.x; ey = perchPoint.y - pos.y; err = hypot(ex, ey);
            if (err > 12 * k)
            {
                wanted = (float)Math.Atan2(ey / 0.62, ex);
                if (IsPack) wanted = wrapAngle(wanted - 0.42f * cos(wanted));
            }
            else if (act != Act.fall && act != Act.purr)
            {
                wanted = IsPack ? -PI / 2f : -2.25f;
            }
        }
        else
        {
            var tail = trail ?? m.p; double px = m.p.x - tail.x, py = m.p.y - tail.y, leash = hypot(px, py), reachLeash = 12 * k;
            trail = tail;
            if (leash > reachLeash)
            {
                trail = new P2(m.p.x - px / leash * reachLeash, m.p.y - py / leash * reachLeash);
                wanted = (float)Math.Atan2(py / 0.62, px);
                if (IsPack) wanted = wrapAngle(wanted - 0.42f * cos(wanted));
            }
            // Settle facing the viewer, so the body never hides what the pointer is on for long.
            else if (idle > 0.35 && !leftHeld && act != Act.fall && act != Act.purr)
                wanted = IsPack ? (cos(wanted) <= 0 ? -1.9f : -1.24f) : (cos(wanted) <= 0 ? -2.35f : -0.8f);
            ex = ey = err = 0;
        }
        if (IsPack && ((act == Act.meow && !anim.finished) || (act == Act.play && anim.musicCheering))) wanted = -PI / 2f;
        bool locked = (act == Act.fall || act == Act.purr) && !anim.finished;
        if (!locked)
        {
            float turn = wrapAngle(wanted - anim.heading);
            // Turn around through the front, so the face stays in view.
            if (abs(turn) > 2.2f && sin(wanted) < 0.4f && sin(anim.heading + turn / 2) > 0.1f) turn -= turn > 0 ? 2 * PI : -2 * PI;
            float maxTurn = (float)dt * 15, now = clamp(turn * (float)(1 - Math.Exp(-18 * dt)), -maxTurn, maxTurn);
            anim.heading = wrapAngle(anim.heading + now);
            anim.turnRate += (now / (float)dt - anim.turnRate) * (float)(1 - Math.Exp(-20 * dt));
        }
        else anim.turnRate = 0;
        if (!perch)
        {
            var g = Rig.ProjectGround(cos(anim.heading) * 33, sin(anim.heading) * 33);
            ex = m.p.x - g.x * k - pos.x; ey = m.p.y - (g.y * k - 1) - pos.y; err = hypot(ex, ey);
        }
        gap = perch ? err : dist;
        // Busy spinning or purring: stay put, but glide along if the pointer leaves.
        double pullIn = locked ? Math.Max(0, 1 - 90 / Math.Max(err, 1)) : 1;
        if (pullIn > 0)
        {
            double f = (1 - Math.Exp(-(leftHeld ? 22.0 : (perch ? 7.5 : 11.0)) * dt)) * pullIn;
            pos.x += ex * f; pos.y += ey * f; speed = err * f / dt;
        }
        double unit = speed / k;        // rig units per second
        double push = (unit - velocity) * (1 - Math.Exp(-9 * dt)); velocity += push;
        anim.push = clamp((float)(push / dt) / 2200, -1, 1);

        bool wantMusic = musicCheer && music.Active && (perch || (idle > 1.5 && !typed));
        anim.musicEnergy = music.Energy;
        anim.beatPulse = music.BeatPulse;
        anim.beatSpeed = music.BeatSpeed;

        // Pick the move, most urgent first.
        anim.held = leftHeld || rightHeld || otherHeld;
        if (leftClicks > 0) downAt = m.p;
        if (!leftHeld) { downAt = null; dragging = false; } else if (downAt is P2 d && hypot(m.p.x - d.x, m.p.y - d.y) > 6) dragging = true;
        if (dragging || rightClicks > 0 || otherClicks > 0 || scroll != 0 || typed) tapAt = null;
        scrollIdle = scroll != 0 ? 0 : scrollIdle + dt;
        bool moving = unit > 26 || err > 9 * k;
        void StopMusicCheer() { if (anim.musicCheering) anim.musicCheering = false; }
        void Hit(Act a) { StopMusicCheer(); anim.play(a, true); cue = a; }
        if (shake is Act s)
        {
            if (s == Act.fall) { anim.heading = cos(anim.heading) <= 0 ? -2.75f : -0.4f; wanted = anim.heading; }
            Hit(s);
        }
        else if (leftClicks > 0)
        {
            Act action = Act.leftPaw;
            if (IsPack)
            {
                double dblSecs = System.Windows.Forms.SystemInformation.DoubleClickTime / 1000.0;
                if (tapAt.HasValue && clock - tapAt.Value.t <= dblSecs && hypot(tapAt.Value.p.x - m.p.x, tapAt.Value.p.y - m.p.y) <= 5) action = Act.meow;
                if (leftClicks > 1) action = Act.meow;
                if (action == Act.meow) anim.activeVoice = packVoice.Pick(characterId, pack);
                tapAt = action == Act.meow ? ((P2, double)?)null : (m.p, clock);
            }
            else tapAt = null;
            Hit(action);
        }
        else if (rightClicks > 0) Hit(Act.rightPaw);
        else if (otherClicks > 0) Hit(Act.bothPaws);
        else if (dragging && !perch) { StopMusicCheer(); anim.play(Act.drag); }
        else if (!IsPack && m.volume is float v)
        {
            anim.loudness = v; bool again = act == Act.meow; Hit(Act.meow);
            if (again) anim.step(0.13f);        // already talking: skip the pop-in
        }
        else if (anim.Duration != null && !anim.finished && !(moving && (act == Act.stretch || act == Act.wake) && gap > 70 * k)) { }
        else if (scrollIdle < 0.32 && (Math.Abs(scroll) > 0 || act == Act.roll)) { StopMusicCheer(); if (act != Act.roll) cue = Act.roll; anim.play(Act.roll); }
        else if (moving)
        {
            StopMusicCheer();
            if (act == Act.sleep && anim.t > 3 && gap < 90 * k) anim.play(Act.wake);
            else anim.play(unit > (act == Act.run ? 190 : 260) ? Act.run : Act.walk);
        }
        else if (busy) { StopMusicCheer(); anim.play(Act.loading); }
        else if (act == Act.sleep && idle < 0.1) { StopMusicCheer(); anim.play(Act.wake); }
        else if (wantMusic)
        {
            if (!anim.musicCheering || anim.act != Act.play)
            {
                anim.musicCheering = true;
                anim.play(Act.play, true);
            }
        }
        else if (idle > (toy == Plaything.none ? 40 : 80) && allowSleep) { StopMusicCheer(); anim.play(Act.sleep); }
        else if (toy != Plaything.none && calm > playFrom)
        {
            bool wasMusic = anim.musicCheering;
            StopMusicCheer();
            anim.toys = toy;
            if (calm < playFrom + playFor) anim.play(Act.play, wasMusic); else { playFrom = calm + random(8, 14); playFor = random(14, 20); anim.play(Act.sit); }
        }
        else if (idle > 6) { StopMusicCheer(); if (idle > nextStretch) { nextStretch = idle + random(14, 24); anim.play(Act.stretch, true); } else anim.play(Act.sit); }
        else { StopMusicCheer(); anim.play(Act.idle); }

        anim.gait = anim.act == Act.run ? (float)Math.Min(3.4, Math.Max(2, unit / 120)) : (float)Math.Min(2.6, Math.Max(1.1, unit / 55));
        if (scroll != 0) anim.rollSpeed = clamp((float)Math.Abs(scroll) * 1.1f + 4, 4, 16) * (scroll > 0 ? -1 : 1);
        anim.step((float)dt);
    }
    public void jump(P2 p) { pos = p; last = p; trail = null; tapAt = null; }
}
