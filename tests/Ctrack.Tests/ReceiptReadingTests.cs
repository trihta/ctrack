using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.ReceiptAgent;
using OpenCvSharp;

namespace Ctrack.Tests;

internal static class OpenCvBeforeAnyTest
{
    /// <summary>The library reads its limits once, when the first test uses it.</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Limit() => OpenCvLimits.Apply();
}

/// <summary>From a photo to a result: the fiscal code, finding the paper, lighting, size, and the doubt check.</summary>
public sealed class ReceiptReadingTests
{
    // The two worked examples of the FURS technical documentation 2.9, chapter 11 (made-up tax number 12345678).
    private const string Furs1 = "223175087923687075112234402528973166755123456781508151013321";
    private const string Furs2 = "063994519708649896901260100447252359443123456781508151013320";

    [Theory]
    [InlineData(Furs1, "a7e5f55e1dbb48b799268e1a6d8618a3")]
    [InlineData(Furs2, "3024e56bf1ddd2e7eeb5715c6859a913")]
    public void Fiscal_code_of_the_tax_office_examples_is_read(string text, string zoi)
    {
        var code = FiscalCode.Parse(text);
        Assert.NotNull(code);
        Assert.Equal(zoi, code.Zoi);
        Assert.Equal("12345678", code.TaxNumber);
        Assert.Equal(new DateTime(2015, 8, 15, 10, 13, 32), code.IssuedAt);
    }

    /// <summary>The first example with other digits from <paramref name="at"/> on, and the control digit that fits them.</summary>
    private static string Changed(int at, string digits)
    {
        var body = Furs1[..at] + digits + Furs1[(at + digits.Length)..59];
        return body + body.Sum(c => c - '0') % 10;
    }

    [Fact]
    public void Anything_else_is_not_a_fiscal_code()
    {
        Assert.Null(FiscalCode.Parse(Furs1[..59] + "2"));             // wrong control digit
        Assert.Null(FiscalCode.Parse(Furs1[..59]));                   // 59 digits
        Assert.Null(FiscalCode.Parse(Furs1 + "0"));                   // 61 digits
        Assert.NotNull(FiscalCode.Parse(Changed(47, "161231235959")));
        Assert.Null(FiscalCode.Parse(Changed(47, "150230101332")));   // 30 February
        Assert.Null(FiscalCode.Parse(Changed(47, "150815241332")));   // 24:13
        Assert.Null(FiscalCode.Parse(Changed(0, new string('9', 39)))); // more than the 128 bits of a ZOI
        Assert.Null(FiscalCode.Parse("UPNQR\n\n\n\n\nJANEZ PRIMER\nVzorčna ulica 1\n1000 Ljubljana\n00000001234\n"));
        Assert.Null(FiscalCode.Parse("https://example.com/pay?id=" + Furs1));
        Assert.Null(FiscalCode.Parse(Furs1.Replace('1', '\u0661')));  // digits of another script
        Assert.Null(FiscalCode.Parse(""));
        Assert.Null(FiscalCode.Parse(null));
    }

    private const int PaperWidth = 800, PaperHeight = 1500, Marker = 24, MarkerInset = 12;

    /// <summary>A receipt with the fiscal code of 15 August 2015.</summary>
    internal static Mat FiscalReceipt() => Paper(Qr);

    /// <summary>A white receipt with rows of text and a red square in each corner, to see where the corners end up.</summary>
    private static Mat Paper(string[]? code = null, bool markers = true)
    {
        var paper = new Mat(PaperHeight, PaperWidth, MatType.CV_8UC3, new Scalar(243, 246, 248));
        for (var row = 0; row < 17; row++)
            Cv2.PutText(paper, row % 2 == 0 ? $"ARTICLE NUMBER {row}" : $"  5.00 * {row}.00 KOS = {5 * row}.00", new Point(60, 110 + row * 60),
                HersheyFonts.HersheyPlain, 2.4, new Scalar(70, 70, 70), 3, LineTypes.AntiAlias);
        if (markers)
            foreach (var x in new[] { MarkerInset, PaperWidth - MarkerInset - Marker })
                foreach (var y in new[] { MarkerInset, PaperHeight - MarkerInset - Marker })
                    Cv2.Rectangle(paper, new Rect(x, y, Marker, Marker), new Scalar(0, 0, 230), -1);
        if (code is not null)
            for (var y = 0; y < code.Length; y++)
                for (var x = 0; x < code[y].Length; x++)
                    if (code[y][x] == '#') Cv2.Rectangle(paper, new Rect(280 + x * 9, 1180 + y * 9, 9, 9), new Scalar(40, 40, 40), -1);
        return paper;
    }

