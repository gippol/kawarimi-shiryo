using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using Cust = DocumentFormat.OpenXml.CustomProperties;
using P188 = DocumentFormat.OpenXml.Office2021.PowerPoint.Comment;
using VT = DocumentFormat.OpenXml.VariantTypes;
using X18 = DocumentFormat.OpenXml.Office2019.Excel.ThreadedComments;

namespace KawarimiShiryo.Core.Extraction;

/// <summary>Word・Excel・PowerPoint に共通する走査（メタデータ・リンク先）と入出力。</summary>
internal static class OfficeCommon
{
    public const string AnonymousName = "Anonymous";

    public static byte[]? Run<TDoc>(
        byte[] content,
        bool write,
        Func<Stream, bool, TDoc> open,
        Action<TDoc> walk)
        where TDoc : OpenXmlPackage
    {
        if (!write)
        {
            using var readStream = new MemoryStream(content, writable: false);
            using var readDoc = open(readStream, false);
            walk(readDoc);
            return null;
        }

        var ms = new MemoryStream();
        ms.Write(content);
        ms.Position = 0;
        using (var doc = open(ms, true))
        {
            walk(doc);
        }

        return ms.ToArray();
    }

    private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static string? FindUnsafeContent<TDoc>(byte[] content, Func<Stream, bool, TDoc> open)
        where TDoc : OpenXmlPackage
    {
        using var stream = new MemoryStream(content, writable: false);
        using var doc = open(stream, false);
        return FindUnsafeContent(doc);
    }

    public static void WalkPackageExtras(OpenXmlPackage package, ExtendedFilePropertiesPart? extended, bool write, Action<TextUnit> visit)
    {
        WalkMetadata(package, extended, write, visit);
        WalkCustomProperties(package, write, visit);
        WalkGraphics(package, visit);
        WalkAltText(package, visit);
        WalkLinks(package, visit);
        if (write)
        {
            RemovePersonalData(package);
        }
    }

    /// <summary>
    /// 書き出してはいけない中身（マクロ・ActiveX・埋め込みオブジェクト）の説明。無ければ null。
    /// バイナリなので中を確かめられず、検証もすり抜けるため、迷ったら出力しない。
    /// グラフの元データとして埋め込まれたブックは、書き出し時に消すので問題にしない。
    /// </summary>
    public static string? FindUnsafeContent(OpenXmlPackage package)
    {
        foreach (var part in package.GetAllParts())
        {
            switch (part)
            {
                case VbaProjectPart or VbaDataPart:
                    return "マクロ（VBA）を含みます";
                case EmbeddedControlPersistencePart or EmbeddedControlPersistenceBinaryDataPart:
                    return "ActiveX コントロールを含みます";
                case EmbeddedObjectPart:
                    return "埋め込みオブジェクト（OLE）を含みます";
            }

            if (part is not ChartPart && part.Parts.Any(p => p.OpenXmlPart is EmbeddedPackagePart))
            {
                return "埋め込みファイル（別の Office ファイルなど）を含みます";
            }
        }

        return null;
    }

    private static void WalkMetadata(OpenXmlPackage package, ExtendedFilePropertiesPart? extended, bool write, Action<TextUnit> visit)
    {
        var props = package.PackageProperties;

        Property("作成者", () => props.Creator, v => props.Creator = v, AnonymousName);
        Property("最終更新者", () => props.LastModifiedBy, v => props.LastModifiedBy = v, AnonymousName);
        Property("タイトル", () => props.Title, v => props.Title = v);
        Property("件名", () => props.Subject, v => props.Subject = v);
        Property("説明", () => props.Description, v => props.Description = v);
        Property("キーワード", () => props.Keywords, v => props.Keywords = v);
        Property("分類", () => props.Category, v => props.Category = v);

        var ext = extended?.Properties;
        if (ext is null)
        {
            return;
        }

        var changed = false;
        if (ext.Company is { } company)
        {
            Property("会社名", () => company.Text, v => { company.Text = v; changed = true; }, "Company");
        }

        if (ext.Manager is { } manager)
        {
            Property("管理者", () => manager.Text, v => { manager.Text = v; changed = true; }, string.Empty);
        }

        // 社内の URL・ローカルのパスが入りやすい
        if (ext.HyperlinkBase is { } hyperlinkBase)
        {
            Property("ハイパーリンクの基点", () => hyperlinkBase.Text, v => { hyperlinkBase.Text = v; changed = true; });
        }

        if (ext.Template is { } template)
        {
            Property("テンプレート", () => template.Text, v => { template.Text = v; changed = true; });
        }

        if (write && changed)
        {
            ext.Save();
        }

        void Property(string name, Func<string?> get, Action<string> set, string? forced = null)
        {
            visit(new TextUnit
            {
                Location = $"プロパティ: {name}",
                Kind = PartKind.Metadata,
                Slots = [new TextSlot(() => get() ?? string.Empty, set)],
                ForcedMaskValue = forced,
            });
        }
    }

