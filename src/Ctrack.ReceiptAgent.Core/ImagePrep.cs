using OpenCvSharp;

namespace Ctrack.ReceiptAgent;

/// <summary>The picture for the model, and the fiscal code if the photo shows a valid one.</summary>
/// <param name="Text">What a page of a PDF says according to the file itself; null for photos, scans and unusable text.</param>
public sealed record PreparedPhoto(byte[] Jpeg, FiscalCode? Code, string? Text = null);

/// <summary>Steps that can be left out, to measure what each is worth (tests/Ctrack.ReceiptBench).</summary>
[Flags]
public enum PrepSteps { None = 0, FindReceipt = 1, EvenLighting = 2, All = FindReceipt | EvenLighting }

/// <summary>
/// Turns an uploaded photo into what the model reads best: the receipt alone, straight, evenly lit, at most N pixels on
/// the long side, JPEG. The fiscal code is read before anything is shrunk.
/// </summary>
public static class ImagePrep
{
    static ImagePrep() => OpenCvLimits.Apply(); // before OpenCV is loaded

    /// <summary>Largest accepted photo: 100 megapixels (a phone photo is 12-50). It bounds the decoder's memory too.</summary>
    public const long MaxPixels = 100_000_000;

    /// <summary>
    /// What llama.cpp lets the model see: 2116 tokens of 32x32 pixels. It would shrink a larger picture once more, and
    /// coarsely. With the question (400 tokens) and the answer (4096) it fits the default context of 8192.
    /// </summary>
    private const double ModelPixels = 2116 * 32 * 32;

    public static PreparedPhoto Prepare(byte[] input, string contentType, int maxSide, PrepSteps steps = PrepSteps.All,
        TextWriter? log = null) =>
        Prepare(input, contentType, maxSide,
            steps.HasFlag(PrepSteps.FindReceipt) ? ReceiptStraightener.Straighten : _ => null,
            FiscalCodeReader.Read,
            steps.HasFlag(PrepSteps.EvenLighting) ? Lighting.Even : _ => null, log);

    /// <summary>
    /// With the steps given. One that returns null or fails is left out: the photo can still be read without it. Of a
    /// failure the log gets the step and the kind of error, not the message: that could tell something about the photo.
    /// </summary>
    public static PreparedPhoto Prepare(byte[] input, string contentType, int maxSide,
        Func<Mat, Mat?> find, Func<Mat, Mat?, FiscalCode?> readCode, Func<Mat, Mat?> light, TextWriter? log = null)
    {
        if (contentType == "image/heif")
            throw new NotSupportedException("HEIF/HEIC photos are not supported by the local agent; set the phone camera to JPEG (\"Most Compatible\").");

        using var photo = Decode(input);
        return Prepare(photo, maxSide, find, readCode, light, log);
    }

    /// <summary>A page of a PDF: nothing has to be found, straightened or lit.</summary>
    internal static PreparedPhoto PreparePage(Mat page, int maxSide, TextWriter? log) =>
        Prepare(page, maxSide, _ => null, FiscalCodeReader.Read, _ => null, log);

    private static PreparedPhoto Prepare(Mat photo, int maxSide,
        Func<Mat, Mat?> find, Func<Mat, Mat?, FiscalCode?> readCode, Func<Mat, Mat?> light, TextWriter? log)
    {
        using var receipt = OrNull("finding the receipt", () => find(photo));
        var code = OrNull("reading the fiscal code", () => readCode(photo, receipt));
        using var even = OrNull("evening out the lighting", () => light(receipt ?? photo));
        using var shrunk = Shrink(even ?? receipt ?? photo, maxSide);
        return new PreparedPhoto(shrunk.ToBytes(".jpg", new ImageEncodingParam(ImwriteFlags.JpegQuality, 88)), code);

        T? OrNull<T>(string name, Func<T?> step) where T : class
        {
            try { return step(); }
            catch (Exception ex) // unusual pictures make the native libraries fail in many ways
            {
                log?.WriteLine($"{DateTime.Now:HH:mm:ss} {name} failed ({ex.GetType().Name}); going on without it");
                return null;
            }
        }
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

    /// <summary>At most the side and the pixels allowed: one scale for both sides, and never larger.</summary>
    private static Mat Shrink(Mat image, int maxSide)
    {
        var bySide = (double)maxSide / Math.Max(image.Width, image.Height);
        var byPixels = Math.Sqrt(ModelPixels / ((double)image.Width * image.Height));
        var (width, height) = byPixels < Math.Min(1, bySide)
            ? (Math.Floor(image.Width * byPixels), Math.Floor(image.Height * byPixels))
            : (Math.Round(image.Width * Math.Min(1, bySide)), Math.Round(image.Height * Math.Min(1, bySide)));
        var result = new Mat();
        try
        {
            Cv2.Resize(image, result, new Size(Math.Max(1, (int)width), Math.Max(1, (int)height)), 0, 0, InterpolationFlags.Area);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
