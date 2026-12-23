using System.Buffers.Binary;
using Dotto.Ai.Images;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Pins the decode-free sniff and header read: what counts as an image, where dimensions come
/// from, and which containers are animated.
/// </summary>
public class ImageProbeTests
{
    [Test]
    public void Png_ReportsDimensions() =>
        ImageProbe.Probe(Png(800, 600)).ShouldBe(new ImageInfo(ImageFormat.Png, 800, 600, false, 1));

    [Test]
    public void Png_WithActlChunk_IsAnimated() =>
        ImageProbe.Probe(Png(10, 10, frames: 12)).Animated.ShouldBeTrue();

    [Test]
    public void Jpeg_ReportsDimensionsFromTheFrameHeader() =>
        ImageProbe.Probe(Jpeg(1920, 1080)).ShouldBe(new ImageInfo(ImageFormat.Jpeg, 1920, 1080, false, 1));

    [TestCase(1, 1)]
    [TestCase(1024, 768)]
    public void Gif_ReportsDimensions(int width, int height) =>
        ImageProbe.Probe(Gif(width, height, frames: 1, flags: 0))
            .ShouldBe(new ImageInfo(ImageFormat.Gif, width, height, false, 1));

    [Test]
    public void AnimatedGif_IsAnimated() =>
        ImageProbe.Probe(Gif(64, 64, frames: 3, flags: 0)).Animated.ShouldBeTrue();

    [Test]
    public void Gif_WithGlobalColourTable_StillFindsTheFrames()
    {
        var info = ImageProbe.Probe(Gif(64, 64, frames: 2, flags: 0x81));

        info.Animated.ShouldBeTrue();
        info.Width.ShouldBe(64);
    }

    [Test]
    public void WebP_Extended_ReportsDimensionsAndAnimation() =>
        ImageProbe.Probe(WebP(400, 300, animated: true))
            .ShouldBe(new ImageInfo(ImageFormat.WebP, 400, 300, true, 0));

    [Test]
    public void WebP_Lossless_ReportsDimensions() =>
        ImageProbe.Probe(WebPLossless(120, 90))
            .ShouldBe(new ImageInfo(ImageFormat.WebP, 120, 90, false, 1));

    [Test]
    public void Html_IsNotAnImage()
    {
        ImageProbe.Sniff("<!DOCTYPE html><html></html>"u8).ShouldBeNull();
        Should.Throw<ImageFormatException>(() => ImageProbe.Probe("<!DOCTYPE html>"u8.ToArray()));
    }

    [Test]
    public void Svg_IsNotAnImage()
    {
        Should.Throw<ImageFormatException>(() => ImageProbe.Probe(
            "<svg xmlns=\"http://www.w3.org/2000/svg\"><rect width=\"1\" height=\"1\"/></svg>"u8.ToArray()));
    }

    [Test]
    public void EmptyInput_IsNotAnImage() =>
        Should.Throw<ImageFormatException>(() => ImageProbe.Probe([]));

    [Test]
    public void TruncatedPngHeader_IsRejected() =>
        Should.Throw<ImageFormatException>(() => ImageProbe.Probe(Png(10, 10)[..20]));

    [Test]
    public void TruncatedJpegWithoutFrameHeader_IsRejected() =>
        Should.Throw<ImageFormatException>(() => ImageProbe.Probe(Jpeg(10, 10)[..12]));

    [Test]
    public void TruncatedGifHeader_IsRejected() =>
        Should.Throw<ImageFormatException>(() => ImageProbe.Probe(Gif(10, 10, 1, 0)[..8]));

    [Test]
    public void MediaTypes_FollowTheSniffedFormat()
    {
        ImageFormat.Png.MediaType().ShouldBe("image/png");
        ImageFormat.Jpeg.MediaType().ShouldBe("image/jpeg");
        ImageFormat.WebP.MediaType().ShouldBe("image/webp");
        ImageFormat.Gif.MediaType().ShouldBe("image/gif");
    }

    internal static byte[] Png(int width, int height, int frames = 0)
    {
        var bytes = new List<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // colour type: RGBA
        bytes.AddRange(Chunk("IHDR", ihdr));

        if (frames > 0)
        {
            var actl = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(actl, frames);
            bytes.AddRange(Chunk("acTL", actl));
        }

        bytes.AddRange(Chunk("IDAT", [0x78, 0x9C, 0x63, 0x00, 0x00]));
        bytes.AddRange(Chunk("IEND", []));
        return [.. bytes];
    }