    /// <summary>ユーザー設定のプロパティ（docProps/custom.xml。SharePoint の列の値などが入る）の文字列の値。</summary>
    private static void WalkCustomProperties(OpenXmlPackage package, bool write, Action<TextUnit> visit)
    {
        foreach (var part in ChildParts<CustomFilePropertiesPart>(package).ToList())
        {
            if (part.Properties is not { } props)
            {
                continue;
            }

            var changed = false;
            foreach (var prop in props.Elements<Cust.CustomDocumentProperty>().ToList())
            {
                foreach (var text in prop.Elements<OpenXmlLeafTextElement>().Where(e => e is VT.VTLPWSTR or VT.VTBString or VT.VTLPSTR).ToList())
                {
                    visit(new TextUnit
                    {
                        Location = $"ユーザー設定のプロパティ: {prop.Name?.Value}",
                        Kind = PartKind.Metadata,
                        Slots = [new TextSlot(() => text.Text ?? string.Empty, v => { text.Text = v; changed = true; })],
                    });
                }
            }

            if (write && changed)
            {
                props.Save();
            }
        }
    }

    /// <summary>グラフ（タイトル・項目名のキャッシュ）と SmartArt の文字。</summary>
    private static void WalkGraphics(OpenXmlPackage package, Action<TextUnit> visit)
    {
        foreach (var part in package.GetAllParts().ToList())
        {
            var (location, root) = part switch
            {
                ChartPart chart => ("グラフ", (OpenXmlElement?)chart.ChartSpace),
                ChartDrawingPart drawing => ("グラフ内の図形", drawing.UserShapes),
                DiagramDataPart data => ("SmartArt", data.DataModelRoot),
                DiagramPersistLayoutPart layout => ("SmartArt", layout.RootElement),
                _ => (string.Empty, null),
            };
            if (root is null)
            {
                continue;
            }

            foreach (var paragraph in root.Descendants<A.Paragraph>().ToList())
            {
                var texts = paragraph.Descendants<A.Text>().ToList();
                if (texts.Count > 0)
                {
                    visit(new TextUnit { Location = location, Kind = PartKind.Body, Slots = texts.Select(Slot).ToList() });
                }
            }

            // 項目名・系列名のキャッシュ（元のセルの値の写し）
            foreach (var value in root.Descendants<C.StringPoint>().Select(p => p.NumericValue).OfType<C.NumericValue>().ToList())
            {
                visit(new TextUnit { Location = $"{location}の項目名", Kind = PartKind.Table, Slots = [Slot(value)] });
            }
        }
    }

    /// <summary>画像・図形の代替テキスト（descr）とタイトル（title）。</summary>
    private static void WalkAltText(OpenXmlPackage package, Action<TextUnit> visit)
    {
        foreach (var part in package.GetAllParts().Where(HasDrawings).ToList())
        {
            if (part.RootElement is not { } root)
            {
                continue;
            }

            foreach (var element in root.Descendants().Where(e => e.LocalName is "docPr" or "cNvPr").ToList())
            {
                foreach (var name in AltTextAttributes)
                {
                    if (!TryGetPlainAttribute(element, name, out _))
                    {
                        continue;
                    }

                    visit(new TextUnit
                    {
                        Location = "代替テキスト",
                        Kind = PartKind.Metadata,
                        Slots =
                        [
                            new TextSlot(
                                () => TryGetPlainAttribute(element, name, out var value) ? value : string.Empty,
                                v => element.SetAttribute(new OpenXmlAttribute(name, string.Empty, v))),
                        ],
                    });
                }
            }
        }
    }

