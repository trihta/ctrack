using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Ctrack.Core.Import;

/// <summary>
/// As much of an Excel file as a table needs: the first sheet with something on it, values only. Formulas are never worked out; the value
/// Excel saved with them counts. The file is not trusted: no DTD, nothing fetched, and it may only grow to a limit when unpacked.
/// </summary>
public static class Xlsx
{
    public static List<Cell[]> Read(byte[] file)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(file, writable: false), ZipArchiveMode.Read);
            if (zip.Entries.Count > 5_000) throw new ImportException("This Excel file has too many parts.");
            return new Reader(zip).Read();
        }
        catch (Exception e) when (e is InvalidDataException or XmlException or FormatException or OverflowException or NotSupportedException)
        {
            throw new ImportException("This Excel file cannot be read. Open it in Excel, save it as .xlsx and try again.");
        }
    }

    private sealed class Reader(ZipArchive zip)
    {
        private long _left = ImportLimits.Unpacked;
        private readonly List<string> _texts = [];
        private readonly List<bool> _dates = []; // per cell style: does it show a date?
        private bool _from1904;

        public List<Cell[]> Read()
        {
            var sheets = Sheets();
            if (sheets.Count == 0) throw new ImportException("This file does not contain a table.");
            Styles();
            Texts();
            foreach (var path in sheets)
                if (Sheet(path) is { Count: > 0 } rows) return rows;
            return [];
        }

        private XmlReader? Open(string path)
        {
            var entry = zip.GetEntry(path) ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, path, StringComparison.OrdinalIgnoreCase));
            return entry is null ? null : XmlReader.Create(new Limited(entry.Open(), this), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true, CloseInput = true,
            });
        }

        /// <summary>The sheets in their order, hidden ones last.</summary>
        private List<string> Sheets()
        {
            var targets = new Dictionary<string, string>();
            using (var rels = Open("xl/_rels/workbook.xml.rels"))
                while (rels?.Read() == true)
                    if (rels is { NodeType: XmlNodeType.Element, LocalName: "Relationship" } && rels.GetAttribute("Id") is { } id && rels.GetAttribute("Target") is { } target)
                        targets[id] = target.StartsWith('/') ? target[1..] : "xl/" + target;
            var found = new List<(string Path, bool Hidden)>();
            using var book = Open("xl/workbook.xml") ?? throw new ImportException("This is not an Excel workbook.");
            while (book.Read())
            {
                if (book.NodeType != XmlNodeType.Element) continue;
                if (book.LocalName == "workbookPr") _from1904 = book.GetAttribute("date1904") is "1" or "true";
                if (book.LocalName != "sheet") continue;
                string? id = null;
                while (book.MoveToNextAttribute()) if (book is { LocalName: "id", Prefix: not "" }) id = book.Value;
                book.MoveToElement();
                if (id is not null && targets.TryGetValue(id, out var path)) found.Add((path, book.GetAttribute("state") is "hidden" or "veryHidden"));
            }
            return [.. found.OrderBy(s => s.Hidden).Select(s => s.Path)];
        }

        private void Styles()
        {
            using var r = Open("xl/styles.xml");
            var own = new Dictionary<int, bool>();
            var inCells = false;
            while (r?.Read() == true)
            {
                if (r.LocalName == "cellXfs") inCells = r.NodeType == XmlNodeType.Element;
                if (r.NodeType != XmlNodeType.Element) continue;
                if (r.LocalName == "numFmt" && int.TryParse(r.GetAttribute("numFmtId"), out var id)) own[id] = ShowsDate(r.GetAttribute("formatCode") ?? "");
                if (inCells && r.LocalName == "xf")
                {
                    _ = int.TryParse(r.GetAttribute("numFmtId"), out var format);
                    _dates.Add(own.TryGetValue(format, out var date) ? date : format is >= 14 and <= 17 or 22 or >= 27 and <= 31 or 36 or >= 50 and <= 58);
                }
            }
        }

        /// <summary>A day or a year among the letters of the format, apart from what stands in quotes or brackets.</summary>
        private static bool ShowsDate(string format)
        {
            var (quoted, bracket) = (false, false);
            for (var i = 0; i < format.Length; i++)
            {
                var c = format[i];
                if (c == '\\') i++;
                else if (c == '"') quoted = !quoted;
                else if (quoted) continue;
                else if (c == '[') bracket = true;
                else if (c == ']') bracket = false;
                else if (!bracket && c is 'd' or 'D' or 'y' or 'Y') return true;
            }
            return false;
        }

        private void Texts()
        {
            using var r = Open("xl/sharedStrings.xml");
            while (r?.Read() == true)
                if (r is { NodeType: XmlNodeType.Element, LocalName: "si" }) _texts.Add(TextOf(r));
        }

        /// <summary>The text of an element: all its runs, without how to pronounce it.</summary>
        private static string TextOf(XmlReader r)
        {
            if (r.IsEmptyElement) return "";
            var (depth, text) = (r.Depth, new StringBuilder());
            var skip = 0;
            while (r.Read() && r.Depth > depth)
            {
                if (r is { NodeType: XmlNodeType.Element, LocalName: "rPh", IsEmptyElement: false }) skip++;
                else if (r is { NodeType: XmlNodeType.EndElement, LocalName: "rPh" }) skip--;
                else if (skip == 0 && r.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace or XmlNodeType.CDATA && text.Length < ImportLimits.CellText) text.Append(r.Value);
            }
            return text.ToString();
        }

        private List<Cell[]> Sheet(string path)
        {
            var rows = new List<Cell[]>();
            using var r = Open(path);
            var row = new List<Cell>();
            while (r?.Read() == true)
            {
                if (r is { NodeType: XmlNodeType.Element, LocalName: "row" }) row = [];
                else if (r is { NodeType: XmlNodeType.EndElement, LocalName: "row" })
                {
                    if (row.All(c => c.Empty)) continue;
                    if (rows.Count > ImportLimits.Rows + 100) throw ImportLimits.TooManyRows();
                    rows.Add([.. row]);
                }
                else if (r is { NodeType: XmlNodeType.Element, LocalName: "c" })
                {
                    var column = Column(r.GetAttribute("r")) ?? row.Count;
                    var cell = CellOf(r);
                    if (column >= ImportLimits.Columns) continue;
                    while (row.Count < column) row.Add(new Cell(""));
                    if (row.Count == column) row.Add(cell);
                }
            }
            return rows;
        }

        private Cell CellOf(XmlReader r)
        {
            var (type, style) = (r.GetAttribute("t") ?? "n", int.TryParse(r.GetAttribute("s"), out var s) ? s : 0);
            if (r.IsEmptyElement) return new("");
            var (depth, value) = (r.Depth, "");
            while (r.Read() && r.Depth > depth)
                if (r.NodeType == XmlNodeType.Element && r.LocalName is "v" or "is") value = TextOf(r);
            if (value.Length == 0) return new("");
            switch (type)
            {
                case "s": return new(int.TryParse(value, out var i) && i >= 0 && i < _texts.Count ? _texts[i].Trim() : "");
                case "b": return new(value == "1" ? "1" : "0", CellKind.YesNo);
                case "e": return new(""); // #N/A and the like
                case "d": return new(value.Length >= 10 ? value[..10] : value, CellKind.Date);
                case "n":
                    // As a double first: Excel stores 12.34 as 12.339999999999999 now and then.
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number) || Math.Abs(number) > 1e20) return new("");
                    if (style < _dates.Count && _dates[style] && number is >= 1 and < 2_958_466)
                        return new((_from1904 ? new DateOnly(1904, 1, 1).AddDays((int)number) : new DateOnly(1899, 12, 30).AddDays((int)number)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), CellKind.Date);
                    return new(((decimal)number).ToString("0.##########", CultureInfo.InvariantCulture), CellKind.Number);
                default: return new(value.Trim());
            }
        }

        private static int? Column(string? reference)
        {
            if (reference is null) return null;
            var column = 0;
            foreach (var c in reference)
            {
                if (c is < 'A' or > 'Z' || column > 20_000) break;
                column = column * 26 + (c - 'A' + 1);
            }
            return column == 0 ? null : column - 1;
        }

        private sealed class Limited(Stream inner, Reader all) : Stream
        {
            public override int Read(byte[] buffer, int offset, int count)
            {
                var n = inner.Read(buffer, offset, count);
                if ((all._left -= n) < 0) throw new ImportException("This Excel file is too large after decompression.");
                return n;
            }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        }
    }

    // ---------- writing ----------
    // Styles: 0 plain, 1 money, 2 date, 3 heading, 4 text that starts like a formula (kept as text also when somebody edits the cell), 5 number.
    private const string StylesXml = """
        <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="6"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="4" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="14" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/><xf numFmtId="49" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" quotePrefix="1"/><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/></cellXfs></styleSheet>
        """;

    public static byte[] Write(IReadOnlyList<OutColumn> columns, IReadOnlyList<object?[]> rows, string sheet)
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            const string head = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n", rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships", type = "application/vnd.openxmlformats-officedocument.spreadsheetml";
            Part("[Content_Types].xml", $"""{head}<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="{type}.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="{type}.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="{type}.styles+xml"/></Types>""");
            Part("_rels/.rels", $"""{head}<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{rel}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Part("xl/_rels/workbook.xml.rels", $"""{head}<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{rel}/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="{rel}/styles" Target="styles.xml"/></Relationships>""");
            Part("xl/workbook.xml", $"""{head}<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="{rel}"><sheets><sheet name="{Escape(sheet)}" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            Part("xl/styles.xml", head + StylesXml.Trim());
            using var w = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).Open(), new UTF8Encoding(false));
            w.Write(head + """<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews><cols>""");
            for (var i = 0; i < columns.Count; i++)
            {
                var width = Math.Clamp(rows.Take(200).Select(r => r[i] is string s ? s.Length : 10).Append(columns[i].Title.Length).Max() + 2, 8, 60);
                w.Write($"""<col min="{i + 1}" max="{i + 1}" width="{width}" customWidth="1"/>""");
            }
            w.Write("</cols><sheetData>");
            Row(1, [.. columns.Select(c => (object?)c.Title)], true);
            for (var n = 0; n < rows.Count; n++) Row(n + 2, rows[n], false);
            w.Write("</sheetData></worksheet>");

            void Row(int number, object?[] cells, bool heading)
            {
                w.Write($"<row r=\"{number}\">");
                for (var i = 0; i < cells.Length; i++)
                {
                    var at = $"{Letters(i)}{number}";
                    switch (cells[i])
                    {
                        case null: break;
                        case decimal d: w.Write($"<c r=\"{at}\" s=\"{(columns[i].Money ? 1 : 5)}\"><v>{d.ToString(CultureInfo.InvariantCulture)}</v></c>"); break;
                        case int or long or short: w.Write($"<c r=\"{at}\" s=\"5\"><v>{((IFormattable)cells[i]!).ToString(null, CultureInfo.InvariantCulture)}</v></c>"); break;
                        case DateOnly d when d.Year >= 1901: w.Write($"<c r=\"{at}\" s=\"2\"><v>{d.DayNumber - new DateOnly(1899, 12, 30).DayNumber}</v></c>"); break;
                        case bool b: Text(at, b ? "Yes" : "No", 0); break;
                        case var x:
                            var text = x is DateOnly early ? early.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : x.ToString() ?? "";
                            if (text.Length > 0) Text(at, text, heading ? 3 : "=+-@\t\r".Contains(text[0]) ? 4 : 0);
                            break;
                    }
                }
                w.Write("</row>");
            }
            void Text(string at, string text, int style) =>
                w.Write($"<c r=\"{at}\" s=\"{style}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{Escape(text.Length > ImportLimits.CellText ? text[..ImportLimits.CellText] : text)}</t></is></c>");
            void Part(string name, string text) { using var p = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); p.Write(text); }
        }
        return file.ToArray();
    }

    private static string Letters(int column)
    {
        var name = "";
        for (var n = column + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }

    /// <summary>For XML, without the characters it can't hold.</summary>
    internal static string Escape(string text)
    {
        var s = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { s.Append(c).Append(text[++i]); continue; }
            if (!XmlConvert.IsXmlChar(c)) continue;
            _ = c switch { '<' => s.Append("&lt;"), '>' => s.Append("&gt;"), '&' => s.Append("&amp;"), '"' => s.Append("&quot;"), _ => s.Append(c) };
        }
        return s.ToString();
    }
}
