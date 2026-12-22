using OpenCvSharp;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// Where the receipt is in a photo, in the photo's pixels. <paramref name="Corners"/> run clockwise from the top left;
/// <paramref name="Outline"/> is what must not be cut off (with a folded corner less than the corners);
/// <paramref name="Proportion"/> is width / height of the paper itself, and <paramref name="Skew"/> how far the corners
/// are from a rectangle seen by a camera (0: not at all). <paramref name="BeyondPhoto"/>: a side is the photo's border.
/// </summary>
public sealed record FoundReceipt(Point2d[] Corners, Point2d[] Outline, double Proportion, double Skew, bool BeyondPhoto)
{
    /// <summary>All four sides are there and fit a rectangle: the perspective can be undone.</summary>
    public bool Flat => !BeyondPhoto && Skew < .1;
}

/// <summary>Finds the paper: pale, brighter than what surrounds it, with four sides. Null when that isn't convincing.</summary>
public static class ReceiptFinder
{
    private const double WorkingSize = 600;
    private const double MinArea = .08, MaxArea = .93;     // of the photo
    private const int MaxSaturation = 70;
    private const int Border = 7;                          // working pixels from the photo's edge

    public static FoundReceipt? Find(Mat photo)
    {
        var scale = WorkingSize / Math.Max(photo.Width, photo.Height);
        if (scale >= 1) return null;                       // too small to read anything better cut out
        using var small = new Mat();
        Cv2.Resize(photo, small, new Size(Math.Max(1, (int)Math.Round(photo.Width * scale)), Math.Max(1, (int)Math.Round(photo.Height * scale))),
            0, 0, InterpolationFlags.Area);
        using var view = new View(small);
        if (view.Brightest is not { } brightest) return null;

        // Edges aren't fooled by a gradual shadow, brightness isn't by the sharp edge of one. The largest that convinces
        // wins, so that a shaded part isn't left out; one that runs along the photo's border may hold some table.
        FoundReceipt? best = null;
        var bestArea = 0.0;
        foreach (var limit in new[] { 0, .35, .45, .55, .65, .75 })
        {
            using var mask = limit == 0 ? view.BetweenEdges(.35 * brightest) : view.PalerThan(limit * brightest);
            if (LargestConvincing(mask, view, grow: limit == 0) is not { } found) continue;
            var area = Cv2.ContourArea(found.Outline.Select(p => new Point2f((float)p.X, (float)p.Y)));
            if (best is null || (best.BeyondPhoto && !found.BeyondPhoto) || (best.BeyondPhoto == found.BeyondPhoto && area > 1.03 * bestArea))
                (best, bestArea) = (found, area);
        }
        return best is null ? null : best with
        {
            Corners = [.. best.Corners.Select(ToPhoto)],
            Outline = [.. best.Outline.Select(ToPhoto)],
        };

        Point2d ToPhoto(Point2d p) => new((p.X + .5) / scale - .5, (p.Y + .5) / scale - .5);
    }

