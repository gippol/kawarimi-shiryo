using System.Text;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace KawarimiShiryo.Core.Extraction;

/// <summary>
/// Excel。共有文字列は複数のセルから参照されるので、セル単位で文脈（列見出し・行ラベル）を付けて抽出する。
/// 書き換えるセルは、共有文字列を複製したインライン文字列に切り替える（リッチテキストの書式は保つ）。
/// どのセルからも参照されなくなった共有文字列は空にして、元の値をファイルに残さない。
/// </summary>
public sealed class ExcelHandler : DocumentHandler
{
    private const int MaxSheetNameLength = 31;
    private static readonly char[] ForbiddenSheetChars = [':', '\\', '/', '?', '*', '[', ']'];

    public override string FormatName => "Excel";

    public override IReadOnlyCollection<string> Extensions { get; } = [".xlsx", ".xlsm"];

    public override bool IsPackage => true;

    protected override byte[]? Walk(byte[] content, bool write, Action<TextUnit> visit) =>
        OfficeCommon.Run(content, write, (s, editable) => SpreadsheetDocument.Open(s, editable), doc =>
        {
            if (doc.WorkbookPart is { Workbook: { } workbook } wbPart)
            {
                var sharedItems = wbPart.SharedStringTablePart?.SharedStringTable?.Elements<S.SharedStringItem>().ToList() ?? [];
                var sheets = workbook.Sheets?.Elements<S.Sheet>().ToList() ?? [];
                var renames = WalkSheetNames(sheets, visit);

                foreach (var sheet in sheets)
                {
                    if (sheet.Id?.Value is not { } relId || wbPart.GetPartById(relId) is not WorksheetPart wsPart)
                    {
                        continue;
                    }

                    var sheetName = sheet.Name?.Value ?? "Sheet";
                    WalkWorksheet(wsPart, sheetName, sharedItems, visit);
                }

                if (write)
                {
                    ClearUnreferencedSharedStrings(wbPart, sharedItems);
                    ApplySheetRenamesToFormulas(wbPart, renames);
                }
            }

            OfficeCommon.WalkPackageExtras(doc, doc.ExtendedFilePropertiesPart, write, visit);
        });

    private static Dictionary<string, string> WalkSheetNames(List<S.Sheet> sheets, Action<TextUnit> visit)
    {
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(sheets.Select(s => s.Name?.Value ?? string.Empty), StringComparer.OrdinalIgnoreCase);

        foreach (var sheet in sheets)
        {
            var original = sheet.Name?.Value ?? string.Empty;
            visit(new TextUnit
            {
                Location = "シート名",
                Kind = PartKind.Metadata,
                Slots =
                [
                    new TextSlot(
                        () => sheet.Name?.Value ?? string.Empty,
                        v =>
                        {
                            used.Remove(original);
                            var safe = MakeSafeUniqueSheetName(v, used);
                            sheet.Name = safe;
                            renames[original] = safe;
                        }),
                ],
            });
        }

        return renames;
    }

    private static void WalkWorksheet(WorksheetPart wsPart, string sheetName, List<S.SharedStringItem> sharedItems, Action<TextUnit> visit)
    {
        if (wsPart.Worksheet is { } worksheet)
        {
            var cells = worksheet.Descendants<S.Cell>().ToList();
            var grid = BuildGrid(cells, sharedItems);
            var tables = wsPart.TableDefinitionParts.Select(p => p.Table).OfType<S.Table>().ToList();

            foreach (var cell in cells)
            {
                var slots = CellSlots(cell, sharedItems);
                if (slots is null || !TryParseReference(cell.CellReference?.Value, out var row, out var col))
                {
                    continue;
                }

                visit(new TextUnit
                {
                    Location = $"{sheetName}!{cell.CellReference?.Value}",
                    Kind = PartKind.Table,
                    Context = CellContext(grid, tables, row, col),
                    Slots = slots,
                });
            }

            foreach (var hf in worksheet.Descendants<S.HeaderFooter>().ToList())
            {
                foreach (var leaf in new DocumentFormat.OpenXml.OpenXmlLeafTextElement?[]
                         { hf.OddHeader, hf.OddFooter, hf.EvenHeader, hf.EvenFooter, hf.FirstHeader, hf.FirstFooter })
                {
                    if (leaf is not null)
                    {
                        visit(new TextUnit { Location = $"{sheetName} ヘッダー・フッター", Kind = PartKind.HeaderFooter, Slots = [OfficeCommon.Slot(leaf)] });
                    }
                }
            }
        }

        // テーブル（リストオブジェクト）の列名は見出しのセルと一致している必要があるので、同じように置換する
        foreach (var table in wsPart.TableDefinitionParts.Select(p => p.Table).OfType<S.Table>().ToList())
        {
            foreach (var column in table.TableColumns?.Elements<S.TableColumn>().ToList() ?? [])
            {
                visit(new TextUnit
                {
                    Location = $"{sheetName} テーブル {table.DisplayName?.Value} の列名",
                    Kind = PartKind.Table,
                    Slots = [new TextSlot(() => column.Name?.Value ?? string.Empty, v => column.Name = v)],
                });
            }
        }

        if (wsPart.WorksheetCommentsPart?.Comments is { } comments)
        {
            foreach (var author in comments.Authors?.Elements<S.Author>().ToList() ?? [])
            {
                visit(new TextUnit
                {
                    Location = $"{sheetName} コメント作成者",
                    Kind = PartKind.Metadata,
                    Slots = [OfficeCommon.Slot(author)],
                    ForcedMaskValue = OfficeCommon.AnonymousName,
                });
            }

            foreach (var comment in comments.CommentList?.Elements<S.Comment>().ToList() ?? [])
            {
                var texts = VisibleTexts(comment.CommentText).ToList();
                if (texts.Count > 0)
                {
                    visit(new TextUnit
                    {
                        Location = $"{sheetName}!{comment.Reference?.Value} コメント",
                        Kind = PartKind.Comment,
                        Slots = texts.Select(OfficeCommon.Slot).ToList(),
                    });
                }
            }
        }

        if (wsPart.DrawingsPart?.WorksheetDrawing is { } drawing)
        {
            foreach (var paragraph in drawing.Descendants<A.Paragraph>().ToList())
            {
                var texts = paragraph.Descendants<A.Text>().ToList();
                if (texts.Count > 0)
                {
                    visit(new TextUnit { Location = $"{sheetName} 図形", Kind = PartKind.Body, Slots = texts.Select(OfficeCommon.Slot).ToList() });
                }
            }
        }
    }

