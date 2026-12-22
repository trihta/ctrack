using OpenCvSharp;
using ZXingCpp;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// Finds the fiscal QR code in a photo. Its content is only parsed here: never sent anywhere, never logged.
/// ZXing rather than OpenCV's detector, which misses more blurred and small codes (45 of 60 made-up photos read, ZXing 52) and takes seconds.
/// </summary>
public static class FiscalCodeReader
{
    /// <summary>A larger copy than this costs seconds and memory.</summary>
    private const double MaxPixels = 32_000_000;

    /// <summary>Looks at full size, then at the receipt (at the photo if none was found), enlarged for small codes unless it is large already.</summary>
    public static FiscalCode? Read(Mat photo, Mat? receipt)
    {
        using var grey = new Mat();
        Cv2.CvtColor(photo, grey, ColorConversionCodes.BGR2GRAY);
        if (Decode(grey) is { } code) return code;

        if (receipt is not null) Cv2.CvtColor(receipt, grey, ColorConversionCodes.BGR2GRAY);
        var scale = Math.Min(2, Math.Sqrt(MaxPixels / ((double)grey.Width * grey.Height)));
        if (scale <= 1) return receipt is null ? null : Decode(grey);
        using var larger = new Mat();
        Cv2.Resize(grey, larger, new Size(), scale, scale, InterpolationFlags.Cubic);
        return Decode(larger);
    }

    /// <summary>The first code that is a fiscal one; others (payment, a web address) may stand next to it.</summary>
    private static FiscalCode? Decode(Mat grey)
    {
        using var reader = new BarcodeReader { Formats = BarcodeFormat.QRCode };
        var stride = (int)grey.Step();
        FiscalCode? found = null;
        foreach (var barcode in reader.Read(grey.Data, stride * grey.Height, grey.Width, grey.Height, ImageFormat.Lum, stride))
            using (barcode) found ??= FiscalCode.Parse(barcode.Text);
        return found;
    }
}