    /// <summary>The paper seen by a camera above a brown table, a little aslant.</summary>
    private static Mat Photo(Mat paper, double tilt = 9, double slant = 12, double scale = 1.1, bool folded = false, bool shadow = false)
    {
        const int width = 1800, height = 2400;
        var (sin, cos) = Math.SinCos(tilt * Math.PI / 180);
        var (sinSlant, cosSlant) = Math.SinCos(slant * Math.PI / 180);
        Point2f See(double x, double y)
        {
            var (px, py) = ((x - paper.Width / 2.0) * scale, (y - paper.Height / 2.0) * scale);
            var (rx, ry) = (px * cos - py * sin, px * sin + py * cos);
            const double focal = .75 * height;
            var z = focal + ry * sinSlant;
            return new Point2f((float)(width / 2.0 + focal * rx / z), (float)(height / 2.0 + focal * ry * cosSlant / z));
        }
        Point2f[] from = [new(0, 0), new(paper.Width, 0), new(paper.Width, paper.Height), new(0, paper.Height)];
        using var transform = Cv2.GetPerspectiveTransform(from, from.Select(p => See(p.X, p.Y)).ToArray());
        var brown = new Scalar(60, 105, 160);
        var photo = new Mat(height, width, MatType.CV_8UC3, brown);
        Cv2.WarpPerspective(paper, photo, transform, photo.Size(), InterpolationFlags.Linear, BorderTypes.Transparent);
        if (folded) // the top left corner is folded under: the table shows there
            Cv2.FillConvexPoly(photo, new[] { See(-3, -3), See(170, -3), See(-3, 140) }.Select(p => new Point(p.X, p.Y)), brown);
        if (shadow)
        {
            using var dark = new Mat();
            photo.ConvertTo(dark, -1, .5);
            using var where = new Mat(height, width, MatType.CV_8UC1, Scalar.Black);
            Cv2.FillConvexPoly(where, new Point[] { new(1300, 0), new(width, 0), new(width, height), new(500, height) }, Scalar.White);
            dark.CopyTo(photo, where);
        }
        return photo;
    }

    /// <summary>The centres of the red squares that are to be seen.</summary>
    private static List<Point2d> RedSquares(Mat image)
    {
        using var red = new Mat();
        using var green = new Mat();
        Cv2.ExtractChannel(image, red, 2);
        Cv2.ExtractChannel(image, green, 1);
        Cv2.Subtract(red, green, red); // also red in the shade; print is grey and the table brown
        Cv2.Threshold(red, red, 80, 255, ThresholdTypes.Binary);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centres = new Mat();
        var n = Cv2.ConnectedComponentsWithStats(red, labels, stats, centres);
        return [.. Enumerable.Range(1, n - 1).Where(i => stats.At<int>(i, 4) > 150)
            .Select(i => new Point2d(centres.At<double>(i, 0), centres.At<double>(i, 1)))];
    }

    /// <summary>All four: top left, top right, bottom left, bottom right.</summary>
    private static Point2d[] Markers(Mat image)
    {
        var found = RedSquares(image);
        Assert.Equal(4, found.Count);
        return [.. found.OrderBy(p => p.Y).Take(2).OrderBy(p => p.X), .. found.OrderBy(p => p.Y).Skip(2).OrderBy(p => p.X)];
    }

    private static double Degrees(Point2d a, Point2d b) => Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI;

    [Theory]
    [InlineData(9, 12, false)]
    [InlineData(-13, -15, false)]
    [InlineData(3, 0, false)]
    [InlineData(5, 8, true)]
    public void Receipt_on_a_table_is_found_and_straightened_whole(double tilt, double slant, bool shadow)
    {
        using var paper = Paper();
        using var photo = Photo(paper, tilt, slant, shadow: shadow);
        using var receipt = ReceiptStraightener.Straighten(photo);
        Assert.NotNull(receipt);
        var m = Markers(receipt);
        Assert.InRange(Degrees(m[0], m[1]), -1, 1);
        Assert.InRange(Degrees(m[2], m[3]), -1, 1);
        // The proportions between the squares' centres.
        const double inset = 2 * MarkerInset + Marker;
        var ratio = (m[0].DistanceTo(m[1]) + m[2].DistanceTo(m[3])) / (m[0].DistanceTo(m[2]) + m[1].DistanceTo(m[3]));
        Assert.InRange(ratio / ((PaperWidth - inset) / (PaperHeight - inset)), .95, 1.05);
        // Mostly the receipt: a small margin, no more table than that.
        Assert.InRange(m[0].DistanceTo(m[1]) / receipt.Width, .8, .97);
        Assert.InRange(m[0].DistanceTo(m[2]) / receipt.Height, .85, .98);
        Assert.True(Math.Max(receipt.Width, receipt.Height) <= Math.Max(photo.Width, photo.Height));
    }

