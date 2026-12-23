using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace DeviceCheck.Agent.Benchmarks.Cpu;

/// <summary>
/// "Maximum heat" load: twelve independent chains of fused multiply-adds on the widest vectors the CPU has
/// (AVX-512, else AVX2 + FMA, else SSE2 / NEON), which keeps both FMA pipes of every core full — the hottest kind of
/// work a CPU does. Each chain iterates x → x² + c (double precision) with c close to −2: values stay within ±2,
/// and a wrong bit anywhere grows until it changes the final checksum, so an unstable core cannot hide an error.
/// </summary>
public static class HeatKernel
{
    /// <summary>Iterations of one work unit: about 20–60 ms on current CPUs.</summary>
    public const int UnitIterations = 1 << 22;

    public static string InstructionSet =>
        Vector512.IsHardwareAccelerated && Avx512F.IsSupported ? "AVX-512"
        : Vector256.IsHardwareAccelerated && Fma.IsSupported ? "AVX2+FMA"
        : Vector128.IsHardwareAccelerated ? "SSE2/NEON"
        : "scalar";

    /// <summary>Double-precision FMAs per unit (2 flops each).</summary>
    public static long UnitFmas => (long)UnitIterations * 12 * Lanes;

    private static int Lanes => Vector512.IsHardwareAccelerated && Avx512F.IsSupported ? 8
        : Vector256.IsHardwareAccelerated && Fma.IsSupported ? 4
        : Vector128.IsHardwareAccelerated ? 2 : 1;

    /// <summary>One work unit; the result depends only on <paramref name="seed"/> on a healthy CPU.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    public static ulong Unit(int seed, int iterations = UnitIterations)
    {
        if (Vector512.IsHardwareAccelerated && Avx512F.IsSupported) return Unit512(seed, iterations);
        if (Vector256.IsHardwareAccelerated && Fma.IsSupported) return Unit256(seed, iterations);
        return UnitScalar(seed, iterations);
    }

    // c in (−1.998, −1.985]: close to −2 the map is chaotic with only tiny periodic windows (a stable cycle would let an
    // error fade away); the orbit stays inside ±(1 + √(1 − 4c)) / 2 < 2.
    private static double C(int seed, int chain, int lane) => -1.985 - 0.013 * Frac(seed * 0.618034 + chain * 0.1307 + lane * 0.0419);
    private static double X0(int seed, int chain, int lane) => 0.5 * Frac(seed * 0.7548777 + chain * 0.271 + lane * 0.0913) - 0.25;
    private static double Frac(double v) => v - Math.Floor(v);