    private static FoundReceipt? LargestConvincing(Mat mask, View view, bool grow)
    {
        using var labels = new Mat();
        using var stats = new Mat();
        using var centres = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centres, PixelConnectivity.Connectivity4);
        var least = MinArea * mask.Width * mask.Height;
        var regions = Enumerable.Range(1, count - 1).Select(i => (Label: i, Area: stats.At<int>(i, (int)ConnectedComponentsTypes.Area)))
            .Where(r => r.Area >= least).OrderByDescending(r => r.Area).Take(3);
        foreach (var (label, _) in regions)
        {
            using var region = new Mat();
            Cv2.InRange(labels, new Scalar(label), new Scalar(label), region);
            if (grow) { using var kernel = Kernel(5, MorphShapes.Rect); Cv2.Dilate(region, region, kernel); } // the edge itself is paper too
            if (Judge(region, view) is { } found) return found;
        }
        return null;
    }

    private static FoundReceipt? Judge(Mat region, View view)
    {
        double width = region.Width, height = region.Height;
        Cv2.FindContours(region, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        var contour = contours.MaxBy(c => Cv2.ContourArea(c))!;
        var outline = Cv2.ConvexHull(contour);
        var area = Cv2.ContourArea(outline);
        if (area > MaxArea * width * height) return null;                      // the photo is all paper
        if (Cv2.ContourArea(contour) < .93 * area) return null;                // dents: not a sheet, or partly in the shade

        if (Corners(outline) is not { } corners) return null;
        var asFloat = corners.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
        if (!Cv2.IsContourConvex(asFloat) || area < .88 * Cv2.ContourArea(asFloat)) return null;
        var (proportion, skew) = AsRectangle(asFloat, width, height);
        if (proportion is < 1.0 / 12 or > 2 || !(skew <= .2)) return null;     // no receipt has this shape
        if (!view.BrighterThanAround(corners) || view.PrintGoesOnOutside(corners)) return null;

        var beyondPhoto = Enumerable.Range(0, 4).Any(i => AlongBorder(corners[i], corners[(i + 1) % 4], width, height));
        return new FoundReceipt(corners, [.. outline.Select(p => new Point2d(p.X, p.Y))], proportion, skew, beyondPhoto);
    }

    private static bool AlongBorder(Point2d a, Point2d b, double width, double height) =>
        (a.X < Border && b.X < Border) || (a.Y < Border && b.Y < Border)
        || (a.X > width - 1 - Border && b.X > width - 1 - Border) || (a.Y > height - 1 - Border && b.Y > height - 1 - Border);

    /// <summary>Where the four longest sides meet, so that a folded corner is put back. Clockwise from the top left.</summary>
    private static Point2d[]? Corners(Point[] outline)
    {
        var shape = Cv2.ApproxPolyDP(outline, .01 * Cv2.ArcLength(outline, true), true);
        if (shape.Length < 4) return null;
        if (Cv2.ContourArea(shape, true) < 0) Array.Reverse(shape);            // clockwise on the screen
        var sides = Enumerable.Range(0, shape.Length)
            .Select(i => (Index: i, From: shape[i], To: shape[(i + 1) % shape.Length]))
            .OrderByDescending(s => s.From.DistanceTo(s.To)).Take(4).OrderBy(s => s.Index).ToList();
        var corners = new Point2d[4];
        for (var i = 0; i < 4; i++)
        {
            if (Meet(sides[(i + 3) % 4], sides[i]) is not { } corner) return null;
            corners[i] = corner;
        }
        // The top side is the one that runs most to the right.
        var top = Enumerable.Range(0, 4).MaxBy(i => (corners[(i + 1) % 4].X - corners[i].X) / corners[i].DistanceTo(corners[(i + 1) % 4]));
        return [.. corners[top..], .. corners[..top]];

        static Point2d? Meet((int, Point From, Point To) a, (int, Point From, Point To) b)
        {
            double ax = a.To.X - a.From.X, ay = a.To.Y - a.From.Y, bx = b.To.X - b.From.X, by = b.To.Y - b.From.Y;
            var cross = ax * by - ay * bx;
            if (Math.Abs(cross) < .1 * Math.Sqrt((ax * ax + ay * ay) * (bx * bx + by * by))) return null; // (nearly) parallel
            var t = ((b.From.X - a.From.X) * by - (b.From.Y - a.From.Y) * bx) / cross;
            return new Point2d(a.From.X + t * ax, a.From.Y + t * ay);
        }
    }

    /// <summary>
    /// The width / height of the sheet these corners show, for a usual phone camera, and how far its sides are from a
    /// right angle (0: exactly; a wrong corner gives a shape that no rectangle has).
    /// </summary>
    private static (double Proportion, double Skew) AsRectangle(Point2f[] corners, double width, double height)
    {
        using var transform = Cv2.GetPerspectiveTransform([new Point2f(0, 0), new Point2f(1, 0), new Point2f(1, 1), new Point2f(0, 1)], corners);
        var focal = .8 * Math.Max(width, height);
        double[] Side(int column)
        {
            var z = transform.At<double>(2, column);
            return [(transform.At<double>(0, column) - width / 2 * z) / focal, (transform.At<double>(1, column) - height / 2 * z) / focal, z];
        }
        var (across, down) = (Side(0), Side(1));
        double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        var (w, h) = (Math.Sqrt(Dot(across, across)), Math.Sqrt(Dot(down, down)));
        return (w / h, Math.Abs(Dot(across, down)) / (w * h));
    }

    private static Mat Kernel(int size, MorphShapes shape) => Cv2.GetStructuringElement(shape, new Size(size, size));

    /// <summary>The small copy of the photo and what is asked about it.</summary>
    private sealed class View : IDisposable
    {
        private readonly Mat _grey = new(), _smooth = new(), _saturation = new(), _brightness = new();
        /// <summary>How bright the palest parts are, or null if too little is pale.</summary>
        public double? Brightest { get; }

        public View(Mat small)
        {
            Cv2.CvtColor(small, _grey, ColorConversionCodes.BGR2GRAY);
            using var smooth = new Mat();
            Cv2.MedianBlur(small, smooth, 5);
            Cv2.CvtColor(smooth, _smooth, ColorConversionCodes.BGR2GRAY);
            using var hsv = new Mat();
            Cv2.CvtColor(smooth, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.ExtractChannel(hsv, _saturation, 1);
            Cv2.ExtractChannel(hsv, _brightness, 2);

            _saturation.GetArray(out byte[] saturation);
            _brightness.GetArray(out byte[] brightness);
            var pale = brightness.Where((_, i) => saturation[i] <= MaxSaturation).Order().ToArray();
            if (pale.Length >= MinArea * brightness.Length) Brightest = pale[(int)(.95 * (pale.Length - 1))];
        }

        public Mat PalerThan(double least)
        {
            var mask = Pale(least);
            using var kernel = Kernel(9, MorphShapes.Ellipse);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);
            return mask;
        }

        /// <summary>Pale areas separated by edges, with the print closed first.</summary>
        public Mat BetweenEdges(double least)
        {
            using var closed = new Mat();
            using (var kernel = Kernel(15, MorphShapes.Ellipse)) Cv2.MorphologyEx(_smooth, closed, MorphTypes.Close, kernel);
            // Logarithm: an edge in the shade counts like one in the light.
            using var table = new Mat(1, 256, MatType.CV_8UC1);
            for (var i = 0; i < 256; i++) table.Set(0, i, (byte)(45 * Math.Log(i + 10)));
            Cv2.LUT(closed, table, closed);
            Cv2.GaussianBlur(closed, closed, new Size(5, 5), 0);
            using var edges = new Mat();
            Cv2.Canny(closed, edges, 6, 14);
            using (var kernel = Kernel(3, MorphShapes.Rect)) Cv2.Dilate(edges, edges, kernel);
            var mask = Pale(least);
            mask.SetTo(Scalar.Black, edges);
            // No edge is seen at the photo's border, where paper and table would run together.
            Cv2.Rectangle(mask, new Rect(0, 0, mask.Width, mask.Height), Scalar.Black, 7);
            return mask;
        }

        private Mat Pale(double least)
        {
            var mask = new Mat();
            using var bright = new Mat();
            Cv2.InRange(_saturation, new Scalar(0), new Scalar(MaxSaturation), mask);
            Cv2.InRange(_brightness, new Scalar(least), new Scalar(255), bright);
            Cv2.BitwiseAnd(mask, bright, mask);
            return mask;
        }

        /// <summary>Along every side inside the photo, most of the paper is brighter than what is next to it.</summary>
        public bool BrighterThanAround(Point2d[] corners)
        {
            const double distance = 7;
            for (var side = 0; side < 4; side++)
            {
                var (a, b) = (corners[side], corners[(side + 1) % 4]);
                var length = a.DistanceTo(b);
                var out_ = new Point2d((b.Y - a.Y) / length, (a.X - b.X) / length); // clockwise corners: this points outwards
                var ratios = new List<double>();
                for (var i = 0; i < 47; i++)
                {
                    var t = .04 + .02 * i;
                    var p = new Point2d(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));
                    if (At(p, -distance) is { } inside && At(p, distance) is { } outside) ratios.Add((inside + 1.0) / (outside + 1.0));
                }
                if (ratios.Count >= 10 && ratios.Order().ElementAt(ratios.Count / 4) < 1.06) return false;

                byte? At(Point2d p, double by)
                {
                    var (x, y) = ((int)Math.Floor(p.X + by * out_.X), (int)Math.Floor(p.Y + by * out_.Y));
                    return x >= 0 && y >= 0 && x < _brightness.Width && y < _brightness.Height ? _brightness.At<byte>(y, x) : null;
                }
            }
            return true;
        }

        /// <summary>Print right outside: this is only a part of the receipt, such as the part that isn't in the shade.</summary>
        public bool PrintGoesOnOutside(Point2d[] corners)
        {
            using var print = new Mat();
            using var notPaper = new Mat(); // too colourful or too dark, even for paper in the shade
            using (var kernel = Kernel(9, MorphShapes.Rect))
            using (var ground = new Mat())
            using (var dark = new Mat())
            {
                Cv2.MorphologyEx(_grey, print, MorphTypes.BlackHat, kernel);
                Cv2.MorphologyEx(_grey, ground, MorphTypes.Close, kernel);
                using (var faintest = ground * .12) Cv2.Compare(print, faintest, print, CmpTypes.GT);
                Cv2.Compare(ground, new Scalar(.25 * Brightest!.Value), dark, CmpTypes.LE);
                Cv2.Compare(_saturation, new Scalar(90), notPaper, CmpTypes.GT);
                Cv2.BitwiseOr(notPaper, dark, notPaper);
            }
            using var inside = new Mat(_grey.Size(), MatType.CV_8UC1, Scalar.Black);
            Cv2.FillConvexPoly(inside, corners.Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))), Scalar.White);
            var reach = Math.Max(8, (int)(.12 * Math.Sqrt(Cv2.CountNonZero(inside))));
            using var near = new Mat();
            using var around = new Mat();
            using (var kernel = Kernel(15, MorphShapes.Rect)) Cv2.Dilate(inside, near, kernel);      // not the paper's edge
            using (var kernel = Kernel(2 * reach + 1, MorphShapes.Rect)) Cv2.Dilate(near, around, kernel);
            around.SetTo(Scalar.Black, near);
            around.SetTo(Scalar.Black, notPaper);
            using (var kernel = Kernel(9, MorphShapes.Rect)) Cv2.Erode(inside, inside, kernel);
            print.SetTo(Scalar.Black, notPaper);
            return Cv2.CountNonZero(around) > 200 && Cv2.Mean(print, around).Val0 > .25 * Cv2.Mean(print, inside).Val0;
        }

        public void Dispose()
        {
            _grey.Dispose();
            _smooth.Dispose();
            _saturation.Dispose();
            _brightness.Dispose();
        }
    }
}
