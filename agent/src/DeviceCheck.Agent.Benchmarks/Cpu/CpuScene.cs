using System.Runtime.CompilerServices;

namespace DeviceCheck.Agent.Benchmarks.Cpu;

/// <summary>
/// The CPU test scene: a chrome torus above a glossy floor with a neon grid, circled by three neon rings, ray marched
/// through signed distance fields with soft shadows, ambient occlusion, reflections and 4 samples per pixel.
/// <para>
/// Everything is plain scalar float math (no Vector3 intrinsics, no fused multiply-add, no tiering differences:
/// AggressiveOptimization), so the same tile renders to the same bits on every core of a healthy CPU. A different hash
/// for the same tile means the core computed something wrong: the basis of the stability check.
/// </para>
/// </summary>
public sealed class CpuScene
{
    public int Width { get; }
    public int Height { get; }
    public int TileSize { get; }
    public int TilesX { get; }
    public int TilesY { get; }
    public int TileCount => TilesX * TilesY;
    public const int SamplesPerPixel = 4;

    public CpuScene(int width = 1280, int height = 720, int tileSize = 40)
    {
        Width = width;
        Height = height;
        TileSize = tileSize;
        TilesX = (width + tileSize - 1) / tileSize;
        TilesY = (height + tileSize - 1) / tileSize;
        _aspect = width / (float)height;
    }

    public (int X, int Y, int W, int H) TileRect(int tile)
    {
        int tx = tile % TilesX, ty = tile / TilesX;
        int x = tx * TileSize, y = ty * TileSize;
        return (x, y, Math.Min(TileSize, Width - x), Math.Min(TileSize, Height - y));
    }

    public long TileSamples(int tile)
    {
        var r = TileRect(tile);
        return (long)r.W * r.H * SamplesPerPixel;
    }

    // ------------------------------------------------------------------ scene constants

    private readonly float _aspect;
    private static readonly V3 CamPos = new(0f, 0.95f, 5.7f);
    private static readonly V3 CamTarget = new(0f, 0.30f, 0f);
    private const float TanHalfFov = 0.36f;
    private const float FloorY = -1.25f;
    private static readonly V3 DonutCenter = new(0f, 0.42f, 0f);
    private const float DonutR = 1.0f, Donutr = 0.36f;
    private const float RingThickness = 0.024f;
    private static readonly V3 SunDir = V3.Normalize(new V3(-0.55f, 0.78f, 0.42f));
    private static readonly V3 SunColor = new(1.25f, 1.16f, 1.05f);

    // Rotation matrices (local = M · (p − center)), computed once.
    private static readonly M3 DonutRot = M3.RotX(1.05f) * M3.RotZ(-0.25f);
    private static readonly M3[] RingRot = [M3.RotX(0.42f) * M3.RotZ(0.62f), M3.RotX(-0.48f) * M3.RotZ(-0.78f), M3.RotX(1.42f) * M3.RotY(0.35f)];
    private static readonly float[] RingRadius = [1.50f, 1.68f, 1.33f];
    private static readonly V3[] RingColor = [new(0.10f, 0.90f, 1.00f), new(1.00f, 0.18f, 0.77f), new(0.96f, 0.91f, 0.29f)];
    private static readonly V3[] RingAxis = RingRot.Select(m => m.TransposeMul(new V3(0, 1, 0))).ToArray();
    private const float BoundRadius = 1.75f;

    private const int MatFloor = 1, MatDonut = 2, MatRing = 3; // ring i → MatRing + i

    // Rotated-grid supersampling offsets (in pixels).
    private static readonly float[] Sx = [0.125f, 0.375f, -0.125f, -0.375f];
    private static readonly float[] Sy = [0.375f, -0.125f, -0.375f, 0.125f];

    // ------------------------------------------------------------------ rendering

