using OpenCvSharp;

namespace Ctrack.ReceiptAgent;

/// <summary>Finds the fiscal QR code in a photo. Its content is only parsed here: never sent anywhere, never logged.</summary>
public static class FiscalCodeReader
{
    // The detector looks at a reduced copy of its own, so which size works varies: a code it misses in one is often
    // found in another. Ordered by how often they succeed and what they cost.
    private static readonly double[] Scales = [1, .5, 2, .75, 1.5];

    /// <summary>A larger copy than this costs seconds and memory, and finds nothing more.</summary>
    private const double MaxPixels = 32_000_000;

    /// <summary>Tries the whole photo first, then the receipt cut out of it (if one was found) in several sizes.</summary>
    public static FiscalCode? Read(Mat photo, Mat? receipt)
    {
        using var detector = new QRCodeDetector();
        if (receipt is null) return Try(detector, photo, Scales);
        return Try(detector, photo, [1]) ?? Try(detector, receipt, Scales) ?? Try(detector, photo, Scales[1..]);
    }

    private static FiscalCode? Try(QRCodeDetector detector, Mat image, double[] scales)
    {
        using var grey = new Mat();
        Cv2.CvtColor(image, grey, ColorConversionCodes.BGR2GRAY);
        var most = Math.Sqrt(MaxPixels / ((double)grey.Width * grey.Height));
        foreach (var scale in scales)
        {
            if (scale > 1 && scale > most) continue;
            var by = Math.Min(scale, most);
            if (by == 1)
            {
                if (Decode(detector, grey) is { } code) return code;
                continue;
            }
            using var sized = new Mat();
            Cv2.Resize(grey, sized, new Size(), by, by, by < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);
            if (Decode(detector, sized) is { } found) return found;
        }
        return null;
    }

    private static FiscalCode? Decode(QRCodeDetector detector, Mat grey)
    {
        try
        {
            var text = detector.DetectAndDecode(grey, out _);
            if (string.IsNullOrEmpty(text)) return null;
            if (FiscalCode.Parse(text) is { } code) return code;
            // Another code (payment, a web address): the fiscal one may stand next to it.
            if (!detector.DetectMulti(grey, out var corners) || corners.Length == 0) return null;
            detector.DecodeMulti(grey, corners, out var texts);
            return texts.Select(FiscalCode.Parse).FirstOrDefault(c => c is not null);
        }
        catch (OpenCVException)
        {
            return null; // the decoder gives up on some shapes with an error instead of "nothing found"
        }
    }
}
