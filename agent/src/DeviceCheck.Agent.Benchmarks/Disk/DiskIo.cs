using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.Win32.SafeHandles;

namespace DeviceCheck.Agent.Benchmarks.Disk;

/// <summary>Sector-aligned native memory as <see cref="Memory{T}"/>: unbuffered I/O reads and writes it directly.</summary>
internal sealed unsafe class AlignedBuffer : MemoryManager<byte>
{
    private byte* _ptr;
    private readonly int _length;

    public AlignedBuffer(int length, int alignment = 4096)
    {
        _length = length;
        _ptr = (byte*)NativeMemory.AlignedAlloc((nuint)length, (nuint)alignment);
        NativeMemory.Clear(_ptr, (nuint)length);
    }

    public override Span<byte> GetSpan() => new(_ptr, _length);
    public override MemoryHandle Pin(int elementIndex = 0) => new(_ptr + elementIndex);
    public override void Unpin() { }

    protected override void Dispose(bool disposing)
    {
        if (_ptr == null) return;
        NativeMemory.AlignedFree(_ptr);
        _ptr = null;
    }
}

/// <summary>
/// Test files: unbuffered (the Windows file cache would measure RAM, not the drive) and asynchronous (several requests
/// in flight), created new, never shared, and deleted by Windows when the handle closes — also if the agent crashes.
/// </summary>
internal static class UnbufferedFile
{
    public static SafeFileHandle Create(string path)
    {
        if (!OperatingSystem.IsWindows())
            return File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.WriteThrough);

        const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, Delete = 0x00010000, CreateNew = 1;
        const uint NoBuffering = 0x20000000, Overlapped = 0x40000000, DeleteOnClose = 0x04000000, NotContentIndexed = 0x2000;
        var h = CreateFileW(path, GenericRead | GenericWrite | Delete, 0, 0, CreateNew, NoBuffering | Overlapped | DeleteOnClose | NotContentIndexed, 0);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            h.Dispose();
            throw err == 5 ? new UnauthorizedAccessException($"{path}: access denied") : new IOException($"{path}: Win32 error {err}", err);
        }
        return h;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
}

/// <summary>
/// Content of 1 MiB block n: a 4 MiB random pool slice XOR a 64-bit key derived from n. Every block is different
/// (a drive that maps two addresses to one cell — fake capacity — is caught) and incompressible, and generating or
/// checking it runs at memory speed.
/// </summary>
internal sealed class DataPattern : IDisposable
{
    public const int Block = 1 << 20;
    private const int PoolBlocks = 4;
    private readonly AlignedBuffer _pool = new(Block * PoolBlocks);

    public DataPattern(int seed)
    {
        new Random(seed).NextBytes(_pool.GetSpan());
    }

    /// <summary>Random, incompressible bytes for the speed tests.</summary>
    public ReadOnlySpan<byte> Random(int length) => _pool.GetSpan()[..Math.Min(length, Block * PoolBlocks)];

    private static ulong Key(long block) => ((ulong)block + 1) * 0x9E3779B97F4A7C15UL;

    public void Fill(long block, Span<byte> dest)
    {
        var src = MemoryMarshal.Cast<byte, ulong>(_pool.GetSpan().Slice((int)(block % PoolBlocks) * Block, Block));
        var dst = MemoryMarshal.Cast<byte, ulong>(dest[..Block]);
        var k = Vector256.Create(Key(block));
        int i = 0;
        for (; i + 4 <= dst.Length; i += 4) (Vector256.Create(src.Slice(i, 4)) ^ k).CopyTo(dst.Slice(i, 4));
        for (; i < dst.Length; i++) dst[i] = src[i] ^ Key(block);
    }

    public bool Verify(long block, ReadOnlySpan<byte> data)
    {
        var src = MemoryMarshal.Cast<byte, ulong>(_pool.GetSpan().Slice((int)(block % PoolBlocks) * Block, Block));
        var got = MemoryMarshal.Cast<byte, ulong>(data[..Block]);
        var k = Vector256.Create(Key(block));
        int i = 0;
        for (; i + 4 <= got.Length; i += 4)
            if ((Vector256.Create(src.Slice(i, 4)) ^ k) != Vector256.Create(got.Slice(i, 4))) return false;
        for (; i < got.Length; i++)
            if ((src[i] ^ Key(block)) != got[i]) return false;
        return true;
    }

    public void Dispose() => ((IDisposable)_pool).Dispose();
}
