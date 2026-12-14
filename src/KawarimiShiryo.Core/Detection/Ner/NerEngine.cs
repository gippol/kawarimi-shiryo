namespace KawarimiShiryo.Core.Detection.Ner;

/// <summary>NER エンジンが見つけた固有表現1つ。位置は渡したテキストの位置（UTF-16）。</summary>
public sealed record NerSpan(int Start, int Length, string Label, double Score)
{
    public int End => Start + Length;
}

/// <summary>
/// 固有表現抽出のエンジン。BERT（ONNX）・GiNZA（別プロセス）など、実装を差し替えられるようにする。
/// ラベルはエンジン固有のまま返し、機密の種類への対応は <see cref="NerLabels"/> で行う。
/// </summary>
public interface INerEngine
{
    /// <summary>診断画面・根拠に出す名前（例: 「BERT（xlm-roberta-ner-japanese）」）。</summary>
    string Name { get; }

    /// <summary>ラベルの一覧（診断画面用）。</summary>
    IReadOnlyList<string> Labels { get; }

    IReadOnlyList<NerSpan> Recognize(string text);
}

/// <summary>
/// エンジンのラベルを機密の種類に対応させる。Stockmark の Wikipedia NER データセットの略号（PER・ORG など）と日本語名、
/// GiNZA（拡張固有表現 ENE）のラベルを扱う。対応の無いラベル（地名・イベントなど）は機密として扱わない。
/// </summary>
public static class NerLabels
{
    public static string? ToCategory(string label)
    {
        var l = StripBio(label);
        return l switch
        {
            "PER" or "PERSON" or "人名" or "Person" => SecretCategory.Person,
            "ORG" or "ORG-P" or "ORG-O" or "ORGANIZATION" or "法人名" or "政治的組織名" or "その他の組織名"
                or "Company" or "Corporation_Other" or "Organization_Other" or "Show_Organization"
                or "Research_Institute" or "School" => SecretCategory.Company,
            // GiNZA は工場・病院・データセンターなど「組織が持つ施設」の多くに GOE_Other を付ける
            "INS" or "施設名" or "Facility" or "Facility_Other" or "Organization_Facility" or "GOE_Other" => SecretCategory.Place,
            "PRD" or "製品名" or "Product" or "Product_Other" => SecretCategory.Product,
            _ when l.StartsWith("Company", StringComparison.Ordinal) => SecretCategory.Company,
            _ => null,
        };
    }

    /// <summary>
    /// 診断画面向けに、置き換えに使うラベルだけを機密の種類ごとにまとめる。
    /// 例: 「人名（Person）・会社名（Company・School）。ほかの 180 個は対象外」
    /// （GiNZA はラベルが約 190 個あり、全部並べると読めないため）。
    /// </summary>
    public static string Describe(IEnumerable<string> labels)
    {
        var all = labels.Select(StripBio).Distinct(StringComparer.Ordinal).ToList();
        var used = all
            .Select(l => (Label: l, Category: ToCategory(l)))
            .Where(x => x.Category is not null)
            .GroupBy(x => x.Category!)
            .OrderBy(g => Array.IndexOf(CategoryOrder, g.Key))
            .Select(g => $"{SecretCategory.DisplayName(g.Key)}（{string.Join("・", g.Select(x => x.Label))}）")
            .ToList();
        if (used.Count == 0)
        {
            return all.Count == 0 ? "ラベルがありません" : $"置き換えに使うラベルがありません（{all.Count} 個はすべて対象外）";
        }

        var rest = all.Count - all.Count(l => ToCategory(l) is not null);
        var text = "使うラベル: " + string.Join("・", used);
        return rest > 0 ? $"{text}。ほかの {rest} 個は対象外" : text;
    }

    private static readonly string[] CategoryOrder =
        [SecretCategory.Person, SecretCategory.Company, SecretCategory.Place, SecretCategory.Product];

    /// <summary>「B-PER」「I-PER」「S-PER」などの接頭辞を外す。</summary>
    public static string StripBio(string label) =>
        label.Length > 2 && label[1] == '-' && label[0] is 'B' or 'I' or 'E' or 'S' or 'L' or 'U' ? label[2..] : label;
}
