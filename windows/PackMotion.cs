using System;
using System.Collections.Generic;
using static M;

sealed class PackFrame
{
    public int Number;
    public SkinMat[] Palette;
    public RigFrame Anchors;
    public V2 Face;
    public V4 View;
    public float Lift;
}

/// Solves humanoid rig poses, leg IK, hair/ponytail ground clearance and skirt flaring.
/// One instance per view so cursor overlay, Studio preview and duet partners never share blend state.
sealed class PackMotion
{
    public const float Scale = 107f;
    static readonly V3 Origin = new V3(Rig.OriginX, Rig.OriginY, 0);

    int boundNumber = -1;
    Quat[] rotations = Array.Empty<Quat>();
    float[] hairGain = Array.Empty<float>();
    V3?[] tail = Array.Empty<V3?>();
    readonly List<(int joint, V3 axis, int? hem)> skirt = new List<(int, V3, int?)>();
    bool kneeling;
    V3 offset = V3.Zero;
    float? lastTime;
    float spin;

    static Quat Rx(float a) => Quat.AxisAngle(a, new V3(1, 0, 0));
    static Quat Ry(float a) => Quat.AxisAngle(a, new V3(0, 1, 0));
    static Quat Rz(float a) => Quat.AxisAngle(a, new V3(0, 0, 1));

    void Bind(PackRig rig)
    {
        boundNumber = rig.Number;
        int n = rig.Joints.Length;
        rotations = new Quat[n];
        for (int i = 0; i < n; i++) rotations[i] = Quat.Identity;
        offset = V3.Zero; lastTime = null; spin = 0;

        hairGain = new float[n];
        tail = new V3?[n];
        foreach (int i in rig.Hair)
        {
            var joint = rig.Joints[i];
            float parentGain = hairGain[joint.Parent];
            hairGain[i] = parentGain == 0 ? 1f : 0.55f * parentGain;
            if (parentGain > 0 && joint.Pivot.y < 0.38f && joint.Pivot.z < -0.1f)
            {
                int k = joint.Parent;
                while (hairGain[rig.Joints[k].Parent] > 0) k = rig.Joints[k].Parent;
                V3? endPivot = null;
                for (int e = 0; e < n; e++)
                    if (rig.Joints[e].Parent == i && rig.Joints[e].Name.EndsWith("_end", StringComparison.Ordinal)) { endPivot = rig.Joints[e].Pivot; break; }
                V3 tip = endPivot ?? (joint.Pivot * 2f - rig.Joints[joint.Parent].Pivot);
                tip.y = max(0.09f, tip.y - 0.025f);
                tail[k] = tip;
            }
        }

        skirt.Clear();
        kneeling = false;
        for (int i = 0; i < n; i++)
        {
            var j = rig.Joints[i];
            if (!j.Name.Contains("_skirt_") || !j.Name.EndsWith("_01", StringComparison.Ordinal)) continue;
            var axis = new V3(-j.Pivot.z, 0, j.Pivot.x).Unit;
            int? hem = null;
            for (int e = 0; e < n; e++)
                if (rig.Joints[e].Parent == i && rig.Joints[e].Name.EndsWith("_02", StringComparison.Ordinal)) { hem = e; break; }
            if (j.Pivot.y < 0.2f && hem.HasValue) kneeling = true;
            skirt.Add((i, axis, hem));
        }
    }