    private static Vector512<double> V512(Func<int, double> f) => Vector512.Create(f(0), f(1), f(2), f(3), f(4), f(5), f(6), f(7));
    private static Vector256<double> V256(Func<int, double> f) => Vector256.Create(f(0), f(1), f(2), f(3));

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static ulong Unit512(int seed, int iterations)
    {
        Vector512<double> x0 = V512(l => X0(seed, 0, l)), x1 = V512(l => X0(seed, 1, l)), x2 = V512(l => X0(seed, 2, l)), x3 = V512(l => X0(seed, 3, l)),
            x4 = V512(l => X0(seed, 4, l)), x5 = V512(l => X0(seed, 5, l)), x6 = V512(l => X0(seed, 6, l)), x7 = V512(l => X0(seed, 7, l)),
            x8 = V512(l => X0(seed, 8, l)), x9 = V512(l => X0(seed, 9, l)), x10 = V512(l => X0(seed, 10, l)), x11 = V512(l => X0(seed, 11, l));
        Vector512<double> c0 = V512(l => C(seed, 0, l)), c1 = V512(l => C(seed, 1, l)), c2 = V512(l => C(seed, 2, l)), c3 = V512(l => C(seed, 3, l)),
            c4 = V512(l => C(seed, 4, l)), c5 = V512(l => C(seed, 5, l)), c6 = V512(l => C(seed, 6, l)), c7 = V512(l => C(seed, 7, l)),
            c8 = V512(l => C(seed, 8, l)), c9 = V512(l => C(seed, 9, l)), c10 = V512(l => C(seed, 10, l)), c11 = V512(l => C(seed, 11, l));
        for (int i = 0; i < iterations; i++)
        {
            x0 = Avx512F.FusedMultiplyAdd(x0, x0, c0); x1 = Avx512F.FusedMultiplyAdd(x1, x1, c1);
            x2 = Avx512F.FusedMultiplyAdd(x2, x2, c2); x3 = Avx512F.FusedMultiplyAdd(x3, x3, c3);
            x4 = Avx512F.FusedMultiplyAdd(x4, x4, c4); x5 = Avx512F.FusedMultiplyAdd(x5, x5, c5);
            x6 = Avx512F.FusedMultiplyAdd(x6, x6, c6); x7 = Avx512F.FusedMultiplyAdd(x7, x7, c7);
            x8 = Avx512F.FusedMultiplyAdd(x8, x8, c8); x9 = Avx512F.FusedMultiplyAdd(x9, x9, c9);
            x10 = Avx512F.FusedMultiplyAdd(x10, x10, c10); x11 = Avx512F.FusedMultiplyAdd(x11, x11, c11);
        }
        var all = (x0.AsUInt64() ^ x1.AsUInt64() << 1) ^ (x2.AsUInt64() ^ x3.AsUInt64() << 2) ^ (x4.AsUInt64() ^ x5.AsUInt64() << 3)
            ^ (x6.AsUInt64() ^ x7.AsUInt64() << 4) ^ (x8.AsUInt64() ^ x9.AsUInt64() << 5) ^ (x10.AsUInt64() ^ x11.AsUInt64() << 6);
        ulong h = 0;
        for (int l = 0; l < 8; l++) h = (h ^ all.GetElement(l)) * 0x9E3779B97F4A7C15UL;
        return h;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static ulong Unit256(int seed, int iterations)
    {
        Vector256<double> x0 = V256(l => X0(seed, 0, l)), x1 = V256(l => X0(seed, 1, l)), x2 = V256(l => X0(seed, 2, l)), x3 = V256(l => X0(seed, 3, l)),
            x4 = V256(l => X0(seed, 4, l)), x5 = V256(l => X0(seed, 5, l)), x6 = V256(l => X0(seed, 6, l)), x7 = V256(l => X0(seed, 7, l)),
            x8 = V256(l => X0(seed, 8, l)), x9 = V256(l => X0(seed, 9, l)), x10 = V256(l => X0(seed, 10, l)), x11 = V256(l => X0(seed, 11, l));
        Vector256<double> c0 = V256(l => C(seed, 0, l)), c1 = V256(l => C(seed, 1, l)), c2 = V256(l => C(seed, 2, l)), c3 = V256(l => C(seed, 3, l)),
            c4 = V256(l => C(seed, 4, l)), c5 = V256(l => C(seed, 5, l)), c6 = V256(l => C(seed, 6, l)), c7 = V256(l => C(seed, 7, l)),
            c8 = V256(l => C(seed, 8, l)), c9 = V256(l => C(seed, 9, l)), c10 = V256(l => C(seed, 10, l)), c11 = V256(l => C(seed, 11, l));
        for (int i = 0; i < iterations; i++)
        {
            x0 = Fma.MultiplyAdd(x0, x0, c0); x1 = Fma.MultiplyAdd(x1, x1, c1);
            x2 = Fma.MultiplyAdd(x2, x2, c2); x3 = Fma.MultiplyAdd(x3, x3, c3);
            x4 = Fma.MultiplyAdd(x4, x4, c4); x5 = Fma.MultiplyAdd(x5, x5, c5);
            x6 = Fma.MultiplyAdd(x6, x6, c6); x7 = Fma.MultiplyAdd(x7, x7, c7);
            x8 = Fma.MultiplyAdd(x8, x8, c8); x9 = Fma.MultiplyAdd(x9, x9, c9);
            x10 = Fma.MultiplyAdd(x10, x10, c10); x11 = Fma.MultiplyAdd(x11, x11, c11);
        }
        var all = (x0.AsUInt64() ^ x1.AsUInt64() << 1) ^ (x2.AsUInt64() ^ x3.AsUInt64() << 2) ^ (x4.AsUInt64() ^ x5.AsUInt64() << 3)
            ^ (x6.AsUInt64() ^ x7.AsUInt64() << 4) ^ (x8.AsUInt64() ^ x9.AsUInt64() << 5) ^ (x10.AsUInt64() ^ x11.AsUInt64() << 6);
        ulong h = 0;
        for (int l = 0; l < 4; l++) h = (h ^ all.GetElement(l)) * 0x9E3779B97F4A7C15UL;
        return h;
    }

    /// <summary>Without FMA hardware: the same map with Math.FusedMultiplyAdd (correctly rounded, so still deterministic).</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static ulong UnitScalar(int seed, int iterations)
    {
        Span<double> x = stackalloc double[12], c = stackalloc double[12];
        for (int k = 0; k < 12; k++) { x[k] = X0(seed, k, 0); c[k] = C(seed, k, 0); }
        for (int i = 0; i < iterations; i++)
            for (int k = 0; k < 12; k++) x[k] = Math.FusedMultiplyAdd(x[k], x[k], c[k]);
        ulong h = 0;
        for (int k = 0; k < 12; k++) h = (h ^ BitConverter.DoubleToUInt64Bits(x[k])) * 0x9E3779B97F4A7C15UL;
        return h;
    }
}
