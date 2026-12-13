namespace KawarimiShiryo.Core.Extraction;

/// <summary>テキスト片がファイルのどの部分にあるか。対象にするかどうかの判定に使う。</summary>
public enum PartKind
{
    Body,
    Table,
    HeaderFooter,
    Comment,
    Note,
    Metadata,
    Link,
    FileName,
}

public static class PartKindNames
{
    public static string ToDisplay(this PartKind kind) => kind switch
    {
        PartKind.Body => "本文",
        PartKind.Table => "表",
        PartKind.HeaderFooter => "ヘッダー・フッター",
        PartKind.Comment => "コメント",
        PartKind.Note => "ノート・脚注",
        PartKind.Metadata => "メタデータ",
        PartKind.Link => "リンク先",
        PartKind.FileName => "ファイル名",
        _ => kind.ToString(),
    };
}

/// <summary>
/// テキスト片の文脈。表のセルには列見出しと行ラベルを持たせる（実験では、ラベルが別セルにある
/// 「SSID」「型番」の列の値を検出できなかった）。
/// </summary>
public sealed record SegmentContext(
    string? ColumnHeader = null,
    string? RowLabel = null,
    string? LeftLabel = null,
    string? Heading = null)
{
    public static SegmentContext Empty { get; } = new();

    public bool HasTableLabels => ColumnHeader is not null || RowLabel is not null || LeftLabel is not null;

    public override string ToString()
    {
        var parts = new List<string>(4);
        if (ColumnHeader is not null) parts.Add($"列見出し「{ColumnHeader}」");
        if (RowLabel is not null) parts.Add($"行ラベル「{RowLabel}」");
        if (LeftLabel is not null && LeftLabel != RowLabel) parts.Add($"左のセル「{LeftLabel}」");
        if (Heading is not null) parts.Add($"見出し「{Heading}」");
        return string.Join("、", parts);
    }
}

/// <summary>
/// 形式に依存しないテキスト片。後段（検出・確認）はこの一覧だけを見て、ファイル形式を知らない。
/// 正規化は1文字→1文字なので、<see cref="Normalized"/> の位置はそのまま <see cref="Text"/> の位置になる。
/// </summary>
public sealed record TextSegment(
    string Id,
    string FilePath,
    string Location,
    PartKind Kind,
    SegmentContext Context,
    string Text,
    string Normalized);
