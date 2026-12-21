using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Memory;
using SixLabors.ImageSharp.Processing;

namespace Ctrack.ReceiptAgent;

/// <summary>Turns an uploaded photo into what the model reads best and fastest: upright, at most N pixels on the long side, JPEG.</summary>
public static class ImagePrep
{
    /// <summary>Largest accepted photo: 100 megapixels (a phone photo is 12-50).</summary>
    public const long MaxPixels = 100_000_000;

    private static readonly DecoderOptions Decoder = new()
    {
        Configuration = CreateConfiguration(),
    };

    private static Configuration CreateConfiguration()
    {
        var c = Configuration.Default.Clone();
        c.MemoryAllocator = MemoryAllocator.Create(new MemoryAllocatorOptions { AllocationLimitMegabytes = 1024 });
        return c;
    }

    public static byte[] ForModel(byte[] input, string contentType, int maxSide)
    {
        if (contentType == "application/pdf")
            throw new NotSupportedException("PDF receipts are not supported by the local agent yet; upload a photo instead.");
        if (contentType == "image/heif")
            throw new NotSupportedException("HEIF/HEIC photos are not supported by the local agent; set the phone camera to JPEG (\"Most Compatible\").");

        // Photos come from other people's phones (shared agents): read the header first and refuse
        // decompression bombs, and cap decoder memory so a crafted file can't exhaust this computer.
        var info = Image.Identify(input);
        if ((long)info.Width * info.Height > MaxPixels)
            throw new NotSupportedException($"The photo is too large ({info.Width}×{info.Height} pixels); receipts need at most {MaxPixels / 1_000_000} megapixels.");
        using var image = Image.Load(Decoder, input);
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
