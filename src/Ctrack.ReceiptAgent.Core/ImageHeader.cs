using System.Buffers.Binary;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// Reads a picture's size from its header without decoding it. Photos come from other people's phones (shared agents):
/// a small file can claim a size that would exhaust this computer's memory.
/// </summary>
public static class ImageHeader
{
    /// <summary>Width and height as stored (before turning upright). Throws FormatException for anything but JPEG, PNG and TIFF.</summary>
    public static (long Width, long Height) ReadSize(ReadOnlySpan<byte> file)
    {
        try
        {
            if (file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return Jpeg(file);
            if (file.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
                return (BinaryPrimitives.ReadUInt32BigEndian(file[16..]), BinaryPrimitives.ReadUInt32BigEndian(file[20..]));
            if (file.StartsWith("II*\0"u8) || file.StartsWith("MM\0*"u8)) return Tiff(file, bigEndian: file[0] == 'M');
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException) { } // cut off
        throw new FormatException("The file is not a JPEG, PNG or TIFF photo, or it is damaged.");
    }

    private static (long, long) Jpeg(ReadOnlySpan<byte> file)
    {
        for (var at = 2; ;)
        {
            if (file[at..][0] != 0xFF) throw new FormatException("The JPEG photo is damaged.");
            var marker = file[(at + 1)..][0];
            if (marker == 0xFF) { at++; continue; }                                // padding
            if (marker is 0x01 or (>= 0xD0 and <= 0xD8)) { at += 2; continue; }    // no content
            // Start of frame: C0 to CF without the tables C4, C8 and CC.
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return (BinaryPrimitives.ReadUInt16BigEndian(file[(at + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(file[(at + 5)..]));
            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(file[(at + 2)..]);
        }
    }

    private static (long, long) Tiff(ReadOnlySpan<byte> file, bool bigEndian)
    {
        const int width = 256, height = 257;
        long w = 0, h = 0;
        var directory = file[checked((int)Math.Min(U32(file[4..], bigEndian), int.MaxValue))..];
        for (var i = U16(directory, bigEndian); i > 0; i--)
        {
            var entry = directory.Slice(2 + (i - 1) * 12, 12);
            var tag = U16(entry, bigEndian);
            if (tag is not (width or height)) continue;
            // One 16-bit (type 3) or 32-bit (4) value stands here itself. Decoders take other types too, but for those this
            // can be the place in the file where the real size is (64 bits, type 16). Named twice: the larger one counts.
            if (U32(entry[4..], bigEndian) != 1) throw new FormatException("The TIFF photo has an unusual size field.");
            long value = U16(entry[2..], bigEndian) switch
            {
                3 => U16(entry[8..], bigEndian),
                4 => U32(entry[8..], bigEndian),
                _ => throw new FormatException("The TIFF photo has an unusual size field."),
            };
            if (tag == width) w = Math.Max(w, value); else h = Math.Max(h, value);
        }
        return (w, h);

        static ushort U16(ReadOnlySpan<byte> b, bool big) => big ? BinaryPrimitives.ReadUInt16BigEndian(b) : BinaryPrimitives.ReadUInt16LittleEndian(b);
        static uint U32(ReadOnlySpan<byte> b, bool big) => big ? BinaryPrimitives.ReadUInt32BigEndian(b) : BinaryPrimitives.ReadUInt32LittleEndian(b);
    }
}
