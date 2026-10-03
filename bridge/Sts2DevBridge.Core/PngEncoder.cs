using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Sts2DevBridge.Core;

/// <summary>
/// Minimal png writer (8-bit rgb/rgba, non-interlaced, sub filter, zlib) so encoding runs off the main thread in
/// plain .net with no godot image calls, and is unit-tested. Also reads ihdr sizes for the server's checks.
/// </summary>
public static class PngEncoder
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>Encodes <paramref name="rect"/> of <paramref name="frame"/>.</summary>
    /// <exception cref="ArgumentException">Frame buffer size or channel count is inconsistent, or rect is outside the frame.</exception>
    public static byte[] Encode(RawFrame frame, PixelRect rect)
    {
        if (frame.Channels is not (3 or 4)) throw new ArgumentException("channels must be 3 or 4", nameof(frame));
        if (frame.Width <= 0 || frame.Height <= 0 || (long)frame.Width * frame.Height * frame.Channels != frame.Pixels.LongLength)
            throw new ArgumentException("pixel buffer does not match width * height * channels", nameof(frame));
        if (rect.W <= 0 || rect.H <= 0 || rect.X < 0 || rect.Y < 0 || (long)rect.X + rect.W > frame.Width || (long)rect.Y + rect.H > frame.Height)
            throw new ArgumentException("rect is outside the frame", nameof(rect));

        var bpp = frame.Channels;
        var stride = rect.W * bpp;
        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
        {
            // sub filter: each byte minus the same channel of the pixel to its left; cheap and compresses ui well
            var row = new byte[stride + 1];
            row[0] = 1;
            for (var y = 0; y < rect.H; y++)
            {
                var src = frame.Pixels.AsSpan(((rect.Y + y) * frame.Width + rect.X) * bpp, stride);
                for (var i = 0; i < stride; i++) row[i + 1] = (byte)(src[i] - (i >= bpp ? src[i - bpp] : 0));
                z.Write(row);
            }
        }

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, rect.W);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), rect.H);
        ihdr[8] = 8;
        ihdr[9] = (byte)(bpp == 4 ? 6 : 2);

        using var png = new MemoryStream();
        png.Write(Signature);
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", idat.GetBuffer().AsSpan(0, (int)idat.Length));
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>Reads width and height from a png's ihdr; false for anything that is not a png header.</summary>
    public static bool TryReadSize(ReadOnlySpan<byte> png, out int width, out int height)
    {
        width = height = 0;
        if (png.Length < 33 || !png[..8].SequenceEqual(Signature)) return false;
        if (BinaryPrimitives.ReadInt32BigEndian(png[8..]) != 13 || !png.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(png[16..]);
        height = BinaryPrimitives.ReadInt32BigEndian(png[20..]);
        return width > 0 && height > 0;
    }

    private static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, data.Length);
        s.Write(four);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFFu, typeBytes), data) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(four, crc);
        s.Write(four);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
