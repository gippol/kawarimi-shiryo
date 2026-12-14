using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Detection.Ner;
using KawarimiShiryo.Core.Export;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;
using A = DocumentFormat.OpenXml.Drawing;
using Cust = DocumentFormat.OpenXml.CustomProperties;
using P = DocumentFormat.OpenXml.Presentation;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using S = DocumentFormat.OpenXml.Spreadsheet;
using VT = DocumentFormat.OpenXml.VariantTypes;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KawarimiShiryo.Core.Tests;

/// <summary>セキュリティレビュー（docs/security-review-2026-12-15.md）の指摘が直っていることを確かめる。</summary>
public class SecurityReviewTests
{
    private static (SecretCatalog Catalog, ExportSession Session) Export(TempDir dir, IReadOnlyList<DictionaryTerm>? dict = null, Action<SecretCatalog>? tamper = null)
    {
        var scan = new FileScanner().Scan(dir.Input);
        var catalog = TestSupport.BuildCatalog(scan, dict);
        tamper?.Invoke(catalog);
        return (catalog, TestSupport.CreateExporter(dict).Export(scan, catalog, dir.Output));
    }

    /// <summary>ZIP の中の XML をすべてつなげた文字列（文字参照は戻さない、生のまま）。</summary>
    private static string RawPackageText(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return string.Concat(zip.Entries.Where(e => e.FullName.EndsWith(".xml") || e.FullName.EndsWith(".rels"))
            .Select(e => new StreamReader(e.Open()).ReadToEnd()));
    }

    // 1-1
    [Fact]
    public void Excelのふりがなに元の読みを残さない()
    {
        using var dir = new TempDir();
        var path = dir.In("名簿.xlsx");
        TestSupport.CreateXlsx(path, "名簿", [["氏名", "部署"], ["高瀬 直人", "営業"]]);
        using (var doc = SpreadsheetDocument.Open(path, true))
        {
            var item = doc.WorkbookPart!.SharedStringTablePart!.SharedStringTable!.Elements<S.SharedStringItem>()
                .First(i => i.InnerText == "高瀬 直人");
            item.Append(new S.PhoneticRun(new S.Text("タカセ ナオト")) { BaseTextStartIndex = 0, EndingBaseIndex = 5 });
            item.Append(new S.PhoneticProperties { FontId = 1 });
        }

        var (_, session) = Export(dir);
        Assert.Empty(session.Findings);
        var final = session.Commit();

        var raw = RawPackageText(Path.Combine(final, "名簿.xlsx"));
        Assert.DoesNotContain("高瀬", raw);
        Assert.DoesNotContain("タカセ", raw);
    }

    // 1-2
    [Fact]
    public void 埋め込みファイルを含むOfficeファイルは出力しない()
    {
        using var dir = new TempDir();
        var path = dir.In("埋め込み.docx");
        TestSupport.CreateDocx(path, body => body.Append(TestSupport.Para("本文")));
        using (var doc = WordprocessingDocument.Open(path, true))
        {
            var embedded = doc.MainDocumentPart!.AddEmbeddedPackagePart(EmbeddedPackagePartType.Xlsx);
            embedded.FeedData(new MemoryStream([1, 2, 3]));
        }

        var scan = new FileScanner().Scan(dir.Input);
        Assert.Empty(scan.Files);
        var skipped = Assert.Single(scan.Skipped);
        Assert.Equal(SkipReason.UnsafeContent, skipped.Reason);
    }

    // 1-2・1-3
    [Fact]
    public void Wordの変更履歴とサムネイルに元の値を残さない()
    {
        using var dir = new TempDir();
        var path = dir.In("履歴.docx");
        TestSupport.CreateDocx(path, body =>
        {
            body.Append(new W.Paragraph(
                new W.InsertedRun(new W.Run(new W.Text("追記しました"))) { Author = "三枝 玲奈", Id = "1" },
                new W.DeletedRun(new W.Run(new W.DeletedText("担当は三枝 玲奈です"))) { Author = "三枝 玲奈", Id = "2" }));
            body.Append(TestSupport.Para("三枝 玲奈 が確認しました"));
        });
        using (var doc = WordprocessingDocument.Open(path, true))
        {
            var thumbnail = doc.AddThumbnailPart(ThumbnailPartType.Jpeg);
            thumbnail.FeedData(new MemoryStream(Encoding.UTF8.GetBytes("三枝 玲奈 の画面")));
        }

        var (_, session) = Export(dir, [new DictionaryTerm("三枝 玲奈", SecretCategory.Person)]);
        Assert.Empty(session.Findings);
        var final = session.Commit();

        var output = Path.Combine(final, "履歴.docx");
        Assert.DoesNotContain("三枝", RawPackageText(output));
        using var result = WordprocessingDocument.Open(output, false);
        Assert.Null(result.ThumbnailPart);
        Assert.All(result.MainDocumentPart!.Document!.Descendants<W.InsertedRun>(), r => Assert.Equal("Anonymous", r.Author?.Value));
    }

