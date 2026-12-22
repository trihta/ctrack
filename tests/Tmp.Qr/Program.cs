using System.Diagnostics;
using Ctrack.ReceiptAgent;
using OpenCvSharp;
var n = new Dictionary<string, (int All, int Cv, int Zx)>();
double cvTime = 0, zxTime = 0;
foreach (var file in Directory.GetFiles(args[0], "*.jpg").Order())
{
    var want = FiscalCode.Parse(File.ReadAllText(Path.ChangeExtension(file, ".txt")).Trim())!;
    using var photo = Cv2.ImRead(file);
    using var receipt = ReceiptStraightener.Straighten(photo);
    var w = Stopwatch.StartNew(); var cv = CvReader.Read(photo, receipt); cvTime += w.Elapsed.TotalSeconds;
    w.Restart(); var zx = ZxReader.Read(photo, receipt); zxTime += w.Elapsed.TotalSeconds;
    var level = Path.GetFileNameWithoutExtension(file).Split('-')[1];
    var c = n.GetValueOrDefault(level);
    n[level] = (c.All + 1, c.Cv + (cv == want ? 1 : 0), c.Zx + (zx == want ? 1 : 0));
}
foreach (var (k, v) in n) Console.WriteLine($"QR {k}: photos {v.All}, OpenCV strategy {v.Cv}, zxing-cpp strategy {v.Zx}");
Console.WriteLine($"QR seconds: OpenCV {cvTime:0.0}, zxing-cpp {zxTime:0.0}");
