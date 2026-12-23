using System.Buffers.Binary;

namespace Dotto.Ai.Images;

/// <summary>The raster formats the assistant accepts. Anything else is refused.</summary>
public enum ImageFormat
{
    Png,
    Jpeg,
    WebP,
    Gif
}

public static class ImageFormatExtensions
{
    /// <summary>The MIME type sent with the image, chosen by the sniffed bytes rather than the URL.</summary>
    public static string MediaType(this ImageFormat format) => format switch
    {
        ImageFormat.Png => "image/png",
        ImageFormat.Jpeg => "image/jpeg",
        ImageFormat.WebP => "image/webp",
        ImageFormat.Gif => "image/gif",
        _ => "application/octet-stream"
    };
}

/// <summary>
/// What the bytes themselves say about an image, read without decoding it: the sniffed format, the
/// dimensions from the container header, and whether there is more than one frame.
/// </summary>
public sealed record ImageInfo(ImageFormat Format, int Width, int Height, bool Animated, int FrameCount)
{
    public long Pixels => (long)Width * Height;
}

/// <summary>Raised when bytes are not a raster image this pipeline understands.</summary>
public sealed class ImageFormatException(string message) : Exception(message);

public static class ImageProbe
{
    private const int MaxFramesWalk = 100_000;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] Gif87 = "GIF87a"u8.ToArray();
    private static readonly byte[] Gif89 = "GIF89a"u8.ToArray();

    /// <summary>
    /// The format from the magic bytes. The declared content type is never trusted: a hostile
    /// server can name anything at all, so the sniffed format decides both acceptance and the media
    /// type handed to the provider.
    /// </summary>
    public static ImageFormat? Sniff(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[..8].SequenceEqual(PngSignature))
            return ImageFormat.Png;

        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return ImageFormat.Jpeg;

        if (head.Length >= 12 && IsWebP(head[..12]))
            return ImageFormat.WebP;

        if (head.Length >= 6 && (head[..6].SequenceEqual(Gif87) || head[..6].SequenceEqual(Gif89)))
            return ImageFormat.Gif;

        return null;
    }

    /// <summary>
    /// Sniffs and reads the header. Throws <see cref="ImageFormatException"/> for anything that is
    /// not PNG, JPEG, WebP or GIF, and for a header too broken to report dimensions.
    /// </summary>
    public static ImageInfo Probe(ReadOnlySpan<byte> bytes)
    {
        var format = Sniff(bytes) ?? throw new ImageFormatException(
            "the file is not a PNG, JPEG, WebP or GIF image");

        return format switch
        {
            ImageFormat.Png => ProbePng(bytes),
            ImageFormat.Jpeg => ProbeJpeg(bytes),
            ImageFormat.WebP => ProbeWebP(bytes),
            ImageFormat.Gif => ProbeGif(bytes),
            _ => throw new ImageFormatException("the file is not a PNG, JPEG, WebP or GIF image")
        };
    }

    private static bool IsWebP(ReadOnlySpan<byte> head) =>
        head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8);

    private static ImageInfo ProbePng(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24 || !data[12..16].SequenceEqual("IHDR"u8))
            throw new ImageFormatException("the PNG header is truncated");

        var width = BinaryPrimitives.ReadInt32BigEndian(data[16..20]);
        var height = BinaryPrimitives.ReadInt32BigEndian(data[20..24]);

        // APNG is the one PNG that can be animated. Its acTL chunk must precede the first IDAT.
        var frames = 1;
        var offset = 8;
        for (var chunks = 0; chunks < 4096 && offset + 8 <= data.Length; chunks++)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(data[offset..(offset + 4)]);
            var type = data[(offset + 4)..(offset + 8)];
            if (length < 0 || offset + 12 + length > data.Length)
                break;

            if (type.SequenceEqual("acTL"u8) && length >= 8)
            {
                frames = BinaryPrimitives.ReadInt32BigEndian(data[(offset + 8)..(offset + 12)]);
                break;
            }

            if (type.SequenceEqual("IDAT"u8))
                break;

            offset += 12 + length;
        }

        return new ImageInfo(ImageFormat.Png, width, height, frames > 1, Math.Max(frames, 1));
    }

    private static ImageInfo ProbeJpeg(ReadOnlySpan<byte> data)
    {
        var offset = 2;
        while (offset + 4 <= data.Length)
        {
            if (data[offset] != 0xFF)
                break;

            // Markers may be preceded by any number of 0xFF fill bytes.
            while (offset < data.Length && data[offset] == 0xFF)
                offset++;

            if (offset >= data.Length)
                break;

            var marker = data[offset++];

            // Standalone markers carry no length field.
            if (marker is 0xD8 or 0xD9 or 0x01 || marker is >= 0xD0 and <= 0xD7)
                continue;

            if (offset + 2 > data.Length)
                break;

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[offset..(offset + 2)]);

            // SOF0-SOF15 minus the non-frame markers (DHT, JPG, DAC).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (offset + 7 > data.Length)
                    break;

                var height = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 3)..(offset + 5)]);
                var width = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 5)..(offset + 7)]);
                return new ImageInfo(ImageFormat.Jpeg, width, height, false, 1);
            }

            if (length < 2)
                break;

            offset += length;
        }

        throw new ImageFormatException("the JPEG header is truncated");
    }

    private static ImageInfo ProbeWebP(ReadOnlySpan<byte> data)
    {
        var offset = 12;
        while (offset + 8 <= data.Length)
        {
            var fourCc = data[offset..(offset + 4)];
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[(offset + 4)..(offset + 8)]);
            if (length < 0)
                break;

            var payload = offset + 8;
            if (payload > data.Length)
                break;

            if (fourCc.SequenceEqual("VP8X"u8) && length >= 10 && data.Length >= payload + 10)
            {
                var flags = data[payload];
                var width = 1 + (data[payload + 4] | (data[payload + 5] << 8) | (data[payload + 6] << 16));
                var height = 1 + (data[payload + 7] | (data[payload + 8] << 8) | (data[payload + 9] << 16));
                var animated = (flags & 0x02) != 0;
                return new ImageInfo(ImageFormat.WebP, width, height, animated, animated ? 0 : 1);
            }

            if (fourCc.SequenceEqual("VP8 "u8) && length >= 10 && data.Length >= payload + 10)
            {
                var (width, height) = ReadVp8Dimensions(data[(payload + 6)..]);
                return new ImageInfo(ImageFormat.WebP, width, height, false, 1);
            }

            if (fourCc.SequenceEqual("VP8L"u8) && length >= 5 && data.Length >= payload + 5)
            {
                var (width, height) = ReadVp8lDimensions(data[payload..]);
                return new ImageInfo(ImageFormat.WebP, width, height, false, 1);
            }

            offset = payload + length + (length & 1);
        }

        throw new ImageFormatException("the WebP header is truncated");
    }

    private static (int Width, int Height) ReadVp8Dimensions(ReadOnlySpan<byte> frameHeader)
    {
        // 3-byte frame tag, then the 9D 01 2A start code, then 14-bit width and height.
        if (frameHeader.Length < 7
            || frameHeader[0] != 0x9D || frameHeader[1] != 0x01 || frameHeader[2] != 0x2A)
        {
            throw new ImageFormatException("the WebP frame header is invalid");
        }

        var bits = (uint)(frameHeader[3] | (frameHeader[4] << 8) | (frameHeader[5] << 16) | (frameHeader[6] << 24));
        return ((int)(bits & 0x3FFF), (int)((bits >> 16) & 0x3FFF));
    }

    private static (int Width, int Height) ReadVp8lDimensions(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 5 || payload[0] != 0x2F)
            throw new ImageFormatException("the WebP lossless header is invalid");

        var bits = (uint)(payload[1] | (payload[2] << 8) | (payload[3] << 16) | (payload[4] << 24));
        return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
    }

    private static ImageInfo ProbeGif(ReadOnlySpan<byte> data)
    {
        if (data.Length < 13)
            throw new ImageFormatException("the GIF header is truncated");

        var width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..10]);

        var frames = CountGifFrames(data);
        return new ImageInfo(ImageFormat.Gif, width, height, frames > 1, frames);
    }

    /// <summary>
    /// Walks the block structure: the colour table, then each extension or image descriptor with
    /// its sub-blocks. Counting image descriptors is the only way to tell a still GIF from an
    /// animated one, and it never decompresses anything.
    /// </summary>
    private static int CountGifFrames(ReadOnlySpan<byte> data)
    {
        var packed = data[10];
        var offset = 13;

        if ((packed & 0x80) != 0)
            offset += 3 * (1 << ((packed & 0x07) + 1));

        var frames = 0;
        for (var steps = 0; steps < MaxFramesWalk && offset < data.Length; steps++)
        {
            switch (data[offset])
            {
                case 0x2C: // image descriptor
                {
                    if (offset + 10 > data.Length)
                        return Math.Max(frames, 1);

                    frames++;
                    var local = data[offset + 9];
                    offset += 10;
                    if ((local & 0x80) != 0)
                        offset += 3 * (1 << ((local & 0x07) + 1));

                    offset = SkipGifSubBlocks(data, offset);
                    if (frames > 1)
                        return frames;
                    break;
                }
                case 0x21: // extension: label, then sub-blocks
                    offset = SkipGifSubBlocks(data, offset + 2);
                    break;
                case 0x3B: // trailer
                    return Math.Max(frames, 1);
                default:
                    // Trailing garbage after the data: stop rather than guess.
                    return Math.Max(frames, 1);
            }
        }

        return Math.Max(frames, 1);
    }

    private static int SkipGifSubBlocks(ReadOnlySpan<byte> data, int offset)
    {
        while (offset < data.Length)
        {
            var size = data[offset++];
            if (size == 0)
                return offset;

            offset += size;
        }

        return offset;
    }
}
