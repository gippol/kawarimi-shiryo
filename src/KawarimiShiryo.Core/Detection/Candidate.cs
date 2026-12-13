using KawarimiShiryo.Core.Extraction;

namespace KawarimiShiryo.Core.Detection;

/// <summary>検出器が返す候補。どの検出器も「候補・位置・確からしさ・根拠」を同じ形で返す。</summary>
public sealed record Candidate(
    string SegmentId,
    int Start,
    int Length,
    string Value,
    string Key,
    string Category,
    string DetectorId,
    string RuleId,
    int Priority,
    double Confidence,
    string Reason)
{
    public int End => Start + Length;

    public bool Overlaps(Candidate other) =>
        SegmentId == other.SegmentId && Start < other.End && other.Start < End;
}

/// <summary>案件の辞書の語（社名・製品名・拠点名など）。ダミーを指定しなければ種類から作る。</summary>
public sealed record DictionaryTerm(string Value, string Category, string? Dummy = null);

public interface IDetector
{
    string Id { get; }

    string Name { get; }

    IEnumerable<Candidate> Detect(TextSegment segment);
}

public static class DetectorIds
{
    public const string Regex = "regex";
    public const string Context = "context";
    public const string Dictionary = "dictionary";
    public const string Entropy = "entropy";
    public const string Propagation = "propagation";
    public const string Ner = "ner";

    public static string DisplayName(string id) => id switch
    {
        Regex => "正規表現",
        Context => "文脈ルール",
        Dictionary => "辞書",
        Entropy => "エントロピー",
        Propagation => "伝播",
        Ner => "NER",
        _ => id,
    };
}