    [Fact]
    public void Folded_corner_does_not_leave_the_rows_tilted()
    {
        using var paper = Paper();
        using var photo = Photo(paper, tilt: 6, folded: true);
        using var receipt = ReceiptStraightener.Straighten(photo);
        Assert.NotNull(receipt);
        Assert.InRange(TextTilt.Measure(receipt) ?? 90, -.7, .7);
        Assert.Equal(3, RedSquares(receipt).Count); // the ones that aren't folded away
    }

    [Fact]
    public void Text_tilt_is_measured_from_the_rows()
    {
        using var paper = Paper(markers: false);
        using var turn = Cv2.GetRotationMatrix2D(new Point2f(PaperWidth / 2f, PaperHeight / 2f), -4, 1); // clockwise
        using var turned = new Mat();
        Cv2.WarpAffine(paper, turned, turn, paper.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
        Assert.InRange(TextTilt.Measure(turned)!.Value, 3.7, 4.3);
        using var blank = new Mat(600, 400, MatType.CV_8UC3, Scalar.White);
        Assert.Null(TextTilt.Measure(blank));
    }

    [Fact]
    public void A_page_that_fills_the_photo_and_a_photo_without_a_receipt_go_through_whole()
    {
        using var page = Paper();
        Assert.Null(ReceiptStraightener.Straighten(page));
        using var whole = Cv2.ImDecode(Prepare(page).Jpeg, ImreadModes.Color);
        Assert.Equal(page.Size(), whole.Size());

        using var table = new Mat(1200, 900, MatType.CV_8UC3, new Scalar(60, 105, 160));
        for (var y = 0; y < table.Height; y += 40) Cv2.Line(table, new Point(0, y), new Point(table.Width, y + 25), new Scalar(40, 80, 130), 6);
        Cv2.Circle(table, new Point(450, 600), 40, Scalar.White, -1); // something small and white
        Assert.Null(ReceiptStraightener.Straighten(table));
        using var untouched = Cv2.ImDecode(Prepare(table).Jpeg, ImreadModes.Color);
        Assert.Equal(table.Size(), untouched.Size());
    }

    private static PreparedPhoto Prepare(Mat image, int maxSide = 2048) => ImagePrep.Prepare(image.ToBytes(".png"), "image/png", maxSide);

    [Theory]
    [InlineData(3000, 4000, 1280, 960, 1280)]
    [InlineData(4000, 1000, 2048, 2048, 512)]
    [InlineData(40, 60, 2048, 40, 60)]
    [InlineData(700, 1500, 2048, 700, 1500)]
    public void Photos_are_never_stretched_or_enlarged(int width, int height, int maxSide, int expectedWidth, int expectedHeight)
    {
        using var image = new Mat(height, width, MatType.CV_8UC3, new Scalar(90, 90, 90));
        var jpeg = Prepare(image, maxSide).Jpeg;
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, jpeg[..3]);
        using var back = Cv2.ImDecode(jpeg, ImreadModes.Color);
        Assert.Equal(new Size(expectedWidth, expectedHeight), back.Size());
    }

    /// <summary>llama.cpp would shrink anything larger once more, and coarsely; the answer needs the rest of the context.</summary>
    [Theory]
    [InlineData(3000, 3000, 2048)]
    [InlineData(3000, 4000, 4000)]
    public void Pictures_have_no_more_pixels_than_the_model_takes(int width, int height, int maxSide)
    {
        using var image = new Mat(height, width, MatType.CV_8UC3, new Scalar(90, 90, 90));
        using var back = Cv2.ImDecode(Prepare(image, maxSide).Jpeg, ImreadModes.Color);
        Assert.InRange(back.Width * back.Height, 2_100_000, 2116 * 1024);
        Assert.InRange((double)back.Width / back.Height * height / width, .998, 1.002);
    }