    // 1-8
    [Fact]
    public void ユーザー設定のプロパティと代替テキストも置き換える()
    {
        using var dir = new TempDir();
        var path = dir.In("地図.docx");
        TestSupport.CreateDocx(path, body =>
        {
            body.Append(TestSupport.Para("株式会社オリオン電機 への訪問"));
            body.Append(new W.Paragraph(new W.Run(new W.Drawing(new DW.Inline(
                new DW.DocProperties { Id = 1U, Name = "図 1", Description = "株式会社オリオン電機 の地図" })))));
        });
        using (var doc = WordprocessingDocument.Open(path, true))
        {
            var custom = doc.AddCustomFilePropertiesPart();
            custom.Properties = new Cust.Properties(new Cust.CustomDocumentProperty(new VT.VTLPWSTR("株式会社オリオン電機"))
            {
                FormatId = "{D5CDD505-2E9C-101B-9397-08002B2CF9AE}",
                PropertyId = 2,
                Name = "顧客",
            });
        }

        var (_, session) = Export(dir);
        Assert.Empty(session.Findings);
        var final = session.Commit();
        Assert.DoesNotContain("オリオン", RawPackageText(Path.Combine(final, "地図.docx")));
    }

    // 1-7
    [Fact]
    public void PowerPointのマスターとレイアウトの文字も置き換える()
    {
        using var dir = new TempDir();
        var path = dir.In("提案.pptx");
        TestSupport.CreatePptx(path, "株式会社オリオン電機 様 ご提案");
        using (var doc = PresentationDocument.Open(path, true))
        {
            var pres = doc.PresentationPart!;
            var master = pres.AddNewPart<SlideMasterPart>();
            master.SlideMaster = new P.SlideMaster(new P.CommonSlideData(ShapeTree("© 株式会社オリオン電機")));
            var layout = master.AddNewPart<SlideLayoutPart>();
            layout.SlideLayout = new P.SlideLayout(new P.CommonSlideData(ShapeTree("株式会社オリオン電機 社外秘")));
        }

        var (_, session) = Export(dir);
        Assert.Empty(session.Findings);
        var final = session.Commit();
        Assert.DoesNotContain("オリオン", RawPackageText(Path.Combine(final, "提案.pptx")));
    }

