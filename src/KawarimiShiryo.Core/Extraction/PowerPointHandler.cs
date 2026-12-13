using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace KawarimiShiryo.Core.Extraction;

public sealed class PowerPointHandler : DocumentHandler
{
    public override string FormatName => "PowerPoint";

    public override IReadOnlyCollection<string> Extensions { get; } = [".pptx", ".pptm"];

    public override bool IsPackage => true;

    protected override byte[]? Walk(byte[] content, bool write, Action<TextUnit> visit) =>
        OfficeCommon.Run(content, write, (s, editable) => PresentationDocument.Open(s, editable), doc =>
        {
            if (doc.PresentationPart is { } presentationPart)
            {
                var slideIds = presentationPart.Presentation?.SlideIdList?.Elements<P.SlideId>().ToList() ?? [];
                var slideNo = 0;
                foreach (var slideId in slideIds)
                {
                    slideNo++;
                    if (slideId.RelationshipId?.Value is not { } relId ||
                        presentationPart.GetPartById(relId) is not SlidePart slidePart)
                    {
                        continue;
                    }

                    if (slidePart.Slide is { } slide)
                    {
                        WalkDrawingText(slide, $"スライド {slideNo}", PartKind.Body, visit);
                    }

                    if (slidePart.NotesSlidePart?.NotesSlide is { } notes)
                    {
                        WalkDrawingText(notes, $"スライド {slideNo} ノート", PartKind.Note, visit);
                    }

                    foreach (var comment in slidePart.SlideCommentsPart?.CommentList?.Elements<P.Comment>().ToList() ?? [])
                    {
                        if (comment.Text is { } text)
                        {
                            visit(new TextUnit { Location = $"スライド {slideNo} コメント", Kind = PartKind.Comment, Slots = [OfficeCommon.Slot(text)] });
                        }
                    }
                }

                foreach (var author in presentationPart.CommentAuthorsPart?.CommentAuthorList?.Elements<P.CommentAuthor>().ToList() ?? [])
                {
                    visit(new TextUnit
                    {
                        Location = "コメント作成者",
                        Kind = PartKind.Metadata,
                        Slots = [new TextSlot(() => author.Name?.Value ?? string.Empty, v => author.Name = v)],
                        ForcedMaskValue = OfficeCommon.AnonymousName,
                    });
                    visit(new TextUnit
                    {
                        Location = "コメント作成者の頭文字",
                        Kind = PartKind.Metadata,
                        Slots = [new TextSlot(() => author.Initials?.Value ?? string.Empty, v => author.Initials = v)],
                        ForcedMaskValue = "AN",
                    });
                }
            }

            OfficeCommon.WalkPackageExtras(doc, doc.ExtendedFilePropertiesPart, write, visit);
        });

    private static void WalkDrawingText(OpenXmlElement root, string prefix, PartKind kind, Action<TextUnit> visit)
    {
        var tables = new Dictionary<A.Table, IReadOnlyList<IReadOnlyList<string>>>();

        foreach (var paragraph in root.Descendants<A.Paragraph>().ToList())
        {
            var texts = paragraph.Descendants<A.Text>().ToList();
            if (texts.Count == 0)
            {
                continue;
            }

            var location = prefix;
            var unitKind = kind;
            var context = SegmentContext.Empty;

            if (paragraph.Ancestors<A.TableCell>().FirstOrDefault() is { Parent: A.TableRow row } cell &&
                row.Parent is A.Table table)
            {
                var rows = tables.TryGetValue(table, out var cached)
                    ? cached
                    : tables[table] = table.Elements<A.TableRow>()
                        .Select(r => (IReadOnlyList<string>)r.Elements<A.TableCell>().Select(c => c.InnerText).ToList())
                        .ToList();
                var rowIndex = table.Elements<A.TableRow>().TakeWhile(r => r != row).Count();
                var colIndex = row.Elements<A.TableCell>().TakeWhile(c => c != cell).Count();
                context = OfficeCommon.TableContext(rows, rowIndex, colIndex, heading: null);
                location = $"{prefix} 表 {rowIndex + 1}行{colIndex + 1}列";
                unitKind = PartKind.Table;
            }

            visit(new TextUnit { Location = location, Kind = unitKind, Context = context, Slots = texts.Select(OfficeCommon.Slot).ToList() });
        }
    }
}
