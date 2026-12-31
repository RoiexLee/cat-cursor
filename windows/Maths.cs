using System;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
struct V2 { public float x, y; public V2(float x, float y) { this.x = x; this.y = y; } }

[StructLayout(LayoutKind.Sequential)]
struct V3
{
    public float x, y, z;
    public V3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    public static readonly V3 Zero = new V3(0, 0, 0);
    public static V3 operator +(V3 a, V3 b) => new V3(a.x + b.x, a.y + b.y, a.z + b.z);
    public static V3 operator -(V3 a, V3 b) => new V3(a.x - b.x, a.y - b.y, a.z - b.z);
    public static V3 operator -(V3 a) => new V3(-a.x, -a.y, -a.z);
    public static V3 operator *(V3 a, float k) => new V3(a.x * k, a.y * k, a.z * k);
    public float LengthSq => x * x + y * y + z * z;
    public float Length => (float)Math.Sqrt(LengthSq);
    public V3 Unit => this * (1 / Length);
    public static float Dot(V3 a, V3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
    public static V3 Cross(V3 a, V3 b) => new V3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
    public static V3 Mix(V3 a, V3 b, float t) => a + (b - a) * t;
}

[StructLayout(LayoutKind.Sequential)]
struct V4
{
    public float x, y, z, w;
    public V4(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
    public V4(V3 v, float w) : this(v.x, v.y, v.z, w) { }
}

/// Unit quaternion (x, y, z, w) matching simd_quatf conventions.
[StructLayout(LayoutKind.Sequential)]
struct Quat
{
    public float x, y, z, w;
    public static readonly Quat Identity = new Quat(0, 0, 0, 1);
    public Quat(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }

    public static Quat AxisAngle(float angle, V3 axis)
    {
        float half = angle * 0.5f, s = M.sin(half), c = M.cos(half);
        return new Quat(axis.x * s, axis.y * s, axis.z * s, c);
    }
    public static Quat operator *(Quat a, Quat b) => new Quat(
        a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
        a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
        a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
        a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);

    public V3 Act(V3 v)
    {
        var q = new V3(x, y, z);
        var t = V3.Cross(q, v) * 2f;
        return v + t * w + V3.Cross(q, t);
    }

    public static Quat Slerp(Quat a, Quat b, float t)
    {
        float dot = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
        if (dot < 0) { b = new Quat(-b.x, -b.y, -b.z, -b.w); dot = -dot; }
        if (dot > 0.9995f)
        {
            float nx = a.x + (b.x - a.x) * t, ny = a.y + (b.y - a.y) * t, nz = a.z + (b.z - a.z) * t, nw = a.w + (b.w - a.w) * t;
            float inv = 1f / (float)Math.Sqrt(nx * nx + ny * ny + nz * nz + nw * nw);
            return new Quat(nx * inv, ny * inv, nz * inv, nw * inv);
        }
        float theta = (float)Math.Acos(M.clamp(dot, -1f, 1f));
        float sinT = M.sin(theta), s0 = M.sin((1f - t) * theta) / sinT, s1 = M.sin(t * theta) / sinT;
        return new Quat(a.x * s0 + b.x * s1, a.y * s0 + b.y * s1, a.z * s0 + b.z * s1, a.w * s0 + b.w * s1);
    }
}

/// 3x4 affine skinning matrix stored as 3 explicit rows (48 bytes), avoiding HLSL matrix packing ambiguity.
[StructLayout(LayoutKind.Sequential)]
struct SkinMat
{
    public V4 r0, r1, r2;
    public static readonly SkinMat Identity = new SkinMat { r0 = new V4(1, 0, 0, 0), r1 = new V4(0, 1, 0, 0), r2 = new V4(0, 0, 1, 0) };

