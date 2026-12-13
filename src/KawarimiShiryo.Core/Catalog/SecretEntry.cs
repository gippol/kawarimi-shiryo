using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Catalog;

public enum EntryStatus
{
    Accepted,
    Excluded,
}

/// <summary>機密の値が現れた1か所。</summary>
public sealed record Occurrence(
    string SegmentId,
    string FilePath,
    string Location,
    PartKind Kind,
    int Start,
    int Length,
    string Value,
    string DetectorId,
    string Reason,
    string Snippet);

/// <summary>
/// 機密の一覧の1行。キーは正規化した値で、中身は出現箇所・検出器・根拠・割り当てたダミー。
/// </summary>
public sealed class SecretEntry
{
    public required string Key { get; init; }

    public required string Category { get; set; }

    public required string Display { get; init; }

    public HashSet<string> Variants { get; } = new(StringComparer.Ordinal);

    public List<Occurrence> Occurrences { get; } = [];

    public HashSet<string> Detectors { get; } = new(StringComparer.Ordinal);

    public List<string> Reasons { get; } = [];

    public int Priority { get; set; }

    public double Confidence { get; set; }

    /// <summary>見つかった場所以外（文脈の無い表のセルなど）にも広げて置換するか。短い値は広げない。</summary>
    public bool Propagate { get; init; }

    public string? Dummy { get; set; }

    public EntryStatus Status { get; set; }

    /// <summary>前回までのマッピングに無かった（今回初めて見つかった）値か。</summary>
    public bool IsNew { get; init; }

    public string CategoryName => SecretCategory.DisplayName(Category);

    public int FileCount => Occurrences.Select(o => o.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    /// <summary>確認画面の要約（例:「650-0000　3か所、郵便番号として判定」）。</summary>
    public string Summary => $"{Display}　{Occurrences.Count}か所、{CategoryName}として判定";

    public string DetectorNames => string.Join("・", Detectors.Select(DetectorIds.DisplayName));

    public string ReasonText => string.Join(" / ", Reasons.Take(3)) + (Reasons.Count > 3 ? $" ほか{Reasons.Count - 3}件" : string.Empty);

    public bool IsShort(int minPropagateLength) => TextNormalizer.CountTextElements(Key) < minPropagateLength;
}
