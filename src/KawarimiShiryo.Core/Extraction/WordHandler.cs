using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KawarimiShiryo.Core.Extraction;

public sealed partial class WordHandler : DocumentHandler
{
    public override string FormatName => "Word";

    public override IReadOnlyCollection<string> Extensions { get; } = [".docx", ".docm"];

    public override bool IsPackage => true;

    public override string? FindUnsafeContent(byte[] content) =>
        OfficeCommon.FindUnsafeContent(content, (s, editable) => WordprocessingDocument.Open(s, editable));

    protected override byte[]? Walk(byte[] content, bool write, Action<TextUnit> visit) =>
        OfficeCommon.Run(content, write, (s, editable) => WordprocessingDocument.Open(s, editable), doc =>
        {
            var main = doc.MainDocumentPart;
            if (main?.Document?.Body is { } body)
            {
                WalkContainer(body, "本文", PartKind.Body, visit, numberParagraphs: true);

                foreach (var header in main.HeaderParts.Select(p => p.Header).OfType<W.Header>())
                {
                    WalkContainer(header, "ヘッダー", PartKind.HeaderFooter, visit);
                }

                foreach (var footer in main.FooterParts.Select(p => p.Footer).OfType<W.Footer>())
                {
                    WalkContainer(footer, "フッター", PartKind.HeaderFooter, visit);
                }

                if (main.FootnotesPart?.Footnotes is { } footnotes)
                {
                    WalkContainer(footnotes, "脚注", PartKind.Note, visit);
                }

                if (main.EndnotesPart?.Endnotes is { } endnotes)
                {
                    WalkContainer(endnotes, "文末脚注", PartKind.Note, visit);
                }

                if (main.WordprocessingCommentsPart?.Comments is { } comments)
                {
                    var no = 0;
                    foreach (var comment in comments.Elements<W.Comment>())
                    {
                        no++;
                        visit(new TextUnit
                        {
                            Location = $"コメント {no} 作成者",
                            Kind = PartKind.Metadata,
                            Slots = [new TextSlot(() => comment.Author?.Value ?? string.Empty, v => comment.Author = v)],
                            ForcedMaskValue = OfficeCommon.AnonymousName,
                        });
                        visit(new TextUnit
                        {
                            Location = $"コメント {no} 作成者の頭文字",
                            Kind = PartKind.Metadata,
                            Slots = [new TextSlot(() => comment.Initials?.Value ?? string.Empty, v => comment.Initials = v)],
                            ForcedMaskValue = "AN",
                        });
                        WalkContainer(comment, $"コメント {no}", PartKind.Comment, visit);
                    }
                }
            }

            OfficeCommon.WalkPackageExtras(doc, doc.ExtendedFilePropertiesPart, write, visit);
        });

    private static void WalkContainer(OpenXmlElement container, string prefix, PartKind kind, Action<TextUnit> visit, bool numberParagraphs = false)
    {
        var tables = new Dictionary<W.Table, IReadOnlyList<IReadOnlyList<string>>>();
        string? heading = null;
        var paragraphNo = 0;

        foreach (var paragraph in container.Descendants<W.Paragraph>().ToList())
        {
            // 入れ子（テキストボックス内）の段落は、その段落自身として1回だけ扱う
            var texts = paragraph.Descendants<W.Text>().Where(t => ClosestParagraph(t) == paragraph).ToList();
            // 変更履歴で削除された文字（w:delText・w:delInstrText）も文書の中に残っている
            var deleted = paragraph.Descendants<W.DeletedText>().Where(t => ClosestParagraph(t) == paragraph).ToList();
            var fieldCodes = paragraph.Descendants<OpenXmlLeafTextElement>()
                .Where(t => t is W.FieldCode or W.DeletedFieldCode && ClosestParagraph(t) == paragraph).ToList();
            var cell = paragraph.Ancestors<W.TableCell>().FirstOrDefault();
            paragraphNo++;

            var context = SegmentContext.Empty;
            var location = numberParagraphs ? $"{prefix} 段落 {paragraphNo}" : prefix;
            var unitKind = kind;

            if (cell?.Parent is W.TableRow row && row.Parent is W.Table table)
            {
                var rows = tables.TryGetValue(table, out var cached) ? cached : tables[table] = TableTexts(table);
                var rowIndex = table.Elements<W.TableRow>().TakeWhile(r => r != row).Count();
                var colIndex = row.Elements<W.TableCell>().TakeWhile(c => c != cell).Count();
                context = OfficeCommon.TableContext(rows, rowIndex, colIndex, heading);
                location = $"{prefix} 表 {rowIndex + 1}行{colIndex + 1}列";
                if (kind == PartKind.Body)
                {
                    unitKind = PartKind.Table;
                }
            }
            else if (heading is not null)
            {
                context = new SegmentContext(Heading: heading);
            }

            if (texts.Count > 0)
            {
                visit(new TextUnit
                {
                    Location = location,
                    Kind = unitKind,
                    Context = context,
                    Slots = texts.Select(OfficeCommon.Slot).ToList(),
                });

                if (cell is null && IsHeading(paragraph))
                {
                    heading = OfficeCommon.Clean(string.Concat(texts.Select(t => t.Text)));
                }
            }

            if (deleted.Count > 0)
            {
                visit(new TextUnit
                {
                    Location = $"{location} 変更履歴（削除された文字）",
                    Kind = unitKind,
                    Context = context,
                    Slots = deleted.Select(OfficeCommon.Slot).ToList(),
                });
            }

            // HYPERLINK "…" などのフィールドコードにも URL やパスが入る
            if (fieldCodes.Count > 0)
            {
                visit(new TextUnit
                {
                    Location = $"{location} フィールド",
                    Kind = PartKind.Link,
                    Slots = fieldCodes.Select(OfficeCommon.Slot).ToList(),
                });
            }
        }
    }

    private static W.Paragraph? ClosestParagraph(OpenXmlElement element) =>
        element.Ancestors<W.Paragraph>().FirstOrDefault();

    private static IReadOnlyList<IReadOnlyList<string>> TableTexts(W.Table table) =>
        table.Elements<W.TableRow>()
            .Select(r => (IReadOnlyList<string>)r.Elements<W.TableCell>().Select(c => c.InnerText).ToList())
            .ToList();

    private static bool IsHeading(W.Paragraph paragraph)
    {
        var props = paragraph.ParagraphProperties;
        if (props?.OutlineLevel is not null)
        {
            return true;
        }

        var style = props?.ParagraphStyleId?.Val?.Value;
        return style is not null && HeadingStyle().IsMatch(style);
    }

    // 英語版は Heading1、日本語版の見出しスタイル ID は "1" "2" … になる
    [GeneratedRegex(@"^(?:Heading\s*\d|\d|Title)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingStyle();
}
