using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>png framing: signature, chunk crcs, ihdr fields and pixel round trip of the cropped region.</summary>
public class PngEncoderTests
{
    /// <summary>a frame whose every byte encodes its position, so crops are checkable.</summary>
    private static RawFrame Frame(int w, int h, int channels)
    {
        var px = new byte[w * h * channels];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                for (var c = 0; c < channels; c++)
                    px[(y * w + x) * channels + c] = (byte)(x * 7 + y * 13 + c * 31);
        return new RawFrame(w, h, channels, px);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Encode_writes_a_valid_png_of_the_crop(int channels)
    {
        var frame = Frame(20, 10, channels);
        var rect = new PixelRect(3, 2, 9, 5);
        var png = PngEncoder.Encode(frame, rect);

        var chunks = TestPng.Chunks(png);
        Assert.Equal(["IHDR", "IDAT", "IEND"], chunks.Select(c => c.Type).Distinct().ToArray());
        var ihdr = chunks[0].Data;
        Assert.Equal(9, BinaryPrimitives.ReadInt32BigEndian(ihdr.AsSpan(0)));
        Assert.Equal(5, BinaryPrimitives.ReadInt32BigEndian(ihdr.AsSpan(4)));
        Assert.Equal(8, ihdr[8]);                       // bit depth
        Assert.Equal(channels == 4 ? 6 : 2, ihdr[9]);   // rgba or rgb
        Assert.Equal(new byte[] { 0, 0, 0 }, ihdr[10..13]);

        var pixels = TestPng.DecodePixels(png, out var w, out var h, out var ch);
        Assert.Equal((9, 5, channels), (w, h, ch));
        for (var y = 0; y < 5; y++)
            for (var x = 0; x < 9; x++)
                for (var c = 0; c < channels; c++)
                    Assert.Equal(frame.Pixels[((y + 2) * 20 + x + 3) * channels + c], pixels[(y * 9 + x) * channels + c]);
    }

    [Fact]
    public void Encode_full_frame_round_trips()
    {
        var frame = Frame(7, 3, 4);
        var px = TestPng.DecodePixels(PngEncoder.Encode(frame, new PixelRect(0, 0, 7, 3)), out _, out _, out _);
        Assert.Equal(frame.Pixels, px);
    }

    [Fact]
    public void TryReadSize_reads_ihdr_dimensions()
    {
        var png = PngEncoder.Encode(Frame(4, 6, 3), new PixelRect(1, 1, 2, 3));
        Assert.True(PngEncoder.TryReadSize(png, out var w, out var h));
        Assert.Equal((2, 3), (w, h));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47 })]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0 })]
    public void TryReadSize_rejects_non_png(byte[] data)
    {
        Assert.False(PngEncoder.TryReadSize(data, out _, out _));
    }

    [Fact]
    public void Encode_rejects_inconsistent_frames_and_rects()
    {
        Assert.Throws<ArgumentException>(() => PngEncoder.Encode(new RawFrame(2, 2, 4, new byte[15]), new PixelRect(0, 0, 2, 2)));
        Assert.Throws<ArgumentException>(() => PngEncoder.Encode(new RawFrame(2, 2, 2, new byte[8]), new PixelRect(0, 0, 2, 2)));
        Assert.Throws<ArgumentException>(() => PngEncoder.Encode(Frame(2, 2, 4), new PixelRect(1, 1, 2, 2)));
        Assert.Throws<ArgumentException>(() => PngEncoder.Encode(Frame(2, 2, 4), new PixelRect(0, 0, 0, 1)));
    }
}

/// <summary>minimal png reader for tests: verifies crcs and undoes the five standard row filters.</summary>
internal static class TestPng
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>splits a png into chunks, asserting the signature and every crc.</summary>
    public static List<(string Type, byte[] Data)> Chunks(byte[] png)
    {
        Assert.Equal(Signature, png[..8]);
        var list = new List<(string, byte[])>();
        var at = 8;
        while (at < png.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            var type = Encoding.ASCII.GetString(png, at + 4, 4);
            var data = png[(at + 8)..(at + 8 + len)];
            var crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + len));
            Assert.Equal(Crc(png.AsSpan(at + 4, 4 + len)), crc);
            list.Add((type, data));
            at += 12 + len;
        }
        Assert.Equal("IEND", list[^1].Item1);
        return list;
    }

    /// <summary>decodes 8-bit rgb or rgba, non-interlaced.</summary>
    public static byte[] DecodePixels(byte[] png, out int w, out int h, out int channels)
    {
        var chunks = Chunks(png);
        var ihdr = chunks[0].Data;
        w = BinaryPrimitives.ReadInt32BigEndian(ihdr.AsSpan(0));
        h = BinaryPrimitives.ReadInt32BigEndian(ihdr.AsSpan(4));
        channels = ihdr[9] == 6 ? 4 : 3;
        using var zs = new ZLibStream(new MemoryStream(chunks.Where(c => c.Type == "IDAT").SelectMany(c => c.Data).ToArray()), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zs.CopyTo(raw);
        var data = raw.ToArray();
        var stride = w * channels;
        Assert.Equal(h * (stride + 1), data.Length);
        var outPx = new byte[h * stride];
        for (var y = 0; y < h; y++)
        {
            var filter = data[y * (stride + 1)];
            for (var i = 0; i < stride; i++)
            {
                int a = i >= channels ? outPx[y * stride + i - channels] : 0;
                int b = y > 0 ? outPx[(y - 1) * stride + i] : 0;
                int c = i >= channels && y > 0 ? outPx[(y - 1) * stride + i - channels] : 0;
                int x = data[y * (stride + 1) + 1 + i];
                int pred = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => throw new InvalidDataException($"bad filter {filter}"),
                };
                outPx[y * stride + i] = (byte)(x + pred);
            }
        }
        return outPx;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var t in data)
        {
            crc ^= t;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }
}