    /// <summary>ふりがな（rPh）は表示される文字列ではないので除く。</summary>
    private static IEnumerable<S.Text> VisibleTexts(DocumentFormat.OpenXml.OpenXmlElement? element) =>
        element?.Descendants<S.Text>().Where(t => t.Parent is not S.PhoneticRun) ?? [];

    private static IReadOnlyList<TextSlot>? CellSlots(S.Cell cell, List<S.SharedStringItem> sharedItems)
    {
        var type = cell.DataType?.Value;
        if (type == S.CellValues.SharedString)
        {
            if (!int.TryParse(cell.CellValue?.Text, out var index) || index < 0 || index >= sharedItems.Count)
            {
                return null;
            }

            return SharedStringSlots(cell, sharedItems[index]);
        }

        if (type == S.CellValues.InlineString && cell.InlineString is { } inline)
        {
            var texts = VisibleTexts(inline).ToList();
            return texts.Count == 0 ? null : texts.Select(OfficeCommon.Slot).ToList();
        }

        if (type == S.CellValues.String && cell.CellValue is { } value)
        {
            // 数式の結果の文字列。数式そのものは書き換えない
            return [OfficeCommon.Slot(value)];
        }

        return null;
    }

    /// <summary>書き込まれた時点で、このセルだけのインライン文字列に切り替える。</summary>
    private static IReadOnlyList<TextSlot>? SharedStringSlots(S.Cell cell, S.SharedStringItem item)
    {
        var source = VisibleTexts(item).ToList();
        if (source.Count == 0)
        {
            return null;
        }

        List<S.Text>? copies = null;

        void EnsureInline()
        {
            if (copies is not null)
            {
                return;
            }

            var inline = new S.InlineString();
            foreach (var child in item.ChildElements)
            {
                inline.AppendChild(child.CloneNode(true));
            }

            cell.CellValue?.Remove();
            cell.DataType = S.CellValues.InlineString;
            cell.InlineString = inline;
            copies = VisibleTexts(inline).ToList();
        }

        return source.Select((t, i) => new TextSlot(
            () => copies is null ? t.Text : copies[i].Text,
            v =>
            {
                EnsureInline();
                OfficeCommon.SetText(copies![i], v);
            })).ToList();
    }

    private static Dictionary<(int Row, int Col), string> BuildGrid(List<S.Cell> cells, List<S.SharedStringItem> sharedItems)
    {
        var grid = new Dictionary<(int, int), string>();
        foreach (var cell in cells)
        {
            if (!TryParseReference(cell.CellReference?.Value, out var row, out var col))
            {
                continue;
            }

            var type = cell.DataType?.Value;
            string? text;
            if (type == S.CellValues.SharedString)
            {
                text = int.TryParse(cell.CellValue?.Text, out var i) && i >= 0 && i < sharedItems.Count
                    ? string.Concat(VisibleTexts(sharedItems[i]).Select(t => t.Text))
                    : null;
            }
            else if (type == S.CellValues.InlineString)
            {
                text = string.Concat(VisibleTexts(cell.InlineString).Select(t => t.Text));
            }
            else
            {
                text = cell.CellValue?.Text;
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                grid[(row, col)] = text;
            }
        }

        return grid;
    }

