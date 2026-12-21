using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace Ctrack.ReceiptAgent;

/// <summary>Turns an uploaded photo into what the model reads best and fastest: upright, at most N pixels on the long side, JPEG.</summary>
public static class ImagePrep
{
    public static byte[] ForModel(byte[] input, string contentType, int maxSide)
    {
        if (contentType == "application/pdf")
            throw new NotSupportedException("PDF receipts are not supported by the local agent yet; upload a photo instead.");
        if (contentType == "image/heif")
            throw new NotSupportedException("HEIF/HEIC photos are not supported by the local agent; set the phone camera to JPEG (\"Most Compatible\").");

        using var image = Image.Load(input);
        image.Mutate(x => x.AutoOrient());
        var longSide = Math.Max(image.Width, image.Height);
        if (longSide > maxSide)
        {
            var scale = (double)maxSide / longSide;
            image.Mutate(x => x.Resize((int)Math.Round(image.Width * scale), (int)Math.Round(image.Height * scale)));
        }
        using var output = new MemoryStream();
        image.Save(output, new JpegEncoder { Quality = 88 });
        return output.ToArray();
    }
}
