using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

enum PackExpression { auto, smile, wink, stars, happy, surprise }

static class PackExpressions
{
    public static V2? Tile(PackExpression e)
    {
        switch (e)
        {
            case PackExpression.smile: return new V2(0, 6);
            case PackExpression.wink: return new V2(23, 7);
            case PackExpression.stars: return new V2(29, 7);
            case PackExpression.happy: return new V2(7, 6);
            case PackExpression.surprise: return new V2(27, 3);
            default: return null;
        }
    }
    public static PackExpression Parse(string raw) =>
        !string.IsNullOrEmpty(raw) && Enum.TryParse(raw, out PackExpression e) && Enum.IsDefined(typeof(PackExpression), e) ? e : PackExpression.auto;
}

sealed class VoiceMotion
{
    public float Start;
    public int OffsetFrames;
    public float[] Until;
    public byte[] Tiles;
}

/// One voice recording (solo WAV or complete duet M4A). All frame offsets use 44.1 kHz sample frames.
sealed class VoiceLine : IEquatable<VoiceLine>
{
    static readonly Regex KeyPattern = new Regex("^[A-Za-z0-9_]{1,48}$", RegexOptions.Compiled);
    static readonly string[] IndexedKeys = { "f1", "f2", "s1", "s2" };

    public int Number, Partner;
    public string Key;
    public int Frames, Lead, Reply;
    public byte[] Mouth;
    public VoiceMotion Motion;
    public Dictionary<string, string> Captions, Titles;

    public string File => $"voice-sekai-{Number}-{Partner}-{Key}";
    public string Filename => File + (Paired ? ".m4a" : ".wav");
    public float Duration => Frames / 44100f;
    public float GuestStart => Reply / 44100f;
    public float LeadEnd => Lead / 44100f;
    public bool Paired => Partner != 0;
    public string Caption => CharacterPack.Localized(Captions);

    public string Label
    {
        get
        {
            string title = CharacterPack.Localized(Titles) ?? Caption;
            if (!string.IsNullOrEmpty(title)) return title;
            int idx = Array.IndexOf(IndexedKeys, Key);
            string num = idx >= 0 ? (idx + 1).ToString(CultureInfo.InvariantCulture) : Key;
            return Lang.L("sekai.take", "number", num) + string.Format(CultureInfo.InvariantCulture, " · {0:0.0}s", Duration);
        }
    }

    public void Validate(HashSet<int> ids)
    {
        void Bad() => throw new PackError($"Invalid character, key or timing in {File}.");
        if (!ids.Contains(Number) || Number == Partner || Key == "random" || string.IsNullOrEmpty(Key) || !KeyPattern.IsMatch(Key) ||
            Frames < 1 || Frames > 44100 * 600 || Lead < 1 || Lead > Frames) Bad();
        if (Paired)
        {
            if (!ids.Contains(Partner) || Reply != Lead + 4410 || Frames <= Reply) Bad();
        }
        else
        {
            if (Reply != 0 || Lead != Frames) Bad();
        }
        if (Motion != null)
        {
            if (Paired || Mouth.Length != 0 || float.IsNaN(Motion.Start) || float.IsInfinity(Motion.Start) ||
                Motion.Start < 0 || Motion.Start + 0.08f >= Duration ||
                Motion.OffsetFrames < 0 || Motion.OffsetFrames > 44100 * 600 ||
                Motion.Until == null || Motion.Tiles == null || Motion.Tiles.Length != Motion.Until.Length + 1) Bad();
            for (int i = 0; i < Motion.Until.Length; i++)
            {
                float u = Motion.Until[i];
                if (float.IsNaN(u) || float.IsInfinity(u) || u <= 0 || (i > 0 && Motion.Until[i - 1] >= u)) Bad();
            }
            foreach (byte tile in Motion.Tiles) if (tile >= 16) Bad();
        }
        else
        {
            if (Mouth == null || Mouth.Length != (Frames + 1469) / 1470) Bad();
            foreach (byte tile in Mouth) if (tile >= 16) Bad();
        }
    }

    public bool Speaking(int id, float t)
    {
        if (id == Number) return t >= 0 && t < LeadEnd;
        return Paired && id == Partner && t >= GuestStart && t < Duration;
    }