    /// <summary>
    /// Renders one tile into <paramref name="rgb"/> (the full frame, 3 bytes per pixel) and returns the 64-bit hash of
    /// the linear colour bits before quantization, so even a one-bit error in the maths changes the hash.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public ulong RenderTile(int tile, byte[]? rgb)
    {
        var (x0, y0, w, h) = TileRect(tile);
        ulong hash = 14695981039346656037UL ^ (ulong)tile;
        for (int y = y0; y < y0 + h; y++)
        {
            for (int x = x0; x < x0 + w; x++)
            {
                var c = new V3(0, 0, 0);
                for (int s = 0; s < SamplesPerPixel; s++) c += Sample(x + 0.5f + Sx[s], y + 0.5f + Sy[s]);
                c *= 1f / SamplesPerPixel;
                hash = Mix(hash, BitConverter.SingleToUInt32Bits(c.X));
                hash = Mix(hash, BitConverter.SingleToUInt32Bits(c.Y));
                hash = Mix(hash, BitConverter.SingleToUInt32Bits(c.Z));
                if (rgb is not null)
                {
                    var o = PostProcess(c, x, y);
                    int i = (y * Width + x) * 3;
                    rgb[i] = o.R;
                    rgb[i + 1] = o.G;
                    rgb[i + 2] = o.B;
                }
            }
        }
        return hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong h, uint v)
    {
        h ^= v;
        h *= 1099511628211UL;
        return h ^ (h >> 29);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private V3 Sample(float px, float py)
    {
        float u = (2f * px / Width - 1f) * _aspect * TanHalfFov;
        float v = (1f - 2f * py / Height) * TanHalfFov;
        var fwd = V3.Normalize(CamTarget - CamPos);
        var right = V3.Normalize(V3.Cross(fwd, new V3(0, 1, 0)));
        var up = V3.Cross(right, fwd);
        var dir = V3.Normalize(fwd + right * u + up * v);
        return Trace(CamPos, dir, primary: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private V3 Trace(V3 ro, V3 rd, bool primary)
    {
        var glow = new V3(0, 0, 0);
        var hit = March(ro, rd, primary ? 140 : 90, 26f, ref glow, out float t, out int mat);
        V3 col;
        if (!hit) col = Sky(rd);
        else
        {
            var p = ro + rd * t;
            var n = Normal(p);
            col = Shade(p, n, rd, mat, t, reflections: primary);
            float fog = 1f - MathF.Exp(-0.0016f * t * t);
            col = V3.Lerp(col, Sky(rd), fog);
        }
        return col + glow;
    }

    /// <summary>Sphere tracing; accumulates the neon glow of the rings the ray passes near.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool March(V3 ro, V3 rd, int maxSteps, float maxT, ref V3 glow, out float t, out int mat)
    {
        t = 0.002f;
        mat = 0;
        for (int i = 0; i < maxSteps; i++)
        {
            var p = ro + rd * t;
            float d = Map(p, out mat, out float ringD, out int ring);
            if (ring >= 0)
            {
                // Halo: brighter the closer the ray passes, weighted by the step length.
                float g = 0.0026f / (0.0009f + ringD * ringD);
                glow += RingColor[ring] * (g * MathF.Min(d, 0.12f) * 0.4f);
            }
            if (d < 0.0006f * t) return true;
            t += d * 0.92f;
            if (t > maxT) break;
        }
        return false;
    }

    /// <summary>Scene distance; also the nearest ring and its distance (for glow and ring lighting).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float Map(V3 p, out int mat, out float ringD, out int ring)
    {
        float floor = p.Y - FloorY;
        mat = MatFloor;
        ring = -1;
        ringD = float.MaxValue;
        var q = p - DonutCenter;
        float bound = q.Length() - BoundRadius;
        if (bound > 0.6f)
        {
            // Far from the object group: its bounding sphere is a valid (smaller) distance.
            if (bound < floor) { mat = 0; ringD = bound; return bound; }
            return floor;
        }

        float best = floor;
        float donut = Torus(DonutRot.Mul(q), DonutR, Donutr);
        if (donut < best) { best = donut; mat = MatDonut; }
        for (int i = 0; i < 3; i++)
        {
            float r = Torus(RingRot[i].Mul(q), RingRadius[i], RingThickness);
            if (r < ringD) { ringD = r; ring = i; }
            if (r < best) { best = r; mat = MatRing + i; }
        }
        return best;
    }

    private static float Map(V3 p) => Map(p, out _, out _, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Torus(V3 p, float big, float small)
    {
        float a = MathF.Sqrt(p.X * p.X + p.Z * p.Z) - big;
        return MathF.Sqrt(a * a + p.Y * p.Y) - small;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static V3 Normal(V3 p)
    {
        // Tetrahedron technique: four evaluations.
        const float e = 0.0009f;
        float a = Map(new V3(p.X + e, p.Y - e, p.Z - e));
        float b = Map(new V3(p.X - e, p.Y - e, p.Z + e));
        float c = Map(new V3(p.X - e, p.Y + e, p.Z - e));
        float d = Map(new V3(p.X + e, p.Y + e, p.Z + e));
        return V3.Normalize(new V3(a - b - c + d, -a - b + c + d, -a + b - c + d));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float SoftShadow(V3 ro, V3 rd)
    {
        float res = 1f, t = 0.02f;
        for (int i = 0; i < 56 && t < 9f; i++)
        {
            float h = Map(ro + rd * t);
            res = MathF.Min(res, 11f * h / t);
            if (res < 0.002f) return 0f;
            t += Math.Clamp(h, 0.015f, 0.35f);
        }
        return Math.Clamp(res, 0f, 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float Occlusion(V3 p, V3 n)
    {
        float occ = 0f, w = 1f;
        for (int i = 1; i <= 5; i++)
        {
            float h = 0.03f + 0.11f * i;
            occ += (h - Map(p + n * h)) * w;
            w *= 0.72f;
        }
        return Math.Clamp(1f - 1.7f * occ, 0f, 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private V3 Shade(V3 p, V3 n, V3 rd, int mat, float t, bool reflections)
    {
        if (mat >= MatRing)
        {
            var rc = RingColor[mat - MatRing];
            return rc * 5f + new V3(1.2f, 1.2f, 1.2f);
        }

        float occ = Occlusion(p, n);
        float sun = MathF.Max(V3.Dot(n, SunDir), 0f);
        float shadow = sun > 0f ? SoftShadow(p + n * 0.004f, SunDir) : 0f;
        var light = SunColor * (sun * shadow) + Ambient(n) * occ + RingLight(p, n);

        if (mat == MatFloor)
        {
            var baseCol = new V3(0.035f, 0.042f, 0.06f) + Grid(p, t);
            var col = baseCol * light + Grid(p, t) * 2.2f;
            if (!reflections) return col;
            float fres = 0.04f + 0.96f * Pow5(1f - MathF.Max(V3.Dot(n, -rd), 0f));
            var refl = Trace(p + n * 0.003f, V3.Reflect(rd, n), primary: false);
            return V3.Lerp(col, refl, Math.Clamp(fres * 0.85f + 0.12f, 0f, 1f));
        }

        // Chrome torus: mostly reflection, with a little dark diffuse and a sharp highlight.
        var r = V3.Reflect(rd, n);
        float spec = MathF.Pow(MathF.Max(V3.Dot(r, SunDir), 0f), 90f) * shadow;
        var diffuse = new V3(0.05f, 0.05f, 0.065f) * light;
        float f = 0.62f + 0.38f * Pow5(1f - MathF.Max(V3.Dot(n, -rd), 0f));
        V3 env = reflections ? Trace(p + n * 0.003f, r, primary: false) : Sky(r) * 0.8f + RingLight(p, n) * 0.25f;
        return diffuse + env * (f * occ) + SunColor * (spec * 5f);
    }

    /// <summary>Coloured light of the rings: nearest point of each circle, inverse-square falloff, no shadows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static V3 RingLight(V3 p, V3 n)
    {
        var sum = new V3(0, 0, 0);
        var q = p - DonutCenter;
        for (int i = 0; i < 3; i++)
        {
            var a = RingAxis[i];
            var inPlane = q - a * V3.Dot(q, a);
            float len = inPlane.Length();
            if (len < 1e-5f) continue;
            var nearest = inPlane * (RingRadius[i] / len);
            var toLight = nearest - q;
            float dist = toLight.Length();
            float ndl = MathF.Max(V3.Dot(n, toLight * (1f / dist)), 0f);
            sum += RingColor[i] * (ndl * 0.55f / (1f + 3.2f * dist * dist));
        }
        return sum;
    }

    private static V3 Ambient(V3 n)
    {
        float k = 0.5f + 0.5f * n.Y;
        return V3.Lerp(new V3(0.020f, 0.016f, 0.03f), new V3(0.07f, 0.09f, 0.16f), k);
    }

    /// <summary>Emissive HUD grid on the floor, faded with distance (anti-aliased by widening the lines far away).</summary>
    private static V3 Grid(V3 p, float t)
    {
        float w = 0.012f + 0.0024f * t;
        float gx = MathF.Abs(p.X * 2f - MathF.Round(p.X * 2f));
        float gz = MathF.Abs(p.Z * 2f - MathF.Round(p.Z * 2f));
        float line = MathF.Max(Smooth(w, 0f, gx), Smooth(w, 0f, gz));
        float fade = MathF.Exp(-0.11f * t * t) * 0.9f + 0.1f * MathF.Exp(-0.02f * t * t);
        return new V3(0.06f, 0.52f, 0.62f) * (line * fade * 0.6f);
    }

    private static V3 Sky(V3 rd)
    {
        float y = rd.Y;
        var top = new V3(0.008f, 0.012f, 0.03f);
        var horizon = new V3(0.085f, 0.035f, 0.13f);
        var col = V3.Lerp(horizon, top, Math.Clamp(y * 2.2f, 0f, 1f));
        float band = MathF.Exp(-MathF.Abs(y) * 26f);
        col += new V3(0.10f, 0.42f, 0.55f) * (band * 0.30f);
        float sun = MathF.Max(V3.Dot(rd, SunDir), 0f);
        col += new V3(1.0f, 0.85f, 0.7f) * (MathF.Pow(sun, 220f) * 3f);
        // Studio softboxes (seen only in reflections): a wide panel overhead and a tall strip on each side.
        col += new V3(0.75f, 0.85f, 1.0f) * (Box(rd.X, rd.Z + 0.25f, 0.55f, 0.35f) * Smooth(0.55f, 0.8f, y) * 1.6f);
        col += new V3(1.0f, 0.55f, 0.85f) * (Box(rd.Z + 0.1f, y - 0.25f, 0.18f, 0.32f) * Smooth(0.75f, 0.92f, -rd.X) * 1.3f);
        col += new V3(0.45f, 0.95f, 1.0f) * (Box(rd.Z + 0.1f, y - 0.25f, 0.18f, 0.32f) * Smooth(0.75f, 0.92f, rd.X) * 1.3f);
        return col;
    }

    /// <summary>Soft-edged rectangle in two direction components.</summary>
    private static float Box(float a, float b, float halfA, float halfB) =>
        Smooth(halfA, halfA * 0.75f, MathF.Abs(a)) * Smooth(halfB, halfB * 0.75f, MathF.Abs(b));

    private static float Smooth(float a, float b, float x)
    {
        float k = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return k * k * (3f - 2f * k);
    }

    private static float Pow5(float x)
    {
        float x2 = x * x;
        return x2 * x2 * x;
    }

    /// <summary>ACES-like tone curve, vignette, gamma → sRGB bytes. Not part of the hash.</summary>
    private (byte R, byte G, byte B) PostProcess(V3 c, int x, int y)
    {
        float u = x / (float)Width - 0.5f, v = y / (float)Height - 0.5f;
        float vig = 1f - 0.55f * (u * u + v * v) * 1.6f;
        c *= vig * 1.05f;
        return (ToByte(Aces(c.X)), ToByte(Aces(c.Y)), ToByte(Aces(c.Z)));
    }

    private static float Aces(float x)
    {
        const float a = 2.51f, b = 0.03f, c = 2.43f, d = 0.59f, e = 0.14f;
        return Math.Clamp(x * (a * x + b) / (x * (c * x + d) + e), 0f, 1f);
    }

    private static byte ToByte(float linear) => (byte)Math.Clamp((int)(MathF.Pow(linear, 1f / 2.2f) * 255f + 0.5f), 0, 255);
}

/// <summary>Minimal 3-vector with explicit scalar maths (bit-identical results, whatever the JIT does).</summary>
internal readonly struct V3(float x, float y, float z)
{
    public readonly float X = x, Y = y, Z = z;

    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);
    public static V3 operator *(V3 a, float s) => new(a.X * s, a.Y * s, a.Z * s);
    public static V3 operator *(V3 a, V3 b) => new(a.X * b.X, a.Y * b.Y, a.Z * b.Z);

    public float Length() => MathF.Sqrt(X * X + Y * Y + Z * Z);
    public static float Dot(V3 a, V3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static V3 Cross(V3 a, V3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static V3 Normalize(V3 a) => a * (1f / a.Length());
    public static V3 Lerp(V3 a, V3 b, float t) => a + (b - a) * t;
    public static V3 Reflect(V3 d, V3 n) => d - n * (2f * Dot(d, n));
}

/// <summary>Row-major 3×3 rotation.</summary>
internal readonly struct M3(float m00, float m01, float m02, float m10, float m11, float m12, float m20, float m21, float m22)
{
    private readonly float _00 = m00, _01 = m01, _02 = m02, _10 = m10, _11 = m11, _12 = m12, _20 = m20, _21 = m21, _22 = m22;

    public V3 Mul(V3 v) => new(_00 * v.X + _01 * v.Y + _02 * v.Z, _10 * v.X + _11 * v.Y + _12 * v.Z, _20 * v.X + _21 * v.Y + _22 * v.Z);
    public V3 TransposeMul(V3 v) => new(_00 * v.X + _10 * v.Y + _20 * v.Z, _01 * v.X + _11 * v.Y + _21 * v.Z, _02 * v.X + _12 * v.Y + _22 * v.Z);

    public static M3 operator *(M3 a, M3 b) => new(
        a._00 * b._00 + a._01 * b._10 + a._02 * b._20, a._00 * b._01 + a._01 * b._11 + a._02 * b._21, a._00 * b._02 + a._01 * b._12 + a._02 * b._22,
        a._10 * b._00 + a._11 * b._10 + a._12 * b._20, a._10 * b._01 + a._11 * b._11 + a._12 * b._21, a._10 * b._02 + a._11 * b._12 + a._12 * b._22,
        a._20 * b._00 + a._21 * b._10 + a._22 * b._20, a._20 * b._01 + a._21 * b._11 + a._22 * b._21, a._20 * b._02 + a._21 * b._12 + a._22 * b._22);

    public static M3 RotX(float a) { float c = MathF.Cos(a), s = MathF.Sin(a); return new(1, 0, 0, 0, c, -s, 0, s, c); }
    public static M3 RotY(float a) { float c = MathF.Cos(a), s = MathF.Sin(a); return new(c, 0, s, 0, 1, 0, -s, 0, c); }
    public static M3 RotZ(float a) { float c = MathF.Cos(a), s = MathF.Sin(a); return new(c, -s, 0, s, c, 0, 0, 0, 1); }
}
