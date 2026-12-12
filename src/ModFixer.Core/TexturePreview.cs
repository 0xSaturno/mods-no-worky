using System.Text;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace ModFixer.Core;

/// <summary>
/// A small picture of a packed texture, to tell whether two of them look alike. Made from its largest size: the small ones the game
/// ships are sharpened, so they differ from a copy's. No mappings needed.
/// </summary>
public sealed class TexturePreview
{
    /// <summary>An untouched copy of a game texture, packed again by a mod maker, differs by 0 or 1.</summary>
    public const int Same = 2;
    /// <summary>Softer wrinkles, a weave on tights. The smallest edit meant to be seen (make-up, a recoloured leg) is at 14 or more.</summary>
    public const int Subtle = 10;

    private const int Size = 64, Tile = 4, StripHeight = 256;
    private const uint InlinePayload = 0x40, OptionalPayload = 0x800; // EBulkDataFlags

    private readonly float[] _pixels = new float[Size * Size * 4];
    private int _channels;

    /// <param name="bulk">Reads what the package keeps beside it.</param>
    /// <returns>Null for a texture stored in a way this doesn't know.</returns>
    public static TexturePreview? Read(byte[] package, Func<byte[]?> bulk)
    {
        try
        {
            return Decode(package, bulk);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) // made by many tools; then it just can't be compared
        {
            return null;
        }
    }

    /// <summary>The difference (0-255) of the spot that differs most, so one changed detail on a big texture counts.</summary>
    public int DifferenceFrom(TexturePreview other)
    {
        var channels = Math.Min(_channels, other._channels);
        var worst = 0f;
        for (var top = 0; top < Size; top += Tile)
        for (var left = 0; left < Size; left += Tile)
        for (var c = 0; c < channels; c++)
        {
            var sum = 0f;
            for (var y = top; y < top + Tile; y++)
            for (var x = left; x < left + Tile; x++)
                sum += Math.Abs(_pixels[(y * Size + x) * 4 + c] - other._pixels[(y * Size + x) * 4 + c]);
            worst = Math.Max(worst, sum / (Tile * Tile));
        }
        return (int) MathF.Round(worst);
    }

    private static TexturePreview? Decode(byte[] package, Func<byte[]?> bulk)
    {
        var header = ZenPatcher.ReadHeader(package);
        var start = (int) header.Summary.HeaderSize;

        // FTexturePlatformData: width, height, flags, pixel format (length and text), first mip, mip count.
        var at = package.AsSpan(start).IndexOf("PF_"u8);
        if (at < 0) return null;
        at += start;
        var length = BitConverter.ToInt32(package, at - 4);
        var (width, height) = (BitConverter.ToInt32(package, at - 16), BitConverter.ToInt32(package, at - 12));
        (CompressionFormat Format, int BlockSize, int Channels)? known = Encoding.ASCII.GetString(package, at, length - 1) switch
        {
            "PF_DXT1" => (CompressionFormat.Bc1, 8, 4),
            "PF_DXT5" => (CompressionFormat.Bc3, 16, 4),
            "PF_BC4" => (CompressionFormat.Bc4, 8, 1),
            "PF_BC5" => (CompressionFormat.Bc5, 16, 2),
            "PF_BC7" => (CompressionFormat.Bc7, 16, 4),
            _ => null
        };
        if (known is not var (format, blockSize, channels)) return null;
        var first = BitConverter.ToInt32(package, at + length);

        // The very largest size can be optional, and then lives in yet another place. Some mods forgot to pack all but the small ones.
        var beside = bulk();
        var mip = header.BulkData.Select((data, i) => (Data: data, Width: Math.Max(1, width >> first + i), Height: Math.Max(1, height >> first + i)))
            .Where(m => (m.Data.Flags & OptionalPayload) == 0 && (beside is not null || (m.Data.Flags & InlinePayload) != 0) && m.Data.SerialSize == (long) ((m.Width + 3) / 4) * ((m.Height + 3) / 4) * blockSize).FirstOrDefault();
        if (mip.Data is null) return null;
        var (source, offset) = (mip.Data.Flags & InlinePayload) != 0 ? (package, start + mip.Data.SerialOffset) : (beside!, mip.Data.SerialOffset);
        if (mip.Width < Size || mip.Height < Size) return null;

        // A strip at a time: a whole 4096 texture unpacks to 64 MB.
        var preview = new TexturePreview { _channels = channels };
        var counts = new int[Size * Size];
        var decoder = new BcDecoder();
        var rowBytes = (mip.Width + 3) / 4 * blockSize;
        for (var top = 0; top < mip.Height; top += StripHeight)
        {
            var rows = Math.Min(StripHeight, mip.Height - top);
            var pixels = decoder.DecodeRaw(source.AsSpan((int) offset + top / 4 * rowBytes, (rows + 3) / 4 * rowBytes).ToArray(), mip.Width, rows, format);
            for (var i = 0; i < pixels.Length; i++)
            {
                var cell = (top + i / mip.Width) * Size / mip.Height * Size + i % mip.Width * Size / mip.Width;
                var sums = preview._pixels.AsSpan(cell * 4, 4);
                sums[0] += pixels[i].r;
                sums[1] += pixels[i].g;
                sums[2] += pixels[i].b;
                sums[3] += pixels[i].a;
                counts[cell]++;
            }
        }
        for (var i = 0; i < preview._pixels.Length; i++) preview._pixels[i] /= counts[i / 4];
        return preview;
    }
}