    /// <summary>
    /// セルの文脈。テーブル（リストオブジェクト）の中なら、その定義の列名を列見出しにする（見出し行は文脈なし）。
    /// それ以外は並び方で判断する: 横に3つ以上続く行は一覧表とみなして列見出しだけ、
    /// 2つ以下なら「項目 | 内容」とみなして左のセルをラベルにする。
    /// </summary>
    private static SegmentContext CellContext(Dictionary<(int Row, int Col), string> grid, List<S.Table> tables, int row, int col)
    {
        foreach (var table in tables)
        {
            var reference = table.Reference?.Value?.Split(':');
            if (reference is not { Length: 2 } ||
                !TryParseReference(reference[0], out var r1, out var c1) ||
                !TryParseReference(reference[1], out var r2, out var c2) ||
                row < r1 || row > r2 || col < c1 || col > c2)
            {
                continue;
            }

            var headerRows = (int)(table.HeaderRowCount?.Value ?? 1);
            if (row < r1 + headerRows)
            {
                return SegmentContext.Empty;
            }

            var name = table.TableColumns?.Elements<S.TableColumn>().ElementAtOrDefault(col - c1)?.Name?.Value;
            return new SegmentContext(OfficeCommon.Clean(name));
        }

        // 横に続く範囲
        var left = col;
        while (left > 1 && grid.ContainsKey((row, left - 1))) left--;
        var right = col;
        while (grid.ContainsKey((row, right + 1))) right++;
        var width = right - left + 1;

        // 縦に続く範囲の一番上
        var top = row;
        while (top > 1 && grid.ContainsKey((top - 1, col))) top--;
        var header = top < row ? grid[(top, col)] : null;

        if (width >= 3)
        {
            return top == row ? SegmentContext.Empty : new SegmentContext(OfficeCommon.Clean(header));
        }

        grid.TryGetValue((row, col - 1), out var leftLabel);
        return new SegmentContext(OfficeCommon.Clean(header), OfficeCommon.Clean(leftLabel), OfficeCommon.Clean(leftLabel));
    }

    private static void ClearUnreferencedSharedStrings(WorkbookPart wbPart, List<S.SharedStringItem> sharedItems)
    {
        if (sharedItems.Count == 0)
        {
            return;
        }

        var referenced = new HashSet<int>();
        foreach (var ws in wbPart.WorksheetParts)
        {
            foreach (var cell in ws.Worksheet?.Descendants<S.Cell>() ?? [])
            {
                if (cell.DataType?.Value == S.CellValues.SharedString && int.TryParse(cell.CellValue?.Text, out var i))
                {
                    referenced.Add(i);
                }
            }
        }

        for (var i = 0; i < sharedItems.Count; i++)
        {
            if (!referenced.Contains(i) && sharedItems[i].InnerText.Length > 0)
            {
                // 番号をずらさないよう、要素は残して中身だけ空にする
                sharedItems[i].RemoveAllChildren();
                sharedItems[i].AppendChild(new S.Text(string.Empty));
            }
        }
    }

    private static void ApplySheetRenamesToFormulas(WorkbookPart wbPart, Dictionary<string, string> renames)
    {
        if (renames.Count == 0)
        {
            return;
        }

        string Rewrite(string formula)
        {
            foreach (var (from, to) in renames)
            {
                var quotedTo = $"'{to.Replace("'", "''")}'!";
                formula = formula.Replace($"'{from.Replace("'", "''")}'!", quotedTo, StringComparison.Ordinal);
                formula = formula.Replace($"{from}!", quotedTo, StringComparison.Ordinal);
            }

            return formula;
        }

        foreach (var ws in wbPart.WorksheetParts)
        {
            foreach (var f in ws.Worksheet?.Descendants<S.CellFormula>() ?? [])
            {
                f.Text = Rewrite(f.Text);
            }
        }

        foreach (var name in wbPart.Workbook?.DefinedNames?.Elements<S.DefinedName>() ?? [])
        {
            name.Text = Rewrite(name.Text);
        }
    }

    internal static bool TryParseReference(string? reference, out int row, out int col)
    {
        row = 0;
        col = 0;
        if (string.IsNullOrEmpty(reference))
        {
            return false;
        }

        var i = 0;
        while (i < reference.Length && char.IsAsciiLetter(reference[i]))
        {
            col = col * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
            i++;
        }

        return i > 0 && int.TryParse(reference.AsSpan(i), out row);
    }

    private static string MakeSafeUniqueSheetName(string raw, HashSet<string> used)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(Array.IndexOf(ForbiddenSheetChars, ch) >= 0 ? '_' : ch);
        }

        var cleaned = sb.ToString().Trim().Trim('\'');
        if (cleaned.Length == 0)
        {
            cleaned = "Sheet";
        }

        if (cleaned.Length > MaxSheetNameLength)
        {
            cleaned = cleaned[..MaxSheetNameLength];
        }

        if (used.Add(cleaned))
        {
            return cleaned;
        }

        for (var n = 2; ; n++)
        {
            var suffix = $"_{n}";
            var head = cleaned.Length > MaxSheetNameLength - suffix.Length ? cleaned[..(MaxSheetNameLength - suffix.Length)] : cleaned;
            if (used.Add(head + suffix))
            {
                return head + suffix;
            }
        }
    }
}
