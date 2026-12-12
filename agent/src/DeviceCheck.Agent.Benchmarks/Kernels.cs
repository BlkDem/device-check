using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace DeviceCheck.Agent.Benchmarks;

/// <summary>
/// Memory kernels over 4 KiB-aligned buffers whose length is a multiple of 256 bytes.
/// Read keeps several independent accumulators so the loop is limited by memory, not by a dependency chain.
/// Write and copy use non-temporal (streaming) stores on x86: they bypass the cache and skip the read-for-ownership,
/// which measures what the memory itself can absorb.
/// </summary>
internal static unsafe class Kernels
{
    public static string InstructionSet =>
        Vector256.IsHardwareAccelerated && Avx2.IsSupported ? "AVX2"
        : Sse2.IsSupported ? "SSE2"
        : AdvSimd.IsSupported ? "NEON"
        : "scalar";

    public static bool NonTemporalStores => Sse2.IsSupported;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ulong Read(byte* p, nuint length)
    {
        byte* end = p + length;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> a = default, b = default, c = default, d = default;
            for (; p < end; p += 256)
            {
                a ^= Vector256.LoadAligned((ulong*)p);
                b ^= Vector256.LoadAligned((ulong*)(p + 32));
                c ^= Vector256.LoadAligned((ulong*)(p + 64));
                d ^= Vector256.LoadAligned((ulong*)(p + 96));
                a ^= Vector256.LoadAligned((ulong*)(p + 128));
                b ^= Vector256.LoadAligned((ulong*)(p + 160));
                c ^= Vector256.LoadAligned((ulong*)(p + 192));
                d ^= Vector256.LoadAligned((ulong*)(p + 224));
            }
            var r = a ^ b ^ c ^ d;
            return r.GetElement(0) ^ r.GetElement(1) ^ r.GetElement(2) ^ r.GetElement(3);
        }
        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<ulong> a = default, b = default, c = default, d = default;
            for (; p < end; p += 128)
            {
                a ^= Vector128.LoadAligned((ulong*)p);
                b ^= Vector128.LoadAligned((ulong*)(p + 16));
                c ^= Vector128.LoadAligned((ulong*)(p + 32));
                d ^= Vector128.LoadAligned((ulong*)(p + 48));
                a ^= Vector128.LoadAligned((ulong*)(p + 64));
                b ^= Vector128.LoadAligned((ulong*)(p + 80));
                c ^= Vector128.LoadAligned((ulong*)(p + 96));
                d ^= Vector128.LoadAligned((ulong*)(p + 112));
            }
            var r = a ^ b ^ c ^ d;
            return r.GetElement(0) ^ r.GetElement(1);
        }
        ulong s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        for (; p < end; p += 32)
        {
            s0 ^= *(ulong*)p;
            s1 ^= *(ulong*)(p + 8);
            s2 ^= *(ulong*)(p + 16);
            s3 ^= *(ulong*)(p + 24);
        }
        return s0 ^ s1 ^ s2 ^ s3;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Write(byte* p, nuint length, byte pattern)
    {
        byte* end = p + length;
        if (Avx.IsSupported)
        {
            var v = Vector256.Create(pattern);
            for (; p < end; p += 128)
            {
                Avx.StoreAlignedNonTemporal(p, v);
                Avx.StoreAlignedNonTemporal(p + 32, v);
                Avx.StoreAlignedNonTemporal(p + 64, v);
                Avx.StoreAlignedNonTemporal(p + 96, v);
            }
            Sse.StoreFence();
            return;
        }
        if (Sse2.IsSupported)
        {
            var v = Vector128.Create(pattern);
            for (; p < end; p += 64)
            {
                Sse2.StoreAlignedNonTemporal(p, v);
                Sse2.StoreAlignedNonTemporal(p + 16, v);
                Sse2.StoreAlignedNonTemporal(p + 32, v);
                Sse2.StoreAlignedNonTemporal(p + 48, v);
            }
            Sse.StoreFence();
            return;
        }
        var w = Vector128.Create(pattern);
        for (; p < end; p += 64)
        {
            w.StoreAligned(p);
            w.StoreAligned(p + 16);
            w.StoreAligned(p + 32);
            w.StoreAligned(p + 48);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Copy(byte* src, byte* dst, nuint length)
    {
        byte* end = src + length;
        if (Avx.IsSupported)
        {
            for (; src < end; src += 128, dst += 128)
            {
                var a = Avx.LoadAlignedVector256(src);
                var b = Avx.LoadAlignedVector256(src + 32);
                var c = Avx.LoadAlignedVector256(src + 64);
                var d = Avx.LoadAlignedVector256(src + 96);
                Avx.StoreAlignedNonTemporal(dst, a);
                Avx.StoreAlignedNonTemporal(dst + 32, b);
                Avx.StoreAlignedNonTemporal(dst + 64, c);
                Avx.StoreAlignedNonTemporal(dst + 96, d);
            }
            Sse.StoreFence();
            return;
        }
        if (Sse2.IsSupported)
        {
            for (; src < end; src += 64, dst += 64)
            {
                var a = Sse2.LoadAlignedVector128(src);
                var b = Sse2.LoadAlignedVector128(src + 16);
                var c = Sse2.LoadAlignedVector128(src + 32);
                var d = Sse2.LoadAlignedVector128(src + 48);
                Sse2.StoreAlignedNonTemporal(dst, a);
                Sse2.StoreAlignedNonTemporal(dst + 16, b);
                Sse2.StoreAlignedNonTemporal(dst + 32, c);
                Sse2.StoreAlignedNonTemporal(dst + 48, d);
            }
            Sse.StoreFence();
            return;
        }
        Buffer.MemoryCopy(src, dst, length, length);
    }

    /// <summary>Follows a chain of pointers <paramref name="count"/> times (each load depends on the previous one).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static nuint Chase(nuint* start, long count)
    {
        nuint* p = start;
        long i = count;
        for (; i >= 8; i -= 8)
        {
            p = (nuint*)*p; p = (nuint*)*p; p = (nuint*)*p; p = (nuint*)*p;
            p = (nuint*)*p; p = (nuint*)*p; p = (nuint*)*p; p = (nuint*)*p;
        }
        for (; i > 0; i--) p = (nuint*)*p;
        return (nuint)p;
    }
}