    private static IEnumerable<byte> Chunk(string type, byte[] payload)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, payload.Length);
        return length
            .Concat(type.Select(c => (byte)c))
            .Concat(payload)
            .Concat(new byte[4]);
    }

    internal static byte[] Jpeg(int width, int height)
    {
        return
        [
            0xFF, 0xD8,                                     // SOI
            0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00,             // APP0, empty
            0xFF, 0xC0, 0x00, 0x11, 0x08,                   // SOF0, length 17, precision 8
            (byte)(height >> 8), (byte)height,
            (byte)(width >> 8), (byte)width,
            0x03, 0x01, 0x11, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
            0xFF, 0xD9                                      // EOI
        ];
    }

    internal static byte[] Gif(int width, int height, int frames, byte flags)
    {
        var bytes = new List<byte>("GIF89a"u8.ToArray());
        bytes.AddRange(LittleEndian16(width));
        bytes.AddRange(LittleEndian16(height));
        bytes.Add(flags);            // global colour table flag + size
        bytes.Add(0);                // background colour index
        bytes.Add(0);                // pixel aspect ratio

        if ((flags & 0x80) != 0)
        {
            var tableEntries = 1 << ((flags & 0x07) + 1);
            bytes.AddRange(new byte[tableEntries * 3]);
        }

        // NETSCAPE looping extension, as a real animated GIF carries it.
        bytes.AddRange([0x21, 0xFF, 0x0B, .. "NETSCAPE2.0"u8.ToArray(), 0x03, 0x01, 0x00, 0x00, 0x00]);

        for (var frame = 0; frame < frames; frame++)
        {
            bytes.AddRange([0x21, 0xF9, 0x04, 0x00, 0x0A, 0x00, 0x00, 0x00]); // graphic control
            bytes.Add(0x2C);                                                 // image descriptor
            bytes.AddRange(LittleEndian16(0));
            bytes.AddRange(LittleEndian16(0));
            bytes.AddRange(LittleEndian16(width));
            bytes.AddRange(LittleEndian16(height));
            bytes.Add(0);                                                    // no local table
            bytes.AddRange([0x02, 0x00, 0x00, 0x00]);                        // LZW block, then the terminator
        }

        bytes.Add(0x3B); // trailer
        return [.. bytes];
    }

    internal static byte[] WebP(int width, int height, bool animated)
    {
        var vp8x = new byte[10];
        vp8x[0] = animated ? (byte)0x02 : (byte)0x00;
        vp8x[4] = (byte)((width - 1) & 0xFF);
        vp8x[5] = (byte)(((width - 1) >> 8) & 0xFF);
        vp8x[6] = (byte)(((width - 1) >> 16) & 0xFF);
        vp8x[7] = (byte)((height - 1) & 0xFF);
        vp8x[8] = (byte)(((height - 1) >> 8) & 0xFF);
        vp8x[9] = (byte)(((height - 1) >> 16) & 0xFF);

        var chunk = new List<byte>("VP8X"u8.ToArray());
        chunk.AddRange(LittleEndian32(vp8x.Length));
        chunk.AddRange(vp8x);
        if ((vp8x.Length & 1) != 0)
            chunk.Add(0);

        var bytes = new List<byte>("RIFF"u8.ToArray());
        bytes.AddRange(LittleEndian32(chunk.Count + 4));
        bytes.AddRange("WEBP"u8.ToArray());
        bytes.AddRange(chunk);
        return [.. bytes];
    }

    internal static byte[] WebPLossless(int width, int height)
    {
        var payload = new List<byte> { 0x2F };
        var bits = (uint)((width - 1) & 0x3FFF) | ((uint)((height - 1) & 0x3FFF) << 14);
        payload.AddRange(LittleEndian32((int)bits));

        var chunk = new List<byte>("VP8L"u8.ToArray());
        chunk.AddRange(LittleEndian32(payload.Count));
        chunk.AddRange(payload);
        if ((payload.Count & 1) != 0)
            chunk.Add(0);

        var bytes = new List<byte>("RIFF"u8.ToArray());
        bytes.AddRange(LittleEndian32(chunk.Count + 4));
        bytes.AddRange("WEBP"u8.ToArray());
        bytes.AddRange(chunk);
        return [.. bytes];
    }

    private static byte[] LittleEndian16(int value) => [(byte)value, (byte)(value >> 8)];

    private static byte[] LittleEndian32(int value) =>
        [(byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)];
}
