using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Export;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Projects;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KawarimiShiryo.Core.Tests;

internal static class TestSupport
{
    private static RuleSet? _defaultRules;

    public static string DefaultRulesPath => Path.Combine(AppContext.BaseDirectory, "Rules", "default-rules.toml");

    public static RuleSet DefaultRules => _defaultRules ??= RuleSetLoader.LoadFiles(DefaultRulesPath);

    public static string StagingRoot => Path.Combine(Path.GetTempPath(), "secretmasker-tests", "staging");

    public static TextSegment Segment(string text, string id = "f#0", PartKind kind = PartKind.Body, SegmentContext? context = null) =>
        new(id, "f.txt", "1行目", kind, context ?? SegmentContext.Empty, text, Text.TextNormalizer.Normalize(text));

    public static SecretCatalog BuildCatalog(ScanResult scan, IEnumerable<DictionaryTerm>? dictionary = null, IReadOnlySet<string>? exclusions = null, MappingTable? mapping = null) =>
        new CatalogBuilder
        {
            Rules = DefaultRules,
            Dictionary = dictionary?.ToList() ?? [],
            Exclusions = exclusions ?? new HashSet<string>(),
            Mapping = mapping ?? new MappingTable(),
        }.Build(scan);

    public static Exporter CreateExporter(IEnumerable<DictionaryTerm>? dictionary = null)
    {
        var builder = new CatalogBuilder { Rules = DefaultRules, Dictionary = dictionary?.ToList() ?? [] };
        // 検証前の一時フォルダは、利用者のプロファイル（本物のデータフォルダ）ではなくテスト用の場所に作る
        return new Exporter(new Verifier(new FileScanner(), builder.CreateDetectors(), DefaultRules), StagingRoot);
    }

    public static void CreateDocx(string path, Action<W.Body> build)
    {
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new W.Document(new W.Body());
        build(main.Document.Body!);
        doc.PackageProperties.Creator = "三枝 玲奈";
    }

    public static W.Paragraph Para(params string[] runs) =>
        new(runs.Select(r => new W.Run(new W.Text(r) { Space = SpaceProcessingModeValues.Preserve })));

    public static W.Table Table(params string[][] rows) =>
        new(rows.Select(r => new W.TableRow(r.Select(c => new W.TableCell(Para(c))))));

    /// <summary>共有文字列を使う xlsx（Excel が保存する形と同じ）。</summary>
    public static void CreateXlsx(string path, string sheetName, string?[][] rows)
    {
        using var doc = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var wb = doc.AddWorkbookPart();
        wb.Workbook = new S.Workbook();
        var sst = wb.AddNewPart<SharedStringTablePart>();
        sst.SharedStringTable = new S.SharedStringTable();
        var strings = new List<string>();

        var ws = wb.AddNewPart<WorksheetPart>();
        var data = new S.SheetData();
        for (var r = 0; r < rows.Length; r++)
        {
            var row = new S.Row { RowIndex = (uint)(r + 1) };
            for (var c = 0; c < rows[r].Length; c++)
            {
                if (rows[r][c] is not { } value)
                {
                    continue;
                }

                var index = strings.IndexOf(value);
                if (index < 0)
                {
                    strings.Add(value);
                    index = strings.Count - 1;
                }

                row.Append(new S.Cell
                {
                    CellReference = $"{(char)('A' + c)}{r + 1}",
                    DataType = S.CellValues.SharedString,
                    CellValue = new S.CellValue(index.ToString()),
                });
            }

            data.Append(row);
        }

        ws.Worksheet = new S.Worksheet(data);
        foreach (var s in strings)
        {
            sst.SharedStringTable.Append(new S.SharedStringItem(new S.Text(s)));
        }

        wb.Workbook.AppendChild(new S.Sheets(new S.Sheet { Id = wb.GetIdOfPart(ws), SheetId = 1, Name = sheetName }));
    }

    public static void CreatePptx(string path, params string[] texts)
    {
        using var doc = PresentationDocument.Create(path, PresentationDocumentType.Presentation);
        var pres = doc.AddPresentationPart();
        pres.Presentation = new P.Presentation();
        var slidePart = pres.AddNewPart<SlidePart>();
        var tree = new P.ShapeTree(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1, Name = "" },
                new P.NonVisualGroupShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties());
        uint id = 2;
        foreach (var t in texts)
        {
            tree.Append(new P.Shape(
                new P.NonVisualShapeProperties(
                    new P.NonVisualDrawingProperties { Id = id++, Name = "Text" },
                    new P.NonVisualShapeDrawingProperties(),
                    new P.ApplicationNonVisualDrawingProperties()),
                new P.ShapeProperties(),
                new P.TextBody(new A.BodyProperties(), new A.Paragraph(new A.Run(new A.Text(t))))));
        }

        slidePart.Slide = new P.Slide(new P.CommonSlideData(tree));
        pres.Presentation.SlideIdList = new P.SlideIdList(new P.SlideId { Id = 256, RelationshipId = pres.GetIdOfPart(slidePart) });
    }

    public static string WordText(string path)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        return doc.MainDocumentPart!.Document!.Body!.InnerText;
    }
}

/// <summary>テスト用（暗号化しない）。</summary>
internal sealed class PlainProtector : IDataProtector
{
    public string Name => "なし（テスト用）";

    public byte[] Protect(byte[] data) => data.ToArray();

    public byte[] Unprotect(byte[] data) => data.ToArray();
}

internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "secretmasker-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Input);
        Directory.CreateDirectory(Output);
    }

    public string Path { get; }

    public string Input => System.IO.Path.Combine(Path, "input");

    public string Output => System.IO.Path.Combine(Path, "output");

    public string In(string name) => System.IO.Path.Combine(Input, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
