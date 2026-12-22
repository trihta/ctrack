using OpenCvSharp;

namespace Ctrack.ReceiptAgent;

/// <summary>Cuts the receipt out of a photo at full resolution, upright, with a small margin and never less than all of the paper.</summary>
public static class ReceiptStraightener
{
    private const double Margin = .02;   // of the long side
    private const double MaxTilt = 1;    // degrees that may be left

    /// <summary>The receipt, or null when none is found convincingly: then the photo should be used as it is.</summary>
    public static Mat? Straighten(Mat photo)
    {
        if (ReceiptFinder.Find(photo) is not { } found) return null;
        var c = found.Corners;
        if (found.Flat)
        {
            var height = Math.Max(Math.Max(c[1].DistanceTo(c[2]), c[3].DistanceTo(c[0])),
                Math.Max(c[0].DistanceTo(c[1]), c[2].DistanceTo(c[3])) / found.Proportion);
            var width = height * found.Proportion;
            using var flatten = Cv2.GetPerspectiveTransform(c.Select(p => new Point2f((float)p.X, (float)p.Y)),
                [new Point2f(0, 0), new Point2f((float)width, 0), new Point2f((float)width, (float)height), new Point2f(0, (float)height)]);
            var flat = Cut(photo, found.Outline, flatten);
            var straight = false;
            try { straight = Math.Abs(TextTilt.Measure(flat) ?? 0) <= MaxTilt; }
            finally { if (!straight) flat.Dispose(); }
            if (straight) return flat; // otherwise the corners misled: a fold, a curl
        }

        // Without trustworthy corners only turn it, by the rows of print; that never changes the proportions.
        using var asIs = Matrix(1, 0, 0, 0, 1, 0, 0, 0, 1);
        using var upright = Cut(photo, found.Outline, asIs);
        var (sin, cos) = Math.SinCos((TextTilt.Measure(upright, span: 20) ?? 0) * Math.PI / 180);
        using var turn = Matrix(cos, sin, 0, -sin, cos, 0, 0, 0, 1);
        return Cut(photo, found.Outline, turn);
    }

    /// <summary>Transforms the photo and keeps the part that holds the whole outline, never larger than the photo's long side.</summary>
    private static Mat Cut(Mat photo, Point2d[] outline, Mat transform)
    {
        var moved = outline.Select(p =>
        {
            double Row(int r) => transform.At<double>(r, 0) * p.X + transform.At<double>(r, 1) * p.Y + transform.At<double>(r, 2);
            var z = Row(2);
            return new Point2d(Row(0) / z, Row(1) / z);
        }).ToList();
        var (left, top, right, bottom) = (moved.Min(p => p.X), moved.Min(p => p.Y), moved.Max(p => p.X), moved.Max(p => p.Y));
        var margin = Margin * Math.Max(right - left, bottom - top);
        (left, top, right, bottom) = (left - margin, top - margin, right + margin, bottom + margin);
        var scale = Math.Min(1, Math.Max(photo.Width, photo.Height) / Math.Max(right - left, bottom - top));
        using var place = Matrix(scale, 0, -left * scale, 0, scale, -top * scale, 0, 0, 1);
        using var product = place * transform;
        using var whole = product.ToMat();
        var result = new Mat();
        try
        {
            Cv2.WarpPerspective(photo, result, whole, new Size(Math.Max(1, (int)((right - left) * scale)), Math.Max(1, (int)((bottom - top) * scale))),
                InterpolationFlags.Linear, BorderTypes.Replicate);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static Mat Matrix(params double[] values)
    {
        var m = new Mat(3, 3, MatType.CV_64FC1);
        for (var i = 0; i < 9; i++) m.Set(i / 3, i % 3, values[i]);
        return m;
    }
}