    private static readonly string[] AltTextAttributes = ["descr", "title"];

    private static bool TryGetPlainAttribute(OpenXmlElement element, string name, out string value)
    {
        foreach (var a in element.GetAttributes())
        {
            if (a.LocalName == name && string.IsNullOrEmpty(a.NamespaceUri))
            {
                value = a.Value ?? string.Empty;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool HasDrawings(OpenXmlPart part) => part is MainDocumentPart or HeaderPart or FooterPart or FootnotesPart or EndnotesPart
        or WordprocessingCommentsPart or SlidePart or SlideLayoutPart or SlideMasterPart or NotesSlidePart or NotesMasterPart
        or HandoutMasterPart or DrawingsPart or ChartDrawingPart or DiagramPersistLayoutPart;

    /// <summary>
    /// 書き出し時に、個人を特定できる情報と、中を確かめられないデータを消す。
    /// 走査（visit）の外で行うので、テキスト片の番号には影響しない。
    /// Word の変更履歴の作成者と作成者の一覧、Excel の人物の一覧、PowerPoint の新しいコメントの作成者、
    /// サムネイル、グラフの元データとして埋め込まれたブック。
    /// </summary>
    private static void RemovePersonalData(OpenXmlPackage package)
    {
        foreach (var thumbnail in ChildParts<ThumbnailPart>(package).ToList())
        {
            package.DeletePart(thumbnail);
        }

        foreach (var part in package.GetAllParts().ToList())
        {
            switch (part)
            {
                case MainDocumentPart main when main.WordprocessingPeoplePart is { } people:
                    main.DeletePart(people);
                    break;
                case WorkbookPersonPart persons when persons.PersonList is { } personList:
                    foreach (var person in personList.Elements<X18.Person>())
                    {
                        person.DisplayName = AnonymousName;
                        person.UserId = AnonymousName;
                        person.ProviderId = "None";
                    }

                    personList.Save();
                    break;
                case PowerPointAuthorsPart authors when authors.AuthorList is { } authorList:
                    foreach (var author in authorList.Elements<P188.Author>())
                    {
                        author.Name = AnonymousName;
                        author.Initials = "AN";
                        author.UserId = AnonymousName;
                        author.ProviderId = "None";
                    }

                    authorList.Save();
                    break;
                case ChartPart chart:
                    foreach (var embedded in chart.Parts.Select(p => p.OpenXmlPart).Where(p => p is EmbeddedPackagePart or EmbeddedObjectPart).ToList())
                    {
                        chart.DeletePart(embedded);
                    }

                    foreach (var external in chart.ChartSpace?.Descendants<C.ExternalData>().ToList() ?? [])
                    {
                        external.Remove();
                    }

                    break;
            }

            if (part is MainDocumentPart or HeaderPart or FooterPart or FootnotesPart or EndnotesPart or WordprocessingCommentsPart &&
                part.RootElement is { } root)
            {
                AnonymizeWordAuthors(root);
            }
        }
    }

    /// <summary>変更履歴（挿入・削除・書式の変更）とコメントの w:author をすべて匿名にする。</summary>
    private static void AnonymizeWordAuthors(OpenXmlElement root)
    {
        foreach (var element in root.Descendants().ToList())
        {
            if (element.GetAttributes().Any(a => a.LocalName == "author" && a.NamespaceUri == WordNamespace))
            {
                element.SetAttribute(new OpenXmlAttribute("w", "author", WordNamespace, AnonymousName));
            }
        }
    }

    private static IEnumerable<T> ChildParts<T>(OpenXmlPartContainer container) where T : OpenXmlPart =>
        container.Parts.Select(p => p.OpenXmlPart).OfType<T>();

    /// <summary>
    /// ハイパーリンク先・リンクされたファイルのパス（.rels の Target）。リレーションシップは変更できないので、
    /// 同じ ID で削除して追加し直し、本文側の参照（r:id）を保つ。
    /// </summary>
    private static void WalkLinks(OpenXmlPackage package, Action<TextUnit> visit)
    {
        foreach (var part in package.GetAllParts().ToList())
        {
            var location = $"リンク先（{part.Uri.OriginalString.TrimStart('/')}）";

            foreach (var rel in part.HyperlinkRelationships.ToList())
            {
                visit(new TextUnit
                {
                    Location = location,
                    Kind = PartKind.Link,
                    Slots =
                    [
                        new TextSlot(
                            () => DecodeUri(rel.Uri),
                            v =>
                            {
                                var id = rel.Id;
                                var isExternal = rel.IsExternal;
                                part.DeleteReferenceRelationship(rel);
                                part.AddHyperlinkRelationship(ToUri(v), isExternal, id);
                            }),
                    ],
                });
            }

            foreach (var rel in part.ExternalRelationships.ToList())
            {
                visit(new TextUnit
                {
                    Location = location,
                    Kind = PartKind.Link,
                    Slots =
                    [
                        new TextSlot(
                            () => DecodeUri(rel.Uri),
                            v =>
                            {
                                var id = rel.Id;
                                var type = rel.RelationshipType;
                                part.DeleteExternalRelationship(rel);
                                part.AddExternalRelationship(type, ToUri(v), id);
                            }),
                    ],
                });
            }
        }
    }

    /// <summary>%エンコードされた日本語（社名入りのファイル名など）も照合できるよう、デコードして渡す。</summary>
    private static string DecodeUri(Uri uri)
    {
        var raw = uri.OriginalString;
        try
        {
            return Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException)
        {
            return raw;
        }
    }

    private static Uri ToUri(string value) =>
        Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var created)
            ? created
            : new Uri(Uri.EscapeDataString(value), UriKind.Relative);

    /// <summary>先頭または末尾が空白の文字列は xml:space="preserve" を付けないと保存時に空白が消える。</summary>
    public static void SetText(OpenXmlLeafTextElement element, string value)
    {
        element.Text = value;
        if (value.Length == 0 || !(char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
        {
            return;
        }

        // DrawingML（PowerPoint）のテキストは既定で空白を保つので、Word と Excel だけ指定する
        switch (element)
        {
            case DocumentFormat.OpenXml.Wordprocessing.Text w:
                w.Space = SpaceProcessingModeValues.Preserve;
                break;
            case DocumentFormat.OpenXml.Spreadsheet.Text s:
                s.Space = SpaceProcessingModeValues.Preserve;
                break;
        }
    }

    public static TextSlot Slot(OpenXmlLeafTextElement element) =>
        new(() => element.Text ?? string.Empty, v => SetText(element, v));

    /// <summary>
    /// 表の文脈。3列以上の表は横に並んだ一覧とみなし、1行目を列見出しにする（先頭の列は値なので行ラベルにしない）。
    /// 2列以下の表は「項目 | 内容」の形とみなし、左のセルをラベルにする。
    /// </summary>
    public static SegmentContext TableContext(
        IReadOnlyList<IReadOnlyList<string>> rows,
        int rowIndex,
        int colIndex,
        string? heading)
    {
        var width = rows[rowIndex].Count;
        if (width >= 3)
        {
            if (rowIndex == 0)
            {
                return new SegmentContext(Heading: heading);
            }

            var header = colIndex < rows[0].Count ? Clean(rows[0][colIndex]) : null;
            return new SegmentContext(header, null, null, heading);
        }

        string? left = colIndex > 0 ? Clean(rows[rowIndex][colIndex - 1]) : null;
        string? columnHeader = rowIndex > 0 && colIndex < rows[0].Count ? Clean(rows[0][colIndex]) : null;
        return new SegmentContext(columnHeader, left, left, heading);
    }

    public static string? Clean(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        var trimmed = label.Trim();
        return trimmed.Length > 60 ? trimmed[..60] : trimmed;
    }
}