    [Theory]
    [InlineData(2000, 1)]
    [InlineData(1, 2000)]
    public void A_photo_of_a_single_line_is_no_error(int width, int height)
    {
        using var image = new Mat(height, width, MatType.CV_8UC3, new Scalar(90, 90, 90));
        using var back = Cv2.ImDecode(Prepare(image).Jpeg, ImreadModes.Color);
        Assert.Equal(image.Size(), back.Size());
    }

    [Fact]
    public void Photos_are_turned_upright()
    {
        using var image = new Mat(40, 60, MatType.CV_8UC3, new Scalar(90, 90, 90));
        Cv2.Rectangle(image, new Rect(0, 0, 16, 16), new Scalar(0, 0, 255), -1); // red in the stored top left
        var jpeg = image.ToBytes(".jpg");
        // An EXIF block with nothing but orientation 6 (turn a quarter clockwise), right after the start marker.
        byte[] exif = [0xFF, 0xE1, 0, 34, .. "Exif\0\0MM\0*"u8, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0];
        var prepared = ImagePrep.Prepare([.. jpeg[..2], .. exif, .. jpeg[2..]], "image/jpeg", 2048, PrepSteps.None);
        using var back = Cv2.ImDecode(prepared.Jpeg, ImreadModes.Color);
        Assert.Equal(new Size(40, 60), back.Size());
        // Turned clockwise the red corner is at the top right, and nowhere else (not mirrored or turned the other way).
        bool Red(int x, int y) => back.At<Vec3b>(y, x) is { Item2: > 180, Item1: < 80 };
        Assert.Equal((true, false, false, false), (Red(34, 6), Red(6, 6), Red(6, 54), Red(34, 54)));
    }

    [Fact]
    public void Lighting_evens_out_a_shadow_and_keeps_greys()
    {
        using var image = new Mat(800, 600, MatType.CV_8UC3, new Scalar(240, 240, 240));
        for (var y = 60; y < 760; y += 50)
        {
            Cv2.PutText(image, "DARK 1.99", new Point(30, y), HersheyFonts.HersheyPlain, 2, new Scalar(40, 40, 40), 3);
            Cv2.PutText(image, "PALE 1.99", new Point(330, y), HersheyFonts.HersheyPlain, 2, new Scalar(150, 150, 150), 3);
        }
        using (var right = image[new Rect(300, 0, 300, 800)]) right.ConvertTo(right, -1, .5); // shadow on the right half
        using var even = Lighting.Even(image);
        double Paper(int x) => Cv2.Mean(even[new Rect(x, 5, 100, 25)]).Val0;
        Assert.InRange(Math.Abs(Paper(50) - Paper(450)), 0, 12);
        Assert.InRange(Paper(450), 215, 255);
        double Darkest(Rect area) { Cv2.MinMaxLoc(even[area], out double min, out double _); return min; }
        var (dark, pale) = (Darkest(new Rect(30, 40, 200, 700)), Darkest(new Rect(340, 40, 240, 700)));
        Assert.True(dark < 80, $"dark {dark}");
        Assert.InRange(pale, dark + 40, 190); // still grey, neither black nor gone
    }

    /// <summary>The first tax office example as a QR code.</summary>
    private static readonly string[] Qr =
    [
        "#######.##...#..#.#######",
        "#.....#........##.#.....#",
        "#.###.#.#..##.#.#.#.###.#",
        "#.###.#.##.#..###.#.###.#",
        "#.###.#.####.###..#.###.#",
        "#.....#..#..##....#.....#",
        "#######.#.#.#.#.#.#######",
        ".........#.#.####........",
        "####..#.#....#####..###.#",
        "####.#.#.#.......#....##.",
        "...#####.....######.#..##",
        "###.##..#..####.#.##.##.#",
        "###...#..#.##.#....##...#",
        "...##.....##.#.#...###..#",
        ".###..#.#.#...#...##.#.##",
        "#.#.##.#.#..#########.###",
        "###.#.####.#...######.#.#",
        "........###.##..#...###..",
        "#######...#.##.##.#.###.#",
        "#.....#..###..###...###.#",
        "#.###.#.....#########..##",
        "#.###.#.#....##.#.#.###.#",
        "#.###.#.##.##....##.#.##.",
        "#.....#.#...##..#.#..#.#.",
        "#######.##.##.....#...#.#",
    ];