    public PackFrame Frame(Animator a, PackRig rig, CharacterPack pack, bool bones = false)
    {
        if (boundNumber != rig.Number) Bind(rig);
        var duet = a.act == Act.meow && a.activeVoice != null && a.activeVoice.Paired ? a.activeVoice : null;
        bool guest = duet != null && duet.Partner == rig.Number;
        bool talking = duet == null || duet.Speaking(rig.Number, a.t);
        Act act = talking ? a.act : Act.idle;

        float t = a.t, time = a.time;
        bool run = act == Act.run;
        bool moving = run || act == Act.walk || act == Act.drag;
        float step = frac(a.phase), beat = 2f * PI * step;
        float breath = sin(time * 2.55f), sway = sin(time * 1.67f);
        bool surprise = act == Act.rightPaw || act == Act.fall;
        bool posing = act == Act.meow || act == Act.bothPaws;

        PackRig.Sample track;
        if (moving) track = rig.SampleTrack(run ? "run" : "walk", step);
        else if (surprise) track = rig.SampleTrack("surprise", t / (act == Act.fall ? 0.67f : 0.42f));
        else if (posing) track = rig.SampleTrack("pose", frac(t));
        else track = rig.SampleTrack(act == Act.idle ? "idle" : "joy", frac(time * 0.66f));

        bool tap = act == Act.leftPaw || act == Act.rightPaw || act == Act.bothPaws;
        float pop = tap ? sin(PI * clamp01(t / (act.Duration() ?? 0.42f))) : 0f;
        var voice = a.activeVoice ?? pack?.DefaultTake;
        float cheer = act == Act.meow && voice != null ? voice.Lift(t) : 0f;
        float stretch = act == Act.stretch ? sin(PI * clamp01(t / 1.3f)) : 0f;
        float dizzy = act == Act.fall ? smooth((t - 0.52f) / 0.42f) * smooth((2.55f - t) / 0.52f) : 0f;
        float sitting = act == Act.sleep || act == Act.sit ? 1f : act == Act.wake ? 1f - smooth(t / 0.65f) : dizzy;
        float sleeping = act == Act.sleep ? smooth(t * 1.7f) : act == Act.wake ? 1f - smooth(t * 2f) : 0f;
        var activeProp = act == Act.play ? pack?.FindProp(a.activePackProp) : null;
        bool cheeringProp = (activeProp != null && activeProp.Kind == PackPropKind.cheer) || (act == Act.play && a.musicCheering);
        float cheerBeat = a.musicCheering ? a.musicPhase : 7.2f * t;
        float pulse = a.musicCheering ? a.beatPulse : 0f;
        float skip = act == Act.play ? (cheeringProp ? abs(sin(cheerBeat)) * (1.08f + 0.35f * pulse) + 0.32f * pulse : abs(sin(5.5f * t))) : 0f;
        float jump = pop * (act == Act.rightPaw ? 0.08f : 0.125f) + 0.07f * skip + 0.09f * cheer;
        float bob = moving ? (track.height - 1f) * 0.235f + (run ? 0.022f : 0f) : breath * 0.005f - 0.007f;
        var root = new V3(track.sway * 0.16f + (moving ? 0f : sway * 0.006f), bob + jump - sitting * 0.164f, 0f);

        int n = rig.Joints.Length;
        var target = new Quat[n];
        for (int i = 0; i < n; i++) target[i] = Quat.Identity;

        float lean = run ? 0.205f : act == Act.drag ? 0.16f : 0.02f;
        float bank = clamp(a.turnRate * 0.013f, -0.18f, 0.18f);
        float twist = moving ? 0.13f * sin(beat - 1.3f) : 0.035f * sway;
        target[1] = Rx(lean + sleeping * 0.13f - stretch * 0.15f) * Ry(twist) * Rz(bank);
        target[2] = Rz(dizzy * 0.24f - 0.03f * sway + cheer * 0.16f);

        float tilt = act == Act.loading ? 0.24f * sin(t * 3f) : act == Act.purr ? 0.16f * sin(t * 6f) : cheeringProp ? 0.15f * sin(cheerBeat) : 0.038f * sway;
        float pitch = -0.1f - lean * 0.68f + 0.33f * sleeping - 0.085f * cheer + 0.10f * track.nod;
        target[37] = Rx(pitch + (moving ? 0.034f * sin(2f * beat) : 0.02f * breath))
            * Ry(track.turn * 0.28f - twist * 0.68f + 0.055f * sin(time * 1.2f) - (moving ? 0.18f * cos(a.heading) : 0f))
            * Rz(tilt + 0.19f * sleeping - 0.15f * pop);

        float flick = moving ? 0.085f * sin(beat * 2f - 0.8f) : 0.028f * breath;
        foreach (int i in rig.Hair)
        {
            float side = rig.Joints[i].Pivot.x < 0 ? -1f : 1f;
            float gain = hairGain[i];
            float swing = gain * (flick - a.wind * 0.09f);
            target[i] = Rx(swing) * Rz(gain * (0.34f * bank + side * (0.09f * pop + flick * 0.4f)));
        }

        float forwardBend = 0f;
        for (int sIdx = 0; sIdx < 2; sIdx++)
        {
            bool left = sIdx == 0;
            float side = left ? -1f : 1f;
            int shoulder = left ? 3 : 20, hip = left ? PackRig.LeftHip : PackRig.RightHip;
            float stride = (left ? track.leftZ : track.rightZ) + 0.1f;
            float footY = (left ? track.leftY : track.rightY) + track.height;
            float arm = left ? track.leftArm : track.rightArm;
            float drop = 1.16f + 0.036f * breath, swing = 0.02f, bend = 0.17f, curl = 0.28f;
            if (moving)
            {
                swing = -stride * (run ? 1.7f : 1.14f) - (arm - 0.33f) * 0.5f;
                bend = run ? 0.93f : 0.27f;
                drop = run ? 1.21f : 1.13f;
                curl = run ? 1.05f : 0.52f;
            }
            switch (act)
            {
                case Act.leftPaw: case Act.rightPaw: case Act.bothPaws:
                    bool up = act == Act.bothPaws || (act == Act.leftPaw) == left;
                    drop -= (up ? 1.42f : 0.82f) * pop;
                    bend += (surprise ? 0.43f - 0.38f * arm : 0.06f) * pop;
                    curl *= 1f - pop;
                    break;
                case Act.drag:
                    drop = 1.36f; swing = 1.14f + 0.05f * cos(beat * 2f); bend = 0.28f; curl = 0.92f;
                    break;
                case Act.meow:
                    drop -= (1.45f - 0.45f * arm) * cheer; swing = 0.12f * cheer; bend = 0.09f; curl = 0.04f;
                    break;
                case Act.roll: case Act.fall: case Act.purr:
                    drop = 0.18f + 0.22f * sin(t * 6f) + dizzy; bend = 0.25f;
                    break;
                case Act.stretch:
                    drop -= 1.49f * stretch; swing = 0.06f * stretch;
                    break;
                case Act.sit: case Act.sleep: case Act.wake:
                    swing = 0.63f * sitting; bend = 0.25f;
                    break;
                case Act.loading:
                    if (left) { drop = 1.28f; swing = 0.33f; bend = 1.63f; curl = 0.69f; }
                    break;
                case Act.play:
                    if (cheeringProp)
                    {
                        float wave = sin(cheerBeat);
                        drop = 0.22f + side * (0.34f + 0.08f * pulse) * wave;
                        swing = 0.72f + 0.18f * cos(cheerBeat) + 0.12f * pulse;
                        bend = 0.52f;
                        curl = 0.95f;
                    }
                    else
                    {
                        drop = 0.46f + side * 0.81f * sin(5.5f * t); swing = 0.53f; bend = 0.46f;
                    }
                    break;
            }
            target[shoulder] = Rx(-swing) * Rz(-side * drop);
            target[shoulder + 1] = Ry(-side * bend);
            target[shoulder + 2] = Rz(side * (0.12f + 0.3f * pop));
            for (int finger = shoulder + 5; finger <= shoulder + 12; finger++) target[finger] = Rz(-side * curl);

            // Two-link sagittal IK for leg
            float forward = moving ? stride * (run ? 0.19f : 0.18f) : 0f;
            float rise = moving ? max(0f, footY - 0.009f) * 0.218f : 0f;
            V3 u = rig.Joints[hip + 1].Pivot - rig.Joints[hip].Pivot;
            V3 l = rig.Joints[hip + 2].Pivot - rig.Joints[hip + 1].Pivot;
            float upper = hypot(u.y, u.z), lower = hypot(l.y, l.z);
            float down = -(u.y + l.y) + bob - rise;
            float d = min(upper + lower, max(max(abs(upper - lower), 0.0001f), hypot(forward, down)));
            float Angle(float lSide, float rSide) => (float)Math.Acos(clamp((lSide * lSide + d * d - rSide * rSide) / (2f * lSide * d), -1f, 1f));
            float flex = Angle(upper, lower), bindThigh = (float)Math.Atan2(u.z, -u.y);
            float thigh = (float)Math.Atan2(forward, down) + flex - bindThigh;
            float knee = flex + Angle(lower, upper) + (float)Math.Atan2(l.z, -l.y) - bindThigh;
            float kick = pop * (left ? 0.13f : 0.66f) + skip * (left ? 0.55f : 0.25f);
            float leg = mix(thigh + kick, kneeling ? 0.95f : 1.64f, sitting);
            float shin = mix(knee + kick * 1.65f, kneeling ? 1.88f : 0.39f, sitting);
            forwardBend = max(forwardBend, thigh + kick - 0.28f);
            target[hip] = Rz(side * (0.035f + 0.085f * sitting)) * Rx(-leg);
            target[hip + 1] = Rx(shin);
            target[hip + 2] = Rx(leg - shin - sitting * (kneeling ? 0.15f : 0.65f) + rise * 4f);
        }

        foreach (var (idx, axis, hem) in skirt)
        {
            float front = max(0f, -axis.x);
            float stride = min(0.95f, forwardBend) * (1f - sitting);
            float flare;
            if (kneeling && hem is int hemIdx)
            {
                flare = sitting * (0.66f + 0.66f * front) + stride * (0.3f + front);
                target[hemIdx] = Quat.AxisAngle(-sitting * (0.25f + 0.85f * front), axis);
            }
            else
            {
                float lowWaist = smooth((0.27f - rig.Joints[idx].Pivot.y) / 0.08f);
                flare = sitting * (0.85f + 0.41f * lowWaist) + front * (0.32f * stride + 0.17f * sitting);
            }
            target[idx] = Quat.AxisAngle(flare, axis);
        }

        float delta = lastTime is float lt ? time - lt : 1f;
        float dt = delta < 0 ? 1f : delta;
        float blend = 1f - (float)Math.Exp(-dt * (tap ? 44f : sitting > 0 ? 12f : moving ? 32f : 21f));
        offset = offset + (root - offset) * blend;
        float roll = act == Act.roll ? a.rollAngle : a.spin;
        if (act == Act.roll || a.spin != 0) spin = roll;
        else spin = wrapAngle(spin) * (float)Math.Exp(-dt * 15f);
        lastTime = time;
        for (int i = 0; i < n; i++) rotations[i] = Quat.Slerp(rotations[i], target[i], blend);

        V3 translation = offset;
        foreach (int hip in new[] { PackRig.RightHip, PackRig.LeftHip })
        {
            V3 h = rig.Joints[hip].Pivot, k = rig.Joints[hip + 1].Pivot, foot = rig.Joints[hip + 2].Pivot;
            V3 ankle = h + rotations[hip].Act(k - h + rotations[hip + 1].Act(foot - k));
            translation.y = max(translation.y, foot.y - ankle.y);
        }

        var palette = new SkinMat[n];
        for (int i = 0; i < n; i++)
        {
            var j = rig.Joints[i];
            Quat r = rotations[i];
            if (tail[i] is V3 tip)
            {
                var parent = palette[j.Parent];
                V3 v = r.Act(tip - j.Pivot);
                V3 up = new V3(parent.r1.x, parent.r1.y, parent.r1.z);
                float h = parent.Point(j.Pivot).y + v.x * up.x;
                float ca = v.y * up.y + v.z * up.z, cb = v.y * up.z - v.z * up.y;
                if (h + ca < 0.02f)
                {
                    float ang = (float)Math.Acos(clamp((h - 0.02f) / max(0.0001f, hypot(ca, cb)), -1f, 1f)) - (float)Math.Atan2(cb, -ca);
                    r = Rx(min(0.9f, max(0f, ang)) * smooth((0.02f - h - ca) / 0.025f)) * r;
                }
            }
            V3 localT = j.Pivot - r.Act(j.Pivot) + (j.Parent < 0 ? translation : V3.Zero);
            var m = SkinMat.FromQuat(r, localT);
            if (j.Parent >= 0) m = SkinMat.Mul(palette[j.Parent], m);
            palette[i] = m;
        }

        float yaw;
        if (duet != null)
        {
            float handoff = smooth((t - duet.LeadEnd + 0.09f) / 0.28f);
            yaw = guest ? mix(-0.53f, -0.21f, handoff) : mix(0.21f, 0.53f, handoff);
        }
        else yaw = a.heading + PI / 2f + spin;

        var view = new V4(cos(yaw), sin(yaw), cos(0.18f), sin(0.18f));
        V2 Project(int i, V3 local = default)
        {
            V3 p = palette[i].Point(rig.Joints[i].Pivot + local);
            float depth = p.x * view.y + p.z * view.x;
            return new V2(Origin.x + (p.z * view.y - p.x * view.x) * Scale, Origin.y + (p.y * view.z - depth * view.w) * Scale);
        }

        var anchors = new RigFrame
        {
            head = Project(37, new V3(0, 0.21f, 0)),
            earTop = Project(37, new V3(0, 0.46f, 0)),
            paw = new V2(Origin.x, Origin.y)
        };
        var pg = Rig.ProjectGround(33f * cos(a.heading), 33f * sin(a.heading));
        anchors.paw = new V2(Origin.x + pg.x, Origin.y + pg.y);
        if (bones)
        {
            foreach (var chain in new[] { new[] { 0, 1, 2, 37 }, new[] { 2, 3, 4, 5, 9 }, new[] { 2, 20, 21, 22, 26 }, new[] { 0, 38, 39, 40, 41 }, new[] { 0, 42, 43, 44, 45 } })
            {
                var pts = new V2[chain.Length];
                for (int c = 0; c < chain.Length; c++) pts[c] = Project(chain[c]);
                anchors.bones.Add(pts);
            }
            anchors.bones.Add(new[] { Project(37), anchors.head, anchors.earTop });
        }

        V2 face = new V2(0, 5);
        switch (act)
        {
            case Act.leftPaw: face = new V2(23, 7); break;
            case Act.rightPaw: face = new V2(27, 3); break;
            case Act.bothPaws: face = new V2(29, 7); break;
            case Act.meow: face = new V2(29, voice != null ? voice.Tile(t) : 7); break;
            case Act.purr: case Act.stretch: face = new V2(7, 6); break;
            case Act.fall: face = new V2(19, 11); break;
            case Act.loading: face = new V2(8, 15); break;
            case Act.drag: face = new V2(1, 9); break;
            case Act.sleep: case Act.wake: face = sleeping > 0.23f ? new V2(4, 12) : new V2(0, 6); break;
            case Act.run: face = new V2(0, 6); break;
            case Act.play: face = new V2(29, 6); break;
            case Act.roll: face = new V2(7, 7); break;
        }
        if (face.x == 0 && a.pose.eyeOpen < 0.48f) face.x = 4;

        return new PackFrame { Number = rig.Number, Palette = palette, Anchors = anchors, Face = face, View = view, Lift = max(0f, translation.y) };
    }
}