    public static SkinMat FromQuat(Quat q, V3 t)
    {
        float xx = q.x * q.x, yy = q.y * q.y, zz = q.z * q.z;
        float xy = q.x * q.y, xz = q.x * q.z, yz = q.y * q.z;
        float wx = q.w * q.x, wy = q.w * q.y, wz = q.w * q.z;
        return new SkinMat
        {
            r0 = new V4(1 - 2 * (yy + zz), 2 * (xy - wz), 2 * (xz + wy), t.x),
            r1 = new V4(2 * (xy + wz), 1 - 2 * (xx + zz), 2 * (yz - wx), t.y),
            r2 = new V4(2 * (xz - wy), 2 * (yz + wx), 1 - 2 * (xx + yy), t.z)
        };
    }

    public static SkinMat Mul(SkinMat a, SkinMat b) => new SkinMat
    {
        r0 = new V4(
            a.r0.x * b.r0.x + a.r0.y * b.r1.x + a.r0.z * b.r2.x,
            a.r0.x * b.r0.y + a.r0.y * b.r1.y + a.r0.z * b.r2.y,
            a.r0.x * b.r0.z + a.r0.y * b.r1.z + a.r0.z * b.r2.z,
            a.r0.x * b.r0.w + a.r0.y * b.r1.w + a.r0.z * b.r2.w + a.r0.w),
        r1 = new V4(
            a.r1.x * b.r0.x + a.r1.y * b.r1.x + a.r1.z * b.r2.x,
            a.r1.x * b.r0.y + a.r1.y * b.r1.y + a.r1.z * b.r2.y,
            a.r1.x * b.r0.z + a.r1.y * b.r1.z + a.r1.z * b.r2.z,
            a.r1.x * b.r0.w + a.r1.y * b.r1.w + a.r1.z * b.r2.w + a.r1.w),
        r2 = new V4(
            a.r2.x * b.r0.x + a.r2.y * b.r1.x + a.r2.z * b.r2.x,
            a.r2.x * b.r0.y + a.r2.y * b.r1.y + a.r2.z * b.r2.y,
            a.r2.x * b.r0.z + a.r2.y * b.r1.z + a.r2.z * b.r2.z,
            a.r2.x * b.r0.w + a.r2.y * b.r1.w + a.r2.z * b.r2.w + a.r2.w)
    };

    public V3 Point(V3 p) => new V3(
        r0.x * p.x + r0.y * p.y + r0.z * p.z + r0.w,
        r1.x * p.x + r1.y * p.y + r1.z * p.z + r1.w,
        r2.x * p.x + r2.y * p.y + r2.z * p.z + r2.w);

    public float Det3x3() =>
        r0.x * (r1.y * r2.z - r1.z * r2.y) -
        r0.y * (r1.x * r2.z - r1.z * r2.x) +
        r0.z * (r1.x * r2.y - r1.y * r2.x);
}

static class M
{
    public const float PI = (float)Math.PI;
    public static float sin(float a) => (float)Math.Sin(a);
    public static float cos(float a) => (float)Math.Cos(a);
    public static float abs(float a) => Math.Abs(a);
    public static float max(float a, float b) => Math.Max(a, b);
    public static float min(float a, float b) => Math.Min(a, b);
    public static float clamp(float x, float a, float b) => Math.Max(a, Math.Min(b, x));
    public static float clamp01(float x) => clamp(x, 0, 1);
    public static float mix(float a, float b, float t) => a + (b - a) * t;
    public static float smooth(float x) { float t = clamp01(x); return t * t * (3 - 2 * t); }
    public static float frac(float x) => x - (float)Math.Floor(x);
    public static float wrapAngle(float a) { float x = a % (2 * PI); if (x > PI) x -= 2 * PI; if (x < -PI) x += 2 * PI; return x; }
    public static float hypot(float a, float b) => (float)Math.Sqrt(a * a + b * b);
    public static double hypot(double a, double b) => Math.Sqrt(a * a + b * b);
    static readonly Random R = new Random();
    public static double random(double a, double b) { lock (R) return a + (b - a) * R.NextDouble(); }
    public static int randomInt(int count) { lock (R) return R.Next(count); }
}
