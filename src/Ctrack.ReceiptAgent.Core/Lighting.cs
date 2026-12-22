using OpenCvSharp;

namespace Ctrack.ReceiptAgent;

/// <summary>Evens out shadows by dividing by the brightness of the paper. Greys stay: a black and white threshold breaks thin digits.</summary>
public static class Lighting
{
    private const int WorkingSize = 600;
    private const double Paper = 240; // how bright the paper becomes

    public static Mat Even(Mat image)
    {
        var grey = new Mat();
        try
        {
            Cv2.CvtColor(image, grey, ColorConversionCodes.BGR2GRAY);

            // The paper's brightness without the print: on a small copy, dark strokes closed by their bright surroundings.
            var scale = Math.Min(1, (double)WorkingSize / Math.Max(grey.Width, grey.Height));
            using var paper = new Mat();
            Cv2.Resize(grey, paper, new Size(Math.Max(1, (int)(grey.Width * scale)), Math.Max(1, (int)(grey.Height * scale))), 0, 0, InterpolationFlags.Area);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(25, 25));
            Cv2.MorphologyEx(paper, paper, MorphTypes.Close, kernel);
            Cv2.GaussianBlur(paper, paper, new Size(15, 15), 0);
            // A dark table or a deep black must not be blown up to white.
            Cv2.MinMaxLoc(paper, out double _, out double brightest);
            Cv2.Max(paper, new Scalar(Math.Max(1, brightest * .25)), paper);

            using var background = new Mat();
            Cv2.Resize(paper, background, grey.Size(), 0, 0, InterpolationFlags.Linear);
            Cv2.Divide(grey, background, grey, Paper);
            return grey;
        }
        catch
        {
            grey.Dispose();
            throw;
        }
    }
}