    /// <summary>"https://example.com/pay" as a QR code.</summary>
    private static readonly string[] OtherQr =
    [
        "#######....##.#...#######",
        "#.....#..##..##.#.#.....#",
        "#.###.#.....#.#...#.###.#",
        "#.###.#.#...##..#.#.###.#",
        "#.###.#.##...#..#.#.###.#",
        "#.....#....##.#...#.....#",
        "#######.#.#.#.#.#.#######",
        "..........##..###........",
        "##...###.#.#.#......##...",
        "#.##...###..######.#####.",
        "#.#.###...#..####..#.#.##",
        "...##..#.#..#.#.#.##.#..#",
        "#..#######.##..##.##....#",
        "#.#.#..#.#....###..#...#.",
        "#.#.###.#.###..#..####.##",
        "#.####.#..##..#..###.##.#",
        "###...##.#.#.##.#####.#..",
        "........#...#...#...#....",
        "#######.####.##.#.#.#...#",
        "#.....#.#...#.###...#..#.",
        "#.###.#...#.#########.###",
        "#.###.#..#...#..###....##",
        "#.###.#...###..#.....##.#",
        "#.....#.##.#..####.##...#",
        "#######.#.#.###.#.#..#..#",
    ];

    private static readonly DateOnly Today = new(2026, 12, 22);

    private sealed class FakeModel(DateOnly? date, params DateOnly?[] second) : IReceiptModel
    {
        public int Asked { get; private set; }
        public Task<ReceiptResult> ReadAsync(byte[] jpeg, string? text, CancellationToken ct) =>
            Task.FromResult(new ReceiptResult("Store", date, 1000, "EUR", [new ResultLine("ITEM", 2, 1000)]));
        public Task<DateOnly?> ReadDateAsync(byte[] jpeg, CancellationToken ct) =>
            Asked < second.Length ? Task.FromResult(second[Asked++]) : throw new HttpRequestException($"asked {++Asked} times");
    }

    private static async Task<(DateOnly? Date, int Asked)> ReadAsync(Mat photo, FakeModel model)
    {
        var result = await ReceiptReader.ReadAsync(model, photo.ToBytes(".jpg"), "image/jpeg", 2048, Today, CancellationToken.None);
        Assert.Equal("Store", result.Store);
        Assert.Equal(new ResultLine("ITEM", 2, 1000), Assert.Single(result.Lines));
        return (result.PurchasedOn, model.Asked);
    }

    [Theory]
    [InlineData(1.1, 0)]
    [InlineData(1.1, 2)] // out of focus, with the grain of a phone photo
    [InlineData(1.1, 2.5)]
    [InlineData(.8, 1.5)]
    [InlineData(.6, 1)] // and farther away
    public async Task Fiscal_code_on_the_receipt_gives_the_date_and_other_codes_are_ignored(double scale, double blur)
    {
        using var paper = Paper(Qr);
        using var photo = Photo(paper, scale: scale);
        if (blur > 0)
        {
            Cv2.GaussianBlur(photo, photo, new Size(), blur);
            using var grain = new Mat(photo.Size(), MatType.CV_16SC3);
            Cv2.Randn(grain, new Scalar(0, 0, 0), new Scalar(8, 8, 8));
            Cv2.Add(photo, grain, photo, dtype: (int)MatType.CV_8U);
        }
        // Old, but certain: the code overrides the model's date and nothing is asked again.
        Assert.Equal((new DateOnly(2015, 8, 15), 0), await ReadAsync(photo, new FakeModel(new(2026, 12, 20))));
        Assert.Equal((new DateOnly(2015, 8, 15), 0), await ReadAsync(photo, new FakeModel(null)));

        using var otherPaper = Paper(OtherQr);
        using var other = Photo(otherPaper);
        Assert.Equal((new DateOnly(2026, 12, 20), 0), await ReadAsync(other, new FakeModel(new(2026, 12, 20))));
    }

    [Fact]
    public void Fiscal_code_is_looked_for_in_a_receipt_too_large_to_enlarge()
    {
        using var paper = Paper(Qr);
        using var receipt = new Mat(5800, 5800, MatType.CV_8UC3, Scalar.White); // 33.6 megapixels
        using (var place = receipt[new Rect(500, 500, paper.Width, paper.Height)]) paper.CopyTo(place);
        using var photo = new Mat(100, 100, MatType.CV_8UC3, Scalar.White);
        Assert.Equal(FiscalCode.Parse(Furs1), FiscalCodeReader.Read(photo, receipt));
    }