    private static P.ShapeTree ShapeTree(string text) =>
        new(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1, Name = "" },
                new P.NonVisualGroupShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(),
            new P.Shape(
                new P.NonVisualShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 2, Name = "Footer" },
                    new P.NonVisualShapeDrawingProperties(),
                    new P.ApplicationNonVisualDrawingProperties()),
                new P.ShapeProperties(),
                new P.TextBody(new A.BodyProperties(), new A.Paragraph(new A.Run(new A.Text(text))))));

    // 2-1
    [Fact]
    public void 置き換え漏れた短い値は検証で止まる()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("メモ.txt"), "AOT の案件です", new UTF8Encoding(false));
        var dict = new[] { new DictionaryTerm("AOT", SecretCategory.Company) };

        // 置き換え漏れを起こすため、出現箇所を消してから書き出す
        var (_, session) = Export(dir, dict, catalog => catalog.Find("AOT")!.Occurrences.Clear());

        var finding = Assert.Single(session.Findings);
        Assert.Equal(FindingKind.Remaining, finding.Kind);
        Assert.Equal("AOT", finding.Value);
    }

    // 2-2・2-3
    [Fact]
    public void 生のXMLはcustomXmlも文字参照もタグの分割も確かめる()
    {
        using var dir = new TempDir();
        var path = dir.In("差し込み.docx");
        TestSupport.CreateDocx(path, body => body.Append(TestSupport.Para("株式会社オリオン電機 御中")));
        using (var doc = WordprocessingDocument.Open(path, true))
        {
            var custom = doc.MainDocumentPart!.AddCustomXmlPart(CustomXmlPartType.CustomXml);
            // 「社」を文字参照で書き、「株式会」と「社オリオン電機」をタグで分ける
            custom.FeedData(new MemoryStream(Encoding.UTF8.GetBytes("<root><a>株式会</a><b>&#x793E;オリオン電機</b></root>")));
        }

        var (_, session) = Export(dir);
        var finding = Assert.Single(session.Findings);
        Assert.Equal(FindingKind.RawRemaining, finding.Kind);
        Assert.StartsWith("customXml/", finding.Location);
    }

    [Fact]
    public void customXmlで照合しないのはプロパティだけ()
    {
        Assert.True(Verifier.IsInternalEntry("customXml/itemProps1.xml"));
        Assert.True(Verifier.IsInternalEntry("customXml/_rels/item1.xml.rels"));
        Assert.True(Verifier.IsInternalEntry("[Content_Types].xml"));
        Assert.False(Verifier.IsInternalEntry("customXml/item1.xml"));
    }

    // 4-1
    [Theory]
    [InlineData("..", "_")]
    [InlineData(".", "_")]
    [InlineData("CON", "_CON")]
    [InlineData("nul", "_nul")]
    [InlineData("COM1", "_COM1")]
    [InlineData("報告書.", "報告書_")]
    [InlineData("Person_001", "Person_001")]
    [InlineData("CONSOLE", "CONSOLE")]
    public void パスの各部分を安全な名前にする(string name, string expected)
    {
        Assert.Equal(expected, DummyGenerator.SafePathSegment(name));
    }

    [Fact]
    public void 書き込み先がフォルダの外になるパスは断る()
    {
        var root = Path.Combine(Path.GetTempPath(), "kawarimi-root");
        Assert.Throws<InvalidOperationException>(() => Exporter.EnsureInside(root, Path.Combine("..", "outside.txt")));
        Assert.StartsWith(root, Exporter.EnsureInside(root, Path.Combine("sub", "inside.txt")));
    }

    // 5-1
    [Fact]
    public void テキストファイルのPEMの秘密鍵はブロックごと置き換える()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("鍵.txt"), string.Join("\n",
            "サーバーの鍵:",
            "-----BEGIN RSA PRIVATE KEY-----",
            "MIIEowIBAAKCAQEA7VJTUt9Us8cKjMZR4mXHhAbCdEfGhIjKlMnOpQrStUvWxYz",
            "Zx9Q",
            "-----END RSA PRIVATE KEY-----",
            "以上"), new UTF8Encoding(false));

        var (catalog, session) = Export(dir);
        Assert.Contains(catalog.Entries, e => e.Category == SecretCategory.PrivateKey);
        Assert.True(session.Findings.Count == 0, string.Join(" / ", session.Findings.Select(f => $"{f.Kind} {f.Location} [{f.Value}] {f.Detail}")));
        Assert.Empty(session.Findings);
        var final = session.Commit();

        var text = File.ReadAllText(Path.Combine(final, "鍵.txt"));
        Assert.DoesNotContain("MIIE", text);
        Assert.DoesNotContain("Zx9Q", text);
        Assert.Contains("DUMMY_PRIVATE_KEY_001", text);
        Assert.StartsWith("サーバーの鍵:", text);
        Assert.EndsWith("以上", text);
    }

    // 5-2
    [Fact]
    public void 表のマイナンバーの列の値を置き換える()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("名簿.csv"), "社員番号,氏名,マイナンバー\n1001,山田 太郎,1234 5678 9018\n", new UTF8Encoding(false));

        var (_, session) = Export(dir);
        var final = session.Commit();
        Assert.DoesNotContain("1234 5678 9018", File.ReadAllText(Path.Combine(final, "名簿.csv")));
    }

    // L-2
    [Fact]
    public void CSVの置き換え後の値に区切り文字があれば引用符で囲む()
    {
        var handler = new DelimitedTextHandler();
        var input = Encoding.UTF8.GetBytes("名前,メモ\nX,ok\n");
        var output = Encoding.UTF8.GetString(handler.Rewrite("a.csv", input, new ReplaceEditor("X", "a,\"b\"")));
        Assert.Equal("名前,メモ\n\"a,\"\"b\"\"\",ok\n", output);
    }

    // L-3
    [Theory]
    [InlineData("=Sheet1!A1", "='Company_001'!A1")]
    [InlineData("='Sheet1'!A1+1", "='Company_001'!A1+1")]
    [InlineData("=MySheet1!A1", "=MySheet1!A1")]
    [InlineData("=[1]Sheet1!A1", "=[1]Sheet1!A1")]
    [InlineData("=SUM(Sheet1!A1,Sheet2!B2)", "=SUM('Company_001'!A1,Sheet2!B2)")]
    public void シート名の変更は別のシートの参照を書き換えない(string formula, string expected)
    {
        var rewrite = ExcelHandler.SheetReferenceRewriter(new Dictionary<string, string> { ["Sheet1"] = "Company_001" });
        Assert.Equal(expected, rewrite(formula));
    }

    // L-6
    [Theory]
    [InlineData(1, "192.0.2.1")]
    [InlineData(762, "203.0.113.254")]
    [InlineData(763, "198.18.0.1")]
    [InlineData(1017, "198.18.1.1")]
    public void IPv4のダミーは予約されたアドレスだけを使う(int n, string expected)
    {
        Assert.Equal(expected, DummyGenerator.TestNetAddress(n));
    }

    [Fact]
    public void 空のラベルで例外にならない()
    {
        Assert.False(ContextRule.ContainsLabel("パスワード", string.Empty));
    }

    // 8-3
    [Fact]
    public void 外部NERが応答しなければ時間で打ち切る()
    {
        using var toServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var silentServerOutput = new AnonymousPipeClientStream(PipeDirection.Out, fromServer.ClientSafePipeHandle);

        Assert.Throws<TimeoutException>(() => new ProcessNerEngine(
            new StreamWriter(toServer), new StreamReader(fromServer), startupTimeout: TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>テキスト片の中の値を別の値に置き換えるだけの編集（テスト用）。</summary>
    private sealed class ReplaceEditor(string from, string to) : ITextEditor
    {
        public bool ApplyForcedMasks => false;

        public IReadOnlyList<TextEdit> GetEdits(string segmentId, PartKind kind, string text)
        {
            var index = text.IndexOf(from, StringComparison.Ordinal);
            return index < 0 ? [] : [new TextEdit(index, from.Length, to)];
        }
    }
}
