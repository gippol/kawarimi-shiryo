using System.IO.Compression;
using DocumentFormat.OpenXml.Packaging;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Export;
using KawarimiShiryo.Core.Extraction;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace KawarimiShiryo.Core.Tests;

public class ExportTests
{
    private static (ScanResult Scan, SecretCatalog Catalog, ExportSession Session) Run(TempDir dir, IEnumerable<DictionaryTerm>? dict = null)
    {
        var scan = new FileScanner().Scan(dir.Input);
        var catalog = TestSupport.BuildCatalog(scan, dict);
        var session = TestSupport.CreateExporter(dict).Export(scan, catalog, dir.Output);
        return (scan, catalog, session);
    }

    private static string AllText(string root) =>
        string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).SelectMany(f =>
        {
            var handler = new FileScanner().FindHandler(f)!;
            return handler.Extract(Path.GetFileName(f), File.ReadAllBytes(f)).Select(s => s.Text);
        }));

    [Fact]
    public void Wordの複数ランにまたがる値も置換し書式を保つ()
    {
        using var dir = new TempDir();
        TestSupport.CreateDocx(dir.In("報告.docx"), body =>
        {
            body.Append(TestSupport.Para("TEL 03-55", "55-0181 まで"));
            body.Append(TestSupport.Para("連絡先は rena.saegusa@corp.example です"));
        });

        var (_, _, session) = Run(dir);
        Assert.Empty(session.Findings);
        var final = session.Commit();

        var text = TestSupport.WordText(Path.Combine(final, "報告.docx"));
        Assert.Contains("03-0000-0001", text);
        Assert.Contains("user001@example.com", text);
        Assert.DoesNotContain("5555", text);

        using var doc = WordprocessingDocument.Open(Path.Combine(final, "報告.docx"), false);
        Assert.Equal("Anonymous", doc.PackageProperties.Creator);
        // ランの数は変わらない（書式を保つ）
        Assert.Equal(2, doc.MainDocumentPart!.Document!.Body!.Elements<DocumentFormat.OpenXml.Wordprocessing.Paragraph>().First().Elements<DocumentFormat.OpenXml.Wordprocessing.Run>().Count());
    }

    [Fact]
    public void Wordの表は列見出しの文脈で値を拾う()
    {
        using var dir = new TempDir();
        TestSupport.CreateDocx(dir.In("設定.docx"), body => body.Append(TestSupport.Table(
            ["拠点", "SSID", "型番"],
            ["本社", "corp-wifi-5G", "KVE-8200"])));

        var (_, catalog, session) = Run(dir);
        Assert.Contains(catalog.Entries, e => e.Key == "corp-wifi-5G" && e.Category == SecretCategory.Ssid);
        Assert.Contains(catalog.Entries, e => e.Key == "KVE-8200" && e.Category == SecretCategory.Model);
        var final = session.Commit();
        var text = TestSupport.WordText(Path.Combine(final, "設定.docx"));
        Assert.DoesNotContain("corp-wifi-5G", text);
        Assert.Contains("SSID-DUMMY-001", text);
    }

    [Fact]
    public void Excelのセルは文脈で拾い共有文字列に元の値を残さない()
    {
        using var dir = new TempDir();
        TestSupport.CreateXlsx(dir.In("拠点.xlsx"), "拠点一覧",
        [
            ["拠点", "郵便番号", "SSID", "備考"],
            ["本社", "650-0000", "corp-wifi-5G", "〒650-0000"],
            ["支社", "650-0000", "guest-net", "本社と同じ"],
        ]);

        var (_, catalog, session) = Run(dir);
        Assert.Empty(session.Findings);
        Assert.Equal(3, catalog.Find("650-0000")!.Occurrences.Count);
        var final = session.Commit();

        using var doc = SpreadsheetDocument.Open(Path.Combine(final, "拠点.xlsx"), false);
        var wb = doc.WorkbookPart!;
        var sst = wb.SharedStringTablePart!.SharedStringTable!.InnerText;
        Assert.DoesNotContain("650-0000", sst);
        Assert.DoesNotContain("corp-wifi-5G", sst);
        var cells = wb.WorksheetParts.Single().Worksheet!.Descendants<S.Cell>().ToList();
        var b2 = cells.Single(c => c.CellReference == "B2");
        Assert.Equal(S.CellValues.InlineString, b2.DataType!.Value);
        Assert.Equal("000-0001", b2.InlineString!.InnerText);
        // 置換の無いセルは共有文字列のまま
        Assert.Equal(S.CellValues.SharedString, cells.Single(c => c.CellReference == "A2").DataType!.Value);
    }

    [Fact]
    public void PowerPointのテキストを置換する()
    {
        using var dir = new TempDir();
        TestSupport.CreatePptx(dir.In("提案.pptx"), "担当：三枝 玲奈", "サーバー 192.168.10.25");

        var (_, _, session) = Run(dir);
        var final = session.Commit();
        var text = AllText(final);
        Assert.Contains("Person_001", text);
        Assert.Contains("192.0.2.1", text);
        Assert.DoesNotContain("192.168.10.25", text);
    }

    [Fact]
    public void ファイル名とフォルダ名の機密も置き換える()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.In("オリオン電機"));
        File.WriteAllText(dir.In(Path.Combine("オリオン電機", "オリオン電機_議事録.txt")), "オリオン電機との打ち合わせ");

        var (_, _, session) = Run(dir, [new DictionaryTerm("オリオン電機", SecretCategory.Company)]);
        var file = Assert.Single(session.Files);
        Assert.Equal(Path.Combine("Company_001", "Company_001_議事録.txt"), file.OutputPath);
    }

    [Fact]
    public void 読めないファイルとロックファイルは出力しない()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("メモ.txt"), "TEL 03-5555-0181");
        File.WriteAllText(dir.In(".~lock.報告.docx#"), ",三枝 玲奈,PC01,13.12.2026;");
        File.WriteAllText(dir.In("~$報告.docx"), "owner");
        File.WriteAllBytes(dir.In("画像.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllBytes(dir.In("壊れた.docx"), [0x50, 0x4B, 0x03, 0x04, 0x00]);
        File.WriteAllBytes(dir.In("暗号化.xlsx"), [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0]);

        var (scan, _, session) = Run(dir);
        Assert.Contains(scan.Skipped, s => s.RelativePath.StartsWith(".~lock.") && s.Reason == SkipReason.LockFile);
        Assert.Contains(scan.Skipped, s => s.RelativePath.StartsWith("~$") && s.Reason == SkipReason.LockFile);
        Assert.Contains(scan.Skipped, s => s.RelativePath == "画像.png" && s.Reason == SkipReason.Unsupported);
        Assert.Contains(scan.Skipped, s => s.RelativePath == "壊れた.docx" && s.Reason == SkipReason.ParseFailed);
        Assert.Contains(scan.Skipped, s => s.RelativePath == "暗号化.xlsx" && s.Reason == SkipReason.Encrypted);

        var final = session.Commit();
        Assert.Equal(["メモ.txt"], Directory.EnumerateFiles(final, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void ほかのアプリが開いているファイルも読める()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("メモ.txt"), "TEL 03-5555-0181");
        using var locked = new FileStream(dir.In("メモ.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var scan = new FileScanner().Scan(dir.Input);
        Assert.Single(scan.Files);
    }

    [Fact]
    public void スキャン後に変わったファイルは出力しない()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("メモ.txt"), "TEL 03-5555-0181");
        var scan = new FileScanner().Scan(dir.Input);
        var catalog = TestSupport.BuildCatalog(scan);
        File.WriteAllText(dir.In("メモ.txt"), "TEL 03-5555-0181 と 090-1234-5678");

        var session = TestSupport.CreateExporter().Export(scan, catalog, dir.Output);
        Assert.Empty(session.Files);
        Assert.Contains(session.Skipped, s => s.Reason == SkipReason.ChangedAfterScan);
    }

    [Fact]
    public void 入力ファイルは書き換えない()
    {
        using var dir = new TempDir();
        TestSupport.CreateDocx(dir.In("報告.docx"), body => body.Append(TestSupport.Para("TEL 03-5555-0181")));
        var before = File.ReadAllBytes(dir.In("報告.docx"));
        Run(dir).Session.Commit();
        Assert.Equal(before, File.ReadAllBytes(dir.In("報告.docx")));
    }

    [Fact]
    public void 検証で見つかったものを確認するまで確定できない()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("メモ.txt"), "TEL 03-5555-0181");
        var scan = new FileScanner().Scan(dir.Input);
        var catalog = TestSupport.BuildCatalog(scan);
        // 利用者が除外した値は置換されないが、検出器を当て直しても「除外済み」として扱う
        catalog.Entries[0].Status = EntryStatus.Excluded;
        var session = TestSupport.CreateExporter().Export(scan, catalog, dir.Output);
        Assert.Empty(session.Findings);

        // 一覧に無い値が残っていれば新たな検出として止まる
        var empty = new CatalogBuilder { Rules = TestSupport.DefaultRules }.Build(new ScanResult { InputRoot = dir.Input, Files = [], Skipped = [] });
        var session2 = TestSupport.CreateExporter().Export(scan, empty, Path.Combine(dir.Path, "out2"));
        var finding = Assert.Single(session2.Findings);
        Assert.Equal(FindingKind.NewDetection, finding.Kind);
        Assert.False(session2.CanCommit);
        Assert.Throws<InvalidOperationException>(() => session2.Commit());
        finding.Acknowledged = true;
        Assert.True(session2.CanCommit);
    }

    [Fact]
    public void 図形などテキストとして扱わない部分に残った値は生のXMLで見つける()
    {
        using var dir = new TempDir();
        TestSupport.CreateDocx(dir.In("報告.docx"), body => body.Append(TestSupport.Para("TEL 03-5555-0181")));
        // 本文以外のパーツ（ここではグロッサリー相当の独自パーツ）に同じ値を入れる
        using (var zip = ZipFile.Open(dir.In("報告.docx"), ZipArchiveMode.Update))
        {
            var entry = zip.CreateEntry("word/charts/chart1.xml");
            using var w = new StreamWriter(entry.Open());
            w.Write("<c:chartSpace><c:v>03-5555-0181</c:v></c:chartSpace>");
        }

        var (_, _, session) = Run(dir);
        var finding = Assert.Single(session.Findings);
        Assert.Equal(FindingKind.RawRemaining, finding.Kind);
        Assert.Equal("word/charts/chart1.xml", finding.Location);
    }

    [Fact]
    public void 出力先は入力フォルダの外にする()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("メモ.txt"), "x");
        var scan = new FileScanner().Scan(dir.Input);
        var catalog = TestSupport.BuildCatalog(scan);
        Assert.Throws<InvalidOperationException>(() => TestSupport.CreateExporter().Export(scan, catalog, dir.In("out")));
    }

    [Fact]
    public void 文字コードを保って書き戻す()
    {
        using var dir = new TempDir();
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var sjis = System.Text.Encoding.GetEncoding(932);
        File.WriteAllBytes(dir.In("sjis.txt"), sjis.GetBytes("担当：三枝 玲奈\r\nTEL 03-5555-0181\r\n"));

        var final = Run(dir).Session.Commit();
        var text = sjis.GetString(File.ReadAllBytes(Path.Combine(final, "sjis.txt")));
        Assert.Equal("担当：Person_001\r\nTEL 03-0000-0001\r\n", text);
    }

    [Fact]
    public void CSVは1行目を列見出しとして扱う()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("機器.csv"), "拠点,SSID,パスワード\n本社,corp-wifi-5G,Corp#2024wifi\n");

        var (_, catalog, session) = Run(dir);
        Assert.Contains(catalog.Entries, e => e.Category == SecretCategory.Ssid);
        Assert.Contains(catalog.Entries, e => e.Category == SecretCategory.Password);
        var text = File.ReadAllText(Path.Combine(session.Commit(), "機器.csv"));
        Assert.Equal("拠点,SSID,パスワード\n本社,SSID-DUMMY-001,DummyPass001\n", text);
    }
}