    [Fact]
    public async Task Doubtful_date_is_asked_for_once_more_and_never_invented()
    {
        using var photo = new Mat(300, 200, MatType.CV_8UC3, new Scalar(90, 90, 90));
        DateOnly? good = new DateOnly(2026, 12, 20), old = new DateOnly(2022, 12, 20), future = new DateOnly(2026, 12, 23),
            oldest = Today.AddDays(-31), tooOld = Today.AddDays(-32);

        Assert.Equal((good, 0), await ReadAsync(photo, new FakeModel(good, old)));
        Assert.Equal((oldest, 0), await ReadAsync(photo, new FakeModel(oldest, old)));
        Assert.Equal((Today, 0), await ReadAsync(photo, new FakeModel(Today, old)));
        foreach (var doubtful in new[] { null, old, future, tooOld })
        {
            Assert.Equal((good, 1), await ReadAsync(photo, new FakeModel(doubtful, good, good)));
            foreach (var noBetter in new[] { null, future, tooOld })
                Assert.Equal((doubtful, 1), await ReadAsync(photo, new FakeModel(doubtful, noBetter, good)));
            Assert.Equal((doubtful, 1), await ReadAsync(photo, new FakeModel(doubtful))); // the second question failed
        }
    }

    private sealed class FakeLlama(string answer) : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content = answer } } } }),
            };
        }
    }

    [Theory]
    [InlineData("""{"date":"2026-12-20"}""", "2026-12-20")]
    [InlineData("""{"date":"20.12.2026"}""", "2026-12-20")]
    [InlineData("""{"date":null}""", null)]
    [InlineData("""I cannot read it.""", null)]
    [InlineData("""{"date":"2026-13-41"}""", null)]
    public async Task Second_question_is_for_the_date_only(string answer, string? expected)
    {
        var llama = new FakeLlama(answer);
        var model = new LlamaReceiptModel(new HttpClient(llama) { BaseAddress = new Uri("http://localhost/") });
        Assert.Equal(expected is null ? null : DateOnly.Parse(expected), await model.ReadDateAsync([1, 2, 3], CancellationToken.None));
        var request = Assert.Single(llama.Requests).GetRawText();
        Assert.Contains("data:image/jpeg;base64,AQID", request);
        Assert.DoesNotContain("lines", request);
    }

    [Theory]
    [InlineData("4.65 * 2.00 KOS = 9.30", 930, 2.0)]
    [InlineData("1.530 * 20.09 L = 30.74", 3074, 20.09)]
    [InlineData("1.655 KG * 2.09 = 3.46", 346, 1.655)]
    [InlineData("1,234 kg x 1,99 EUR/kg", 246, 1.234)]
    [InlineData("3 KOSx1,35", 405, 3.0)]
    [InlineData("2 x 1,29", 258, null)]         // no unit: the model's own answer counts
    [InlineData("VIJAKI 4X40 100/1", 16000, null)]
    [InlineData("2.00 KOS * 1.00 KG", 200, null)]
    [InlineData("0.00 KOS * 1.00", 0, null)]
    [InlineData(null, 100, null)]
    [InlineData("79228162514264337593543950335 * 2.00 KOS", 100, null)] // the product is larger than a decimal can be
    [InlineData("79228162514264337593543950335 KOS * 0.5", 100, null)]
    public void Unit_in_the_printed_row_tells_the_quantity(string? row, long total, double? quantity) =>
        Assert.Equal((decimal?)quantity, CalculationRow.Quantity(row, total));

    [Fact]
    public void Quantity_comes_from_the_printed_row_before_the_models_own_number()
    {
        var result = LlamaReceiptModel.Parse("""{"total":15.3,"lines":[{"text":"SIR","row":"4.65 * 2.00 KOS = 9.30","qty":4.65,"total":9.3},{"text":"KRUH","row":null,"qty":2,"total":6}]}""");
        Assert.Equal([new ResultLine("SIR", 2.00m, 930), new ResultLine("KRUH", 2m, 600)], result.Lines);
    }

    /// <summary>A row that doesn't give the line's amount was misread or belongs to another item.</summary>
    [Theory]
    [InlineData("4.65 * 2.00 KOS = 9.30", "9.30", 2.0)]
    [InlineData("1.530 * 20.09 L = 30.74", "30.74", 20.09)]
    [InlineData("8.990 * 0.934 KG = 8.40", "8.40", 0.934)]
    [InlineData("0.123 KG * 1.99 = 0.24", "0.24", 0.123)]
    [InlineData("0,33 kg x 14,99", "4.99", 0.33)]          // 4.9467: the scales weigh 0.333, the paper says 0,33
    [InlineData("4.65 * 2.00 KOS = 9.30", "-9.30", 2.0)]   // a returned item
    [InlineData("4.65 * 3.00 KOS = 9.30", "9.30", 7.0)]    // a digit misread
    [InlineData("4.65 * 2.00 KOS = 9.30", "2.46", 7.0)]    // the row of another item
    [InlineData("4.65 * 2.00 KOS = 9.30", "9.40", 7.0)]
    public void Printed_row_counts_only_when_it_gives_the_line_total(string row, string total, double quantity)
    {
        var result = LlamaReceiptModel.Parse($$"""{"lines":[{"text":"ITEM","row":"{{row}}","qty":7,"total":{{total}}}]}""");
        Assert.Equal((decimal)quantity, Assert.Single(result.Lines).Qty);
    }

    [Theory]
    [InlineData("2026-12-18 12:09")]
    [InlineData("2026-12-18T12:09:47")]
    [InlineData("18.12.2026 12:09")]
    public void Time_after_the_date_does_not_lose_the_date(string date) =>
        Assert.Equal(new DateOnly(2026, 12, 18), LlamaReceiptModel.Parse($$"""{"date":"{{date}}","lines":[]}""").PurchasedOn);

    /// <summary>The second barrier, should a header fool ours: straight to OpenCV, past ImageHeader.</summary>
    [Fact]
    public void OpenCv_itself_decodes_no_more_than_100_megapixels()
    {
        byte[] Black(int side)
        {
            using var image = new Mat(side, side, MatType.CV_8UC1, Scalar.Black);
            return image.ToBytes(".png");
        }
        using (var most = Cv2.ImDecode(Black(10_000), ImreadModes.Grayscale)) Assert.False(most.Empty());
        var tooLarge = Black(10_001);
        Mat? decoded = null;
        try { decoded = Cv2.ImDecode(tooLarge, ImreadModes.Grayscale); }
        catch (OpenCVException) { }
        using (decoded) Assert.True(decoded is null || decoded.Empty());
    }

    [Fact]
    public void A_preparation_step_that_fails_is_left_out()
    {
        using var image = new Mat(300, 200, MatType.CV_8UC3, new Scalar(90, 90, 90));
        var png = image.ToBytes(".png");
        var code = FiscalCode.Parse(Furs1);
        static Exception Error() => new OpenCVException(ErrorCode.StsError, "f", "message", "file", 1);
        (int, FiscalCode?) Run(Func<Mat, Mat?> find, Func<Mat, Mat?, FiscalCode?> read, Func<Mat, Mat?> light)
        {
            var photo = ImagePrep.Prepare(png, "image/png", 2048, find, read, light);
            using var back = Cv2.ImDecode(photo.Jpeg, ImreadModes.Color);
            return (back.Height, photo.Code);
        }
        Mat? Half(Mat m) => m[new Rect(0, 0, m.Width, m.Height / 2)].Clone();

        Assert.Equal((150, code), Run(Half, (_, _) => code, m => m.Clone()));
        Assert.Equal((300, code), Run(_ => throw Error(), (_, _) => code, m => m.Clone()));
        Assert.Equal((150, null), Run(Half, (_, _) => throw Error(), m => m.Clone()));
        Assert.Equal((150, code), Run(Half, (_, _) => code, _ => throw Error()));
    }

    [Fact]
    public void A_preparation_step_that_fails_is_named_in_the_log_without_its_message()
    {
        using var image = new Mat(300, 200, MatType.CV_8UC3, new Scalar(90, 90, 90));
        var log = new StringWriter();
        ImagePrep.Prepare(image.ToBytes(".png"), "image/png", 2048, _ => null,
            (_, _) => throw new InvalidOperationException("TRGOVINA LIPA 16,62"), _ => throw new OpenCVException(ErrorCode.StsError, "f", "m", "file", 1), log);
        var lines = log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("fiscal code", lines[0]);
        Assert.Contains(nameof(InvalidOperationException), lines[0]);
        Assert.DoesNotContain("LIPA", lines[0]);
        Assert.Contains("lighting", lines[1]);
        Assert.Contains(nameof(OpenCVException), lines[1]);
    }

    [Theory]
    [InlineData("Sorry, I cannot read this.")]
    [InlineData("} nothing {")]
    [InlineData("{\"store\": \"LIPA\", ")]
    [InlineData("{\"store\": \"LIPA\" oops}")]
    public void Answer_that_is_not_json_is_not_blamed_on_the_photo(string answer)
    {
        var error = Assert.ThrowsAny<Exception>(() => LlamaReceiptModel.Parse(answer));
        Assert.Equal("The model's answer could not be understood", AgentRunner.Describe(error));
    }

    [Fact]
    public void Number_that_is_absurdly_large_does_not_fail_the_receipt()
    {
        var result = LlamaReceiptModel.Parse("""{"total":1e60,"lines":[{"text":"SIR","row":null,"qty":1e60,"total":9.3},{"text":"KRUH","row":null,"qty":1,"total":9e27}]}""");
        Assert.Null(result.TotalMinor);
        Assert.Equal([new ResultLine("SIR", 1m, 930)], result.Lines);
    }

    [Fact]
    public void The_model_gets_half_an_hour_for_a_long_answer()
    {
        using var http = LlamaReceiptModel.Client(new Uri("http://127.0.0.1:8089/"));
        Assert.Equal(TimeSpan.FromMinutes(30), http.Timeout);
        Assert.Equal(new Uri("http://127.0.0.1:8089/"), http.BaseAddress);
    }

    [Fact]
    public void Quantity_may_have_decimals()
    {
        var result = LlamaReceiptModel.Parse("""{"store":null,"date":null,"currency":null,"total":30.74,"lines":[{"text":"DIZEL","qty":20.09,"total":30.74}]}""");
        Assert.Equal(new ResultLine("DIZEL", 20.09m, 3074), Assert.Single(result.Lines));
    }

    [Fact]
    public void Default_size_is_1280()
    {
        Assert.Equal(1280, new AgentConfig().MaxImageSide);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "ctrack.slnx"))) root = root.Parent!;
        Assert.Equal(1280, AgentConfig.Load(Path.Combine(root.FullName, "agent", "agent.json")).MaxImageSide);
    }

    [Fact]
    public void Size_is_read_from_the_header_and_oversized_photos_are_refused()
    {
        using var image = new Mat(30, 40, MatType.CV_8UC3, new Scalar(90, 90, 90));
        foreach (var format in new[] { ".jpg", ".png", ".tiff" })
            Assert.Equal((40, 30), ImageHeader.ReadSize(image.ToBytes(format)));
        using (var progressive = new Mat(30, 40, MatType.CV_8UC1, new Scalar(90)))
            Assert.Equal((40, 30), ImageHeader.ReadSize(progressive.ToBytes(".jpg", new ImageEncodingParam(ImwriteFlags.JpegProgressive, 1))));

        // A header that claims 50,000 x 50,000 pixels (a decompression bomb), in each format.
        var jpeg = image.ToBytes(".jpg");
        var frame = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        byte[] big = [0xC3, 0x50]; // 50,000
        big.CopyTo(jpeg, frame + 5);
        big.CopyTo(jpeg, frame + 7);
        byte[] tiff = [.. "II*\0"u8, 8, 0, 0, 0, 2, 0, 0x00, 1, 4, 0, 1, 0, 0, 0, 0x50, 0xC3, 0, 0, 0x01, 1, 4, 0, 1, 0, 0, 0, 0x50, 0xC3, 0, 0, 0, 0, 0, 0];
        foreach (var bomb in new[] { jpeg, tiff })
        {
            var ex = Assert.Throws<NotSupportedException>(() => ImagePrep.Prepare(bomb, "image/jpeg", 2048));
            Assert.Contains("too large", ex.Message);
        }
        // 64-bit sizes (type 16) stand elsewhere in the file: what is in their place in the header is an offset, here 38.
        // Other types and counts mean something else than the size too.
        byte[] Sized(byte type, byte count) => [.. "II*\0"u8, 8, 0, 0, 0, 2, 0, 0x00, 1, type, 0, count, 0, 0, 0, 38, 0, 0, 0, 0x01, 1, type, 0, count, 0, 0, 0, 38, 0, 0, 0,
            0, 0, 0, 0, 0x50, 0xC3, 0, 0, 0, 0, 0, 0];
        foreach (var (type, count) in new (byte, byte)[] { (16, 1), (1, 1), (13, 1), (4, 2), (3, 0) })
            Assert.Throws<FormatException>(() => ImageHeader.ReadSize(Sized(type, count)));
        Assert.Equal((38, 38), ImageHeader.ReadSize(Sized(4, 1)));

        foreach (var broken in new byte[][] { [], [0xFF, 0xD8], [0xFF, 0xD8, 0xFF, 0xE0, 0xFF], tiff[..12], [.. tiff[..4], 0xFF, 0xFF, 0xFF, 0xFF], [.. "GIF89a"u8] })
            Assert.Throws<FormatException>(() => ImagePrep.Prepare(broken, "image/jpeg", 2048));
    }
}
