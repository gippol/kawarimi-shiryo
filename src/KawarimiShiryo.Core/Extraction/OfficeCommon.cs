using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;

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

    public static void WalkPackageExtras(OpenXmlPackage package, ExtendedFilePropertiesPart? extended, bool write, Action<TextUnit> visit)
    {
        WalkMetadata(package, extended, write, visit);
        WalkLinks(package, visit);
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
