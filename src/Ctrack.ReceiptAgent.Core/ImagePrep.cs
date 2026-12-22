using OpenCvSharp;

namespace Ctrack.ReceiptAgent;

/// <summary>The picture for the model, and the fiscal code if the photo shows a valid one.</summary>
public sealed record PreparedPhoto(byte[] Jpeg, FiscalCode? Code);

/// <summary>Steps that can be left out, to measure what each is worth (tests/Ctrack.ReceiptBench).</summary>
[Flags]
public enum PrepSteps { None = 0, FindReceipt = 1, EvenLighting = 2, All = FindReceipt | EvenLighting }

/// <summary>
/// Turns an uploaded photo into what the model reads best: the receipt alone, straight, evenly lit, at most N pixels on
/// the long side, JPEG. The fiscal code is read before anything is shrunk.
/// </summary>
public static class ImagePrep
{
    /// <summary>Largest accepted photo: 100 megapixels (a phone photo is 12-50). It bounds the decoder's memory too.</summary>
    public const long MaxPixels = 100_000_000;

    public static PreparedPhoto Prepare(byte[] input, string contentType, int maxSide, PrepSteps steps = PrepSteps.All)
    {
        if (contentType == "application/pdf")
            throw new NotSupportedException("PDF receipts are not supported by the local agent yet; upload a photo instead.");
        if (contentType == "image/heif")
            throw new NotSupportedException("HEIF/HEIC photos are not supported by the local agent; set the phone camera to JPEG (\"Most Compatible\").");

        using var photo = Decode(input);
        using var receipt = steps.HasFlag(PrepSteps.FindReceipt) ? ReceiptStraightener.Straighten(photo) : null;
        var code = FiscalCodeReader.Read(photo, receipt);
        using var even = steps.HasFlag(PrepSteps.EvenLighting) ? Lighting.Even(receipt ?? photo) : null;
        using var shrunk = Shrink(even ?? receipt ?? photo, maxSide);
        return new PreparedPhoto(shrunk.ToBytes(".jpg", new ImageEncodingParam(ImwriteFlags.JpegQuality, 88)), code);
    }

    /// <summary>Upright and in colour. Photos come from other people's phones (shared agents): refuse decompression bombs before decoding.</summary>
    private static Mat Decode(byte[] input)
    {
        var (width, height) = ImageHeader.ReadSize(input);
        if (width == 0 || height == 0) throw new FormatException("The photo is damaged and could not be opened.");
        if (width > MaxPixels / height)
            throw new NotSupportedException($"The photo is too large ({width}×{height} pixels); receipts need at most {MaxPixels / 1_000_000} megapixels.");
        Mat? photo = null;
        try { photo = Cv2.ImDecode(input, ImreadModes.Color); } // applies the EXIF orientation
        catch (OpenCVException) { }
        if (photo is not null && !photo.Empty()) return photo;
        photo?.Dispose();
        throw new FormatException("The photo is damaged and could not be opened.");
    }

    /// <summary>One scale for both sides, and never larger.</summary>
    private static Mat Shrink(Mat image, int maxSide)
    {
        var scale = Math.Min(1, (double)maxSide / Math.Max(image.Width, image.Height));
        var result = new Mat();
        Cv2.Resize(image, result, new Size(Math.Max(1, (int)Math.Round(image.Width * scale)), Math.Max(1, (int)Math.Round(image.Height * scale))),
            0, 0, InterpolationFlags.Area);
        return result;
    }
}