    public float Lift(float t)
    {
        if (Motion != null)
            return M.sin(M.PI * M.clamp01((t - Motion.Start) / (Duration - Motion.Start - 0.08f)));
        bool second = Paired && t >= GuestStart;
        float start = second ? GuestStart : 0;
        float length = (second ? Duration : LeadEnd) - start;
        return M.sin(M.PI * M.clamp01((t - start) / Math.Min(1.35f, length * 0.9f)));
    }

    public float Tile(float t)
    {
        if (Motion != null)
        {
            float time = t + Motion.OffsetFrames / 44100f;
            for (int i = 0; i < Motion.Until.Length; i++) if (time < Motion.Until[i]) return Motion.Tiles[i];
            return Motion.Tiles[Motion.Until.Length];
        }
        int idx = (int)(t * 30f);
        return t >= 0 && t < Duration && idx >= 0 && idx < Mouth.Length ? Mouth[idx] : 5f;
    }

    public bool Equals(VoiceLine other) => other != null && Number == other.Number && Partner == other.Partner && Key == other.Key;
    public override bool Equals(object obj) => Equals(obj as VoiceLine);
    public override int GetHashCode() => File.GetHashCode();
}

enum PackVoiceKind { Random, Fixed, Duet }

/// Resolved once per double-click so a duet always picks one complete exchange.
sealed class PackVoiceMode : IEquatable<PackVoiceMode>
{
    public readonly PackVoiceKind Kind;
    public readonly VoiceLine FixedLine;
    public readonly int Partner;
    public readonly string DuetKey;

    PackVoiceMode(PackVoiceKind kind, VoiceLine fixedLine = null, int partner = 0, string duetKey = null)
    {
        Kind = kind; FixedLine = fixedLine; Partner = partner; DuetKey = duetKey;
    }

    public static readonly PackVoiceMode Random = new PackVoiceMode(PackVoiceKind.Random);
    public static PackVoiceMode Fixed(VoiceLine line) => new PackVoiceMode(PackVoiceKind.Fixed, fixedLine: line);
    public static PackVoiceMode Duet(int partner, string key = null) => new PackVoiceMode(PackVoiceKind.Duet, partner: partner, duetKey: key);

    public string RawValue =>
        Kind == PackVoiceKind.Random ? "random" :
        Kind == PackVoiceKind.Fixed ? FixedLine.Key :
        $"duet-{Partner}-{DuetKey ?? "random"}";

    public static PackVoiceMode Parse(string saved, int number, CharacterPack pack)
    {
        if (string.IsNullOrEmpty(saved) || pack == null || !pack.ById.ContainsKey(number)) return null;
        if (saved == "random") return Random;
        var solo = pack.Solos(number).FirstOrDefault(v => v.Key == saved);
        if (solo != null) return Fixed(solo);
        var parts = saved.Split('-');
        if (parts.Length != 3 || parts[0] != "duet" || !int.TryParse(parts[1], out int p) || p <= 0) return null;
        var lines = pack.Dialogue(number, p);
        if (lines.Count == 0) return null;
        if (parts[2] == "random") return Duet(p, null);
        return lines.Any(v => v.Key == parts[2]) ? Duet(p, parts[2]) : null;
    }

    public VoiceLine Pick(int number, CharacterPack pack)
    {
        if (Kind == PackVoiceKind.Fixed) return FixedLine;
        if (Kind == PackVoiceKind.Duet)
        {
            var takes = pack.Dialogue(number, Partner);
            if (!string.IsNullOrEmpty(DuetKey)) return takes.First(v => v.Key == DuetKey);
            return takes[M.randomInt(takes.Count)];
        }
        var solos = pack.Solos(number);
        return solos[M.randomInt(solos.Count)];
    }

    public bool Equals(PackVoiceMode other) =>
        other != null && Kind == other.Kind && Partner == other.Partner && DuetKey == other.DuetKey && Equals(FixedLine, other.FixedLine);
    public override bool Equals(object obj) => Equals(obj as PackVoiceMode);
    public override int GetHashCode() => RawValue.GetHashCode();
}
