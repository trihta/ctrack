using OpenCvSharp;

namespace Ctrack.ReceiptAgent;

/// <summary>How much the printed rows of a receipt are tilted.</summary>
public static class TextTilt
{
    private const double WorkingSize = 600;
    /// <summary>How much better than the usual angle the best one must be: below this there are no clear rows.</summary>
    private const double Clear = 3;

    /// <summary>Degrees the rows run down to the right (negative: up), or null if there are no clear rows.</summary>
    public static double? Measure(Mat image, double span = 8)
    {
        using var strokes = new Mat();
        var scale = Math.Min(1, WorkingSize / Math.Max(image.Width, image.Height));
        Cv2.Resize(image, strokes, new Size(), scale, scale, InterpolationFlags.Area);
        if (strokes.Channels() == 3) Cv2.CvtColor(strokes, strokes, ColorConversionCodes.BGR2GRAY);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 9));
        Cv2.MorphologyEx(strokes, strokes, MorphTypes.BlackHat, kernel);
        // The paper's own edges are longer than any row.
        Cv2.Rectangle(strokes, new Rect(0, 0, strokes.Width, strokes.Height), Scalar.Black, 2 * Math.Max(1, (int)(.04 * strokes.Width)));

        var steps = Enumerable.Range(0, (int)(4 * span) + 1).Select(i => -span + i * .5).ToList();
        var scores = steps.Select(a => Score(strokes, a)).ToList();
        var best = steps[scores.IndexOf(scores.Max())];
        var usual = scores.Order().ElementAt(scores.Count / 2);
        if (usual <= 0 || scores.Max() < Clear * usual) return null;
        return Enumerable.Range(-5, 11).Select(i => best + i * .1).MaxBy(a => Score(strokes, a));
    }

    /// <summary>Turned to the right angle, printed rows and the gaps between them change most from line to line.</summary>
    private static double Score(Mat strokes, double degrees)
    {
        using var turn = Cv2.GetRotationMatrix2D(new Point2f(strokes.Width / 2f, strokes.Height / 2f), degrees, 1);
        using var turned = new Mat();
        Cv2.WarpAffine(strokes, turned, turn, strokes.Size());
        using var sums = new Mat();
        Cv2.Reduce(turned, sums, ReduceDimension.Column, ReduceTypes.Sum, MatType.CV_64F);
        sums.GetArray(out double[] rows);
        return rows.Zip(rows.Skip(1), (a, b) => (a - b) * (a - b)).Sum();
    }
}
