using System.IO.Compression;
using System.Text;
using Ctrack.Core.Import;

namespace Ctrack.Tests;

/// <summary>Reading files: tables from Excel and CSV, and statements as banks give them out. The statements are invented, after the public specifications.</summary>
public class ImportFileTests
{
    internal static byte[] U(string s) => Encoding.UTF8.GetBytes(s);
    private static readonly Field[] Fields =
    [
        new("on", "Date", FieldType.Date, true, ["Datum", "Datum knjiženja"]), new("amount", "Amount", FieldType.Money, true, ["Znesek"]),
        new("name", "Contact", Names: ["Prejemnik / plačnik", "Naziv"]), new("kind", "Kind", FieldType.Choice, Choices: [("expense", ["Expense", "Odliv"]), ("income", ["Income", "Priliv"])]),
        new("done", "Done", FieldType.YesNo), new("qty", "Quantity", FieldType.Number),
    ];
    private static TableResult Table(string csv, TableChoice? said = null) => TableReader.Read(TableReader.Cells(U(csv)), Fields, null, said);
    private static object?[] Column(TableResult t, string key) => [.. t.Rows.Select(r => r.Values[key])];

    // ---------- tables ----------
    [Fact]
    public void A_table_of_a_Slovenian_bank_is_understood()
    {
        var t = Table("\uFEFFRačun;SI27 0201 0001 2345 678\r\nObdobje;1. 12. 2026 - 31. 12. 2026\r\n\r\nDatum knjiženja;Prejemnik / plačnik;Znesek\r\n1. 12. 2026;\"Trgovina \"\"Lipa\"\"; Ljubljana\";-1.234,50\r\n2.12.2026;Čevljar;12,00\r\n");
        Assert.Empty(t.Questions);
        Assert.Equal([-1234.50m, 12.00m], Column(t, "amount"));
        Assert.Equal([new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 2)], Column(t, "on"));
        Assert.Equal("Trgovina \"Lipa\"; Ljubljana", t.Rows[0].Values["name"]);
        Assert.Equal((1, "Contact"), (t.Choice.Columns!["name"], "Contact"));
        Assert.Equal(-1, t.Choice.Columns["kind"]);
    }

    [Fact]
    public void What_can_mean_two_things_is_asked()
    {
        var t = Table("Date,Amount\n03/04/2026,1.234\n05/06/2026,2.500\n");
        Assert.Equal(["dates", "decimal"], t.Questions.Select(q => q.Kind));
        Assert.Equal([["dmy", "3 April 2026"], ["mdy", "4 March 2026"]], t.Questions[0].Answers);
        Assert.Equal([[",", "1234,00"], [".", "1.234"]], t.Questions[1].Answers);
        Assert.Equal([1234m, 2500m], Column(t, "amount"));
        t = Table("Date,Amount\n03/04/2026,1.234\n05/06/2026,2.500\n", new(null, "mdy", "."));
        Assert.Equal([new DateOnly(2026, 3, 4), new DateOnly(2026, 5, 6)], Column(t, "on"));
        Assert.Equal([1.23m, 2.5m], Column(t, "amount"));
        // One row that says it is enough.
        t = Table("Date,Amount\n03/04/2026,1.234\n05/16/2026,\"1,234.5\"\n");
        Assert.Empty(t.Questions);
        Assert.Equal([new DateOnly(2026, 3, 4), new DateOnly(2026, 5, 16)], Column(t, "on"));
        Assert.Equal([1.23m, 1234.5m], Column(t, "amount"));
    }

    [Theory]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("1234,5", 1234.5)]
    [InlineData("1 234,56 €", 1234.56)]
    [InlineData("1'234,56", 1234.56)]
    [InlineData("EUR 12,00", 12)]
    [InlineData("12,00-", -12)]
    [InlineData("(12,00)", -12)]
    [InlineData("\u221212,00", -12)]
    [InlineData("+7", 7)]
    [InlineData("0,005", 0.01)]
    public void Amounts_are_read_however_they_are_written(string written, double amount) =>
        Assert.Equal([99.99m, (decimal)amount], Column(Table($"Date;Amount\n1.1.2026;99,99\n1.1.2026;{written}\n"), "amount"));

    [Theory]
    [InlineData("12,3,4")]
    [InlineData("1.23,4")]
    [InlineData("abc")]
    [InlineData("12 apples and 3")]
    [InlineData("99999999999999999")]
    public void What_is_no_amount_is_said_and_never_zero(string written)
    {
        var row = Table($"Date;Amount\n1.1.2026;99,99\n1.1.2026;{written}\n").Rows[1];
        Assert.NotNull(row.Problem);
        Assert.Null(row.Values["amount"]);
        Assert.Equal(3, row.Line);
    }

    [Fact]
    public void Days_are_read_in_their_ways()
    {
        Assert.Equal([new DateOnly(2026, 2, 3), new DateOnly(2026, 2, 28), null], Column(Table("Date;Amount\n2026-02-03;1\n2026-02-28 13:45:00;1\n2026-02-30;1\n"), "on"));
        Assert.Equal([new DateOnly(2026, 2, 3), new DateOnly(2026, 12, 31)], Column(Table("Date;Amount\n20260203;1\n20261231;1\n"), "on"));
        Assert.Equal([new DateOnly(2026, 2, 3)], Column(Table("Date;Amount\n3.2.26;1\n"), "on"));
        Assert.Equal("Date is missing", Table("Date;Amount\n;1\n").Rows[0].Problem);
    }

    [Fact]
    public void Old_encodings_tabs_and_choices()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var t = TableReader.Read(TableReader.Cells(Encoding.GetEncoding(1250).GetBytes("Datum\tZnesek\tNaziv\tKind\tDone\n1.12.2026\t5,00\tČšž Đ\tPriliv\tda\n")), Fields);
        Assert.Equal(("Čšž Đ", "income", true), (t.Rows[0].Values["name"], t.Rows[0].Values["kind"], t.Rows[0].Values["done"]));
        Assert.Equal("Čšž", TableReader.Read(TableReader.Cells([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Datum;Znesek;Naziv\n1.12.2026;5,00;Čšž\n")]), Fields).Rows[0].Values["name"]);
        // The person's own choice of columns, and the same layout for the same headings.
        var own = Table("a;b;c\n1.12.2026;5,00;x\n", new(new() { ["on"] = 0, ["amount"] = 1, ["name"] = 2 }));
        Assert.Equal("x", own.Rows[0].Values["name"]);
        Assert.Equal(own.Layout, Table("A;B;C\n2.12.2026;6,00;y\n").Layout);
        Assert.Equal("Kind: \"Loan\" cannot be read", Table("Date;Amount;Kind\n1.12.2026;5;Loan\n").Rows[0].Problem);
    }

    [Fact]
    public void What_is_written_is_read_back()
    {
        OutColumn[] columns = [new("Date"), new("Contact"), new("Amount", true), new("Quantity"), new("Done")];
        object?[][] rows = [[new DateOnly(2026, 12, 31), "=HYPERLINK(\"http://x\")", -1234.5m, 0.125m, true], [new DateOnly(1999, 1, 1), "a;b,\"c\"\n<&>č\u0001", 0.05m, 3, false], [null, "-5", null, null, null], [null, "'quoted", 1m, null, null]];
        foreach (var file in new[] { Xlsx.Write(columns, rows, "My & <list>"), Csv.Write(columns, rows, true), Csv.Write(columns, rows, false) })
        {
            var t = TableReader.Read(TableReader.Cells(file), Fields);
            Assert.Empty(t.Questions);
            Assert.Equal([-1234.50m, 0.05m, null, 1m], Column(t, "amount"));
            Assert.Equal([new DateOnly(2026, 12, 31), new DateOnly(1999, 1, 1), null, null], Column(t, "on"));
            Assert.Equal([0.125m, 3m, null, null], Column(t, "qty"));
            Assert.Equal([true, false, null, null], Column(t, "done"));
            Assert.Equal(["=HYPERLINK(\"http://x\")", "-5", "'quoted"], Column(t, "name").Where((_, i) => i != 1));
            Assert.StartsWith("a;b,\"c\"", (string)Column(t, "name")[1]!);
        }
        // No cell of a CSV starts like a formula, and none of an Excel file is one.
        Assert.DoesNotContain(";=", Encoding.UTF8.GetString(Csv.Write(columns, rows, true)));
        Assert.Contains("'-5", Encoding.UTF8.GetString(Csv.Write(columns, rows, true)));
        using var zip = new ZipArchive(new MemoryStream(Xlsx.Write(columns, rows, "x")));
        using var sheet = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = sheet.ReadToEnd();
        Assert.DoesNotContain("<f>", xml);
        Assert.Contains("s=\"4\" t=\"inlineStr\"><is><t xml:space=\"preserve\">=HYPERLINK", xml);
        Assert.Contains("<v>-1234.5</v>", xml);
    }

    private static byte[] Zip(params (string Name, string Text)[] parts)
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, true))
            foreach (var (name, text) in parts) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(text); }
        return file.ToArray();
    }
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static byte[] Book(string sheet, string strings = "<sst/>", string styles = "<styleSheet/>") => Zip(
        ("xl/workbook.xml", $"<workbook xmlns=\"{Main}\" xmlns:r=\"r\"><sheets><sheet name=\"H\" sheetId=\"1\" state=\"hidden\" r:id=\"a\"/><sheet name=\"S\" sheetId=\"2\" r:id=\"b\"/></sheets></workbook>"),
        ("xl/_rels/workbook.xml.rels", "<Relationships><Relationship Id=\"a\" Target=\"worksheets/h.xml\"/><Relationship Id=\"b\" Target=\"/xl/worksheets/s.xml\"/></Relationships>"),
        ("xl/worksheets/h.xml", "<worksheet><sheetData><row><c t=\"str\"><v>hidden</v></c></row></sheetData></worksheet>"),
        ("xl/worksheets/s.xml", sheet), ("xl/sharedStrings.xml", strings), ("xl/styles.xml", styles));

    [Fact]
    public void Excel_files_of_other_programs()
    {
        var file = Book("""
            <worksheet><sheetData><row r="1"><c r="A1" t="s"><v>0</v></c><c r="C1" t="s"><v>1</v></c></row><row r="2"/>
            <row r="3"><c r="A3" s="1"><v>46357</v></c><c r="B3" t="e"><v>#N/A</v></c><c r="C3" s="0"><f>1+1</f><v>12.339999999999999</v></c></row>
            <row r="4"><c r="A4" t="str"><v>2.12.2026</v></c><c r="C4" t="str"><v>1.000,5</v></c></row></sheetData></worksheet>
            """, "<sst><si><r><t>Da</t></r><r><t>te</t></r><rPh><t>no</t></rPh></si><si><t>Amount</t></si></sst>",
            "<styleSheet><numFmts><numFmt numFmtId=\"164\" formatCode=\"[$-424]d/\\ mmmm\\ yyyy\"/></numFmts><cellStyleXfs><xf numFmtId=\"14\"/></cellStyleXfs><cellXfs><xf numFmtId=\"2\"/><xf numFmtId=\"164\"/></cellXfs></styleSheet>");
        var t = TableReader.Read(TableReader.Cells(file), Fields);
        Assert.Equal([new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 2)], Column(t, "on"));
        Assert.Equal([12.34m, 1000.5m], Column(t, "amount"));
    }

    [Fact]
    public void Files_made_to_do_harm_are_refused()
    {
        // Entities in an Excel part, a part that grows without end, and too many rows.
        Assert.Throws<ImportException>(() => Xlsx.Read(Book("<!DOCTYPE x [<!ENTITY a \"b\">]><worksheet><sheetData><row><c t=\"str\"><v>&a;</v></c></row></sheetData></worksheet>")));
        var bomb = Book("<worksheet><sheetData><row><c t=\"inlineStr\"><is><t>" + new string(' ', 101 << 20) + "</t></is></c></row></sheetData></worksheet>");
        Assert.True(bomb.Length < 1 << 20);
        Assert.Contains("too large", Assert.Throws<ImportException>(() => Xlsx.Read(bomb)).Message);
        Assert.Contains("20 000", Assert.Throws<ImportException>(() => Table("Date;Amount\n" + string.Concat(Enumerable.Repeat("1.1.2026;1\n", 20_001)))).Message);
        Assert.Throws<ImportException>(() => BankFile.Read(U("<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><Document><BkToCstmrStmt><Stmt><Acct>&x;</Acct></Stmt></BkToCstmrStmt></Document>")));
        Assert.Throws<ImportException>(() => BankFile.Read(new byte[ImportLimits.Bytes + 1]));
        // Broken in the middle, empty, or something else.
        foreach (var wrong in new[] { "<Document><BkToCstmrStmt>", "<html></html>" }) Assert.Throws<ImportException>(() => BankFile.Read(U(wrong)));
        Assert.Throws<ImportException>(() => TableReader.Cells(Zip(("a.txt", "x"))));
        Assert.Throws<ImportException>(() => TableReader.Cells([(byte)'P', (byte)'K', 3, 4, 0, 0]));
        Assert.Contains("PDF", Assert.Throws<ImportException>(() => TableReader.Cells(U("%PDF-1.7"))).Message);
        Assert.Contains(".xlsx", Assert.Throws<ImportException>(() => TableReader.Cells([0xD0, 0xCF, 0x11, 0xE0, 0])).Message);
        Assert.Throws<ImportException>(() => TableReader.Cells([1, 0, 2, 0, 3]));
        Assert.Throws<ImportException>(() => TableReader.Read(TableReader.Cells([]), Fields));
        Assert.Throws<ImportException>(() => Table("Date;Amount\n"));
        // Thousands of opened tags without an end.
        Assert.Throws<ImportException>(() => BankFile.Read(U("<OFX>" + string.Concat(Enumerable.Repeat("<A>", 100_000)))));
    }

    // ---------- CAMT ----------
    internal const string Own = "SI27020100012345678", Shop = "SI56192001234567892", Savings = "SI25610000012345610";
    internal static string Camt(string version, string entries, string closing = "1234.56", string own = Own) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.{version}"><BkToCstmrStmt><GrpHdr><MsgId>M1</MsgId></GrpHdr><Stmt><Id>S1</Id>
        <Acct><Id><IBAN>{own}</IBAN></Id><Ccy>EUR</Ccy></Acct>
        <Bal><Tp><CdOrPrtry><Cd>OPBD</Cd></CdOrPrtry></Tp><Amt Ccy="EUR">1000.00</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>2026-12-01</Dt></Dt></Bal>
        <Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp><Amt Ccy="EUR">{closing}</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>2026-12-05</Dt></Dt></Bal>
        {entries}</Stmt></BkToCstmrStmt></Document>
        """.Trim();
    internal static string Ntry(string amount, bool debit, string day, string reference, string name = "", string iban = "", string text = "", string end = "NOTPROVIDED", bool newer = false, string status = "BOOK")
    {
        var side = debit ? "Cdtr" : "Dbtr";
        var nm = newer ? $"<Pty><Nm>{name}</Nm></Pty>" : $"<Nm>{name}</Nm>";
        return $"""
            <Ntry><Amt Ccy="EUR">{amount}</Amt><CdtDbtInd>{(debit ? "DBIT" : "CRDT")}</CdtDbtInd><Sts>{(newer ? $"<Cd>{status}</Cd>" : status)}</Sts><BookgDt><Dt>{day}</Dt></BookgDt><ValDt><Dt>{day}</Dt></ValDt>
            <AcctSvcrRef>{reference}</AcctSvcrRef><NtryDtls><TxDtls><Refs><EndToEndId>{end}</EndToEndId></Refs><RltdPties><{side}>{nm}</{side}><{side}Acct><Id><IBAN>{iban}</IBAN></Id></{side}Acct></RltdPties>
            <RmtInf><Ustrd>{text}</Ustrd></RmtInf></TxDtls></NtryDtls></Ntry>
            """;
    }

    [Theory]
    [InlineData("02", false)]
    [InlineData("08", true)]
    public void Camt_053_says_who_what_and_how_much(string version, bool newer)
    {
        var file = BankFile.Read(U(Camt(version, Ntry("35.20", true, "2026-12-02", "B1", "Elektro d.o.o.", Shop, "Račun 11/2026 &amp; obresti", "SI1212345678903", newer)
            + Ntry("300.00", false, "2026-12-03", "B2", "Ana", Savings, "Prenos", newer: newer) + Ntry("9.99", true, "2026-12-06", "B3", "Kino", "", "Rezervacija", newer: newer, status: "PDNG"))))!;
        Assert.Equal("CAMT.053", file.Format);
        var s = Assert.Single(file.Statements);
        Assert.Equal((Own, "EUR", new DateOnly(2026, 12, 5), 123_456L), (s.Account, s.Currency, s.ClosingOn, s.ClosingMinor));
        Assert.Equal(new BankRow("B1", new(2026, 12, 2), -3520, "EUR", "Elektro d.o.o.", Shop, "Račun 11/2026 & obresti", "SI1212345678903"), s.Rows[0]);
        Assert.Equal(("B2", 30_000L, Savings, (string?)null), (s.Rows[1].Ref, s.Rows[1].Minor, s.Rows[1].Iban, s.Rows[1].Reference));
        Assert.True(s.Rows[2].Pending);
    }

    [Fact]
    public void Camt_batches_returns_and_missing_references()
    {
        static string Tx(string amount, string name) => $"<TxDtls><Amt Ccy=\"EUR\">{amount}</Amt><RltdPties><Dbtr><Nm>{name}</Nm></Dbtr></RltdPties></TxDtls>";
        string Batch(string amount) => $"<Ntry><Amt Ccy=\"EUR\">{amount}</Amt><CdtDbtInd>CRDT</CdtDbtInd><Sts>BOOK</Sts><BookgDt><DtTm>2026-12-02T10:00:00+01:00</DtTm></BookgDt><AcctSvcrRef>X</AcctSvcrRef><NtryDtls>{Tx("10.00", "A")}{Tx("5.50", "B")}</NtryDtls></Ntry>";
        var rows = BankFile.Read(U(Camt("08", Batch("15.50"))))!.Statements[0].Rows;
        Assert.Equal([("X/1", 1000L, "A"), ("X/2", 550L, "B")], rows.Select(r => (r.Ref, r.Minor, r.Name!)));
        // Parts that don't add up stay one booking.
        Assert.Equal([1600L], BankFile.Read(U(Camt("08", Batch("16.00"))))!.Statements[0].Rows.Select(r => r.Minor));
        // Without a reference, or with one the bank gives to everything: the row's own mark, the same in every file, and two equal coffees are two.
        string Coffee(string reference) => Ntry("1.80", true, "2026-12-02", reference, "Kavarna");
        var a = BankFile.Read(U(Camt("02", Coffee("") + Coffee(""))))!.Statements[0].Rows;
        var b = BankFile.Read(U(Camt("02", Ntry("7.00", true, "2026-12-01", "", "Prej") + Coffee("") + Coffee("") + Coffee(""))))!.Statements[0].Rows;
        Assert.Equal(2, a.Select(r => r.Ref).Distinct().Count());
        Assert.Equal(a.Select(r => r.Ref), b.Skip(1).Take(2).Select(r => r.Ref));
        Assert.Equal(2, BankFile.Read(U(Camt("02", Coffee("SAME") + Coffee("SAME"))))!.Statements[0].Rows.Select(r => r.Ref).Distinct().Count());
        // A row without a day or an amount is told, not left out.
        Assert.NotNull(BankFile.Read(U(Camt("02", Ntry("abc", true, "2026-12-02", "Q"))))!.Statements[0].Rows[0].Problem);
        // The other two messages.
        Assert.Equal("CAMT.052", BankFile.Read(U(Camt("08", Coffee("1")).Replace("BkToCstmrStmt", "BkToCstmrAcctRpt").Replace("Stmt>", "Rpt>")))!.Format);
        Assert.Equal("CAMT.054", BankFile.Read(U(Camt("08", Coffee("1")).Replace("BkToCstmrStmt", "BkToCstmrDbtCdtNtfctn").Replace("Stmt>", "Ntfctn>")))!.Format);
    }

    // ---------- MT940 ----------
    [Fact]
    public void Mt940_with_numbered_pieces()
    {
        var file = BankFile.Read(U($"""
            :20:STARTUMSE
            :25:{Own}EUR
            :28C:00001/001
            :60F:C261130EUR1000,00
            :61:2612011202D35,20NDDTSI1212345678903//BANK1
            :86:105?00SEPA?109310?20EREF+SI1212345678903?21SVWZ+Racun 11/2026 za ele?22ktriko?30BANKSI2X?31{Shop}?32Elektro d.o.?33o.
            :61:2612311231RC5,NMSCNONREF
            :86:999?20Vracilo
            :61:2701021231C300,00NTRFNONREF//BANK3
            :86:166?20SVWZ+Prenos?31{Savings}?32Ana
            :62F:C261231EUR1259,80
            -
            """.Replace("\n", "\r\n")))!;
        Assert.Equal("MT940", file.Format);
        var s = Assert.Single(file.Statements);
        Assert.Equal((Own, "EUR", new DateOnly(2026, 12, 31), 125_980L), (s.Account, s.Currency, s.ClosingOn, s.ClosingMinor));
        Assert.Equal(new BankRow("BANK1", new(2026, 12, 2), -3520, "EUR", "Elektro d.o.o.", Shop, "Racun 11/2026 za elektriko", "SI1212345678903"), s.Rows[0]);
        Assert.Equal((-500L, "Vracilo"), (s.Rows[1].Minor, s.Rows[1].Text));
        Assert.Equal((new DateOnly(2026, 12, 31), 30_000L, Savings, "Ana"), (s.Rows[2].On, s.Rows[2].Minor, s.Rows[2].Iban, s.Rows[2].Name));
    }

    [Fact]
    public void Mt940_in_free_text_with_slashes_and_in_its_envelope()
    {
        var file = BankFile.Read(Encoding.Latin1.GetBytes($$"""
            {1:F01BANKSI2XAXXX0000000000}{2:I940BANKSI2XXXXN}{4:
            :20:940S261205
            :25:SI27 0201 0001 2345 678
            :60F:D261130EUR10,00
            :61:261201D12,00NMSC
            :86:ELEKTRO LJUBLJANA D.D.
            {{Shop}}
            SI12 1234567890120
            ELEKTRIKA 11/2026
            :61:2612021202C1,5NTRF//R2
            :86:/EREF/NOTPROVIDED/CNTP/{{Savings}}/BANKNL2A/ANA NOVAK///REMI/USTD//Dolg/
            :61:broken
            :86:nothing
            :62F:D261202EUR20,50
            -}
            """))!;
        var rows = Assert.Single(file.Statements).Rows;
        Assert.Equal(-2050, file.Statements[0].ClosingMinor);
        Assert.Equal((-1200L, "ELEKTRO LJUBLJANA D.D.", Shop, "SI121234567890120", "ELEKTRIKA 11/2026"), (rows[0].Minor, rows[0].Name, rows[0].Iban, rows[0].Reference, rows[0].Text));
        Assert.Equal((150L, "ANA NOVAK", Savings, "Dolg"), (rows[1].Minor, rows[1].Name, rows[1].Iban, rows[1].Text));
        Assert.Equal("This line cannot be read", rows[2].Problem);
    }

    // ---------- OFX ----------
    [Fact]
    public void Ofx_of_both_kinds_and_our_own()
    {
        const string old = """
            OFXHEADER:100
            DATA:OFXSGML
            VERSION:102

            <OFX><SIGNONMSGSRSV1><SONRS><STATUS><CODE>0<SEVERITY>INFO</STATUS></SONRS></SIGNONMSGSRSV1>
            <BANKMSGSRSV1><STMTTRNRS><TRNUID>1<STMTRS><CURDEF>EUR<BANKACCTFROM><BANKID>1<ACCTID>12345<ACCTTYPE>CHECKING</BANKACCTFROM>
            <BANKTRANLIST><DTSTART>20261201<DTEND>20261231
            <STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261202120000[-5:EST]<TRNAMT>-35.20<FITID>F1<NAME>Bar &amp; Grill<MEMO></STMTTRN>
            <STMTTRN><TRNTYPE>CREDIT<DTPOSTED>20261203<TRNAMT>+300,00<FITID>F2<NAME>Ana<MEMO>Prenos</STMTTRN>
            </BANKTRANLIST><LEDGERBAL><BALAMT>1264.80<DTASOF>20261231</LEDGERBAL></STMTRS></STMTTRNRS></BANKMSGSRSV1></OFX>
            """;
        var s = Assert.Single(BankFile.Read(U(old))!.Statements);
        Assert.Equal(("12345", "EUR", new DateOnly(2026, 12, 31), 126_480L), (s.Account, s.Currency, s.ClosingOn, s.ClosingMinor));
        Assert.Equal([("F1", new DateOnly(2026, 12, 2), -3520L, "Bar & Grill", null), ("F2", new DateOnly(2026, 12, 3), 30_000L, "Ana", "Prenos")], s.Rows.Select(r => (r.Ref, r.On, r.Minor, r.Name, r.Text)));

        var mine = BankFile.WriteOfx([
            new("a1", "EUR", false, new(2026, 12, 1), new(2026, 12, 31), 5000, [("e1", new(2026, 12, 2), -1234, "Ime <&> dolgo, ki ima vec kot dvaintrideset crk", "Opomba"), ("e2", new(2026, 12, 3), 5, null, null)]),
            new("a2", "USD", true, new(2026, 12, 1), new(2026, 12, 31), -1, [])], new DateTime(2026, 12, 31));
        var back = BankFile.Read(mine)!.Statements;
        Assert.Equal([("a1", "EUR", 5000L), ("a2", "USD", -1L)], back.Select(x => (x.Account, x.Currency!, x.ClosingMinor!.Value)));
        Assert.Equal((-1234L, "e1", "Ime <&> dolgo, ki ima vec kot dvaintrideset crk - Opomba"), (back[0].Rows[0].Minor, back[0].Rows[0].Ref, back[0].Rows[0].Text));
        System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(mine));
    }

    // ---------- which rows are known ----------
    private static readonly Guid Main1 = Guid.NewGuid(), Other = Guid.NewGuid();
    private static MatchRow Row(int n, string reference, int day, long minor, string? name = null, string? iban = null) => new(n, Main1, reference, new(2026, 12, day), minor, name, iban);
    private static Candidate Entry(Guid id, int day, long minor, string? name = null, Guid? account = null, string kind = "expense") => new(id, account ?? Main1, new(2026, 12, day), minor, name, kind, true);
    private static readonly Dictionary<string, Guid> None = [];

    [Fact]
    public void Rows_find_their_entries_once()
    {
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // Known by reference, also when it was deleted; the day after for the day after.
        var found = BankMatch.Find([Row(1, "r1", 2, -500), Row(2, "r2", 2, -700), Row(3, "r3", 4, -180), Row(4, "r4", 5, -180), Row(5, "r5", 5, -180), Row(6, "r6", 20, -180)],
            [new(Main1, "r1", a), new(Main1, "r2", null)], [Entry(a, 2, -500), Entry(b, 4, -180), Entry(c, 5, -180)], None);
        Assert.Equal([("there", a), ("deleted", null), ("same", b), ("same", c), ("new", (Guid?)null), ("new", null)], found.Select(f => (f.Status, f.Entry)));
        Assert.All(found.Take(1).Concat(found.Skip(2)), f => Assert.True(f.Clear));
        // Four days apart, or two days that could both be meant: a question.
        Assert.False(BankMatch.Find([Row(1, "x", 9, -500)], [], [Entry(a, 5, -500)], None)[0].Clear);
        Assert.False(BankMatch.Find([Row(1, "x", 5, -500)], [], [Entry(a, 4, -500), Entry(b, 7, -500)], None)[0].Clear);
        Assert.Equal((b, true), (BankMatch.Find([Row(1, "x", 5, -500, "LIPA LJUBLJANA")], [], [Entry(a, 4, -500, "Kino"), Entry(b, 4, -500, "Lipa")], None)[0].Entry, true));
        Assert.Equal("new", BankMatch.Find([Row(1, "x", 12, -500)], [], [Entry(a, 5, -500)], None)[0].Status);
        // From another kind of file on the very day: the same. A day later: not.
        Assert.Equal("same", BankMatch.Find([Row(1, "h:1", 2, -500)], [new(Main1, "r1", a)], [Entry(a, 2, -500)], None)[0].Status);
        Assert.Equal("new", BankMatch.Find([Row(1, "h:1", 3, -500)], [new(Main1, "r1", a)], [Entry(a, 2, -500)], None)[0].Status);
        Assert.Equal("new", BankMatch.Find([Row(1, "r1", 2, -500), Row(2, "r2", 2, -500)], [new(Main1, "r1", a)], [Entry(a, 2, -500)], None)[1].Status);
        // The other half of a transfer: certain by the account number, else asked.
        Entry(d, 3, -300, account: Other);
        var half = BankMatch.Find([Row(1, "x", 4, 300, "Ana", Savings)], [], [Entry(d, 3, -300, account: Other)], new Dictionary<string, Guid> { [Savings] = Other })[0];
        Assert.Equal(("other-side", true, d, Other), (half.Status, half.Clear, half.Entry!.Value, half.Other!.Value));
        Assert.False(BankMatch.Find([Row(1, "x", 4, 300, "Ana")], [], [Entry(d, 3, -300, account: Other)], None)[0].Clear);
        // Already entered as a transfer: the same.
        Assert.Equal("same", BankMatch.Find([Row(1, "x", 4, 300)], [], [Entry(d, 3, 300, kind: "transfer")], None)[0].Status);
        Assert.Equal(("new", Other), (BankMatch.Find([Row(1, "x", 4, 300, null, Savings)], [], [], new Dictionary<string, Guid> { [Savings] = Other })[0] is var n ? (n.Status, n.Other!.Value) : default));
    }
}
