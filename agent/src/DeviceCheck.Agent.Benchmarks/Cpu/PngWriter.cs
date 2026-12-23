using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace DeviceCheck.Agent.Benchmarks.Cpu;

/// <summary>Minimal PNG encoder for the test picture: 8-bit RGB, "Sub" row filter, fast deflate.</summary>
public static class PngWriter
{
    private static readonly uint[] Crc = MakeCrc();

    public static byte[] Encode(int width, int height, byte[] rgb)
    {
        using var ms = new MemoryStream(width * height + 1024);
        ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // colour type: truecolour
        Chunk(ms, "IHDR", ihdr);

        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            int stride = width * 3;
            var row = new byte[stride + 1];
            row[0] = 1; // Sub: each byte minus the byte one pixel to the left — gradients compress well
            for (int y = 0; y < height; y++)
            {
                int o = y * stride;
                for (int i = 0; i < stride; i++)
                    row[i + 1] = (byte)(rgb[o + i] - (i >= 3 ? rgb[o + i - 3] : 0));
                z.Write(row);
            }
        }
        Chunk(ms, "IDAT", raw.ToArray());
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint c = 0xFFFFFFFF;
        foreach (var b in t) c = Crc[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (var b in data) c = Crc[(c ^ b) & 0xFF] ^ (c >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(len, c ^ 0xFFFFFFFF);
        s.Write(len);
    }

    private static uint[] MakeCrc()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
