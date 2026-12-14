using System.Globalization;
using System.Text.RegularExpressions;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Detection.Ner;

/// <summary>
/// NER の推定を候補にする検出器。推定なので優先度は最も低く、正規表現・文脈ルール・辞書と重なったらそちらを使う。
/// 誤検知を減らすため、確からしさの低いもの・1文字のもの・表の見出し語・ダミーの形をしたものは除く。
/// </summary>
public sealed partial class NerDetector(INerEngine engine, IReadOnlySet<string>? headerWords = null, double minScore = 0.75) : IDetector
{
    /// <summary>人名の後ろに付く敬称（値には含めない）。</summary>
    private static readonly string[] Honorifics = ["さん", "様", "さま", "氏", "殿", "君", "くん", "ちゃん", "先生"];

    private const string TrimChars = " \t\r\n　「」『』（）()[]【】〈〉《》\"'“”‘’・、。,.:;：；!?！？/／-";

    public string Id => DetectorIds.Ner;

    public string Name => engine.Name;

    public INerEngine Engine => engine;

    private int _failures;

    /// <summary>NER が失敗して、推定できなかったテキスト片の数（スキャンの結果に出す）。</summary>
    public int Failures => Volatile.Read(ref _failures);

    public IEnumerable<Candidate> Detect(TextSegment segment)
    {
        if (segment.Normalized.Length < 2 || !segment.Normalized.Any(char.IsLetter))
        {
            return [];
        }

        IReadOnlyList<NerSpan> spans;
        try
        {
            spans = engine.Recognize(segment.Normalized);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // NER は補助なので、失敗しても他の検出器の結果で続ける（失敗した数は数えて知らせる）
            Interlocked.Increment(ref _failures);
            return [];
        }

        var results = new List<Candidate>();
        foreach (var span in spans)
        {
            if (span.Score < minScore || NerLabels.ToCategory(span.Label) is not { } category ||
                span.Start < 0 || span.End > segment.Text.Length)
            {
                continue;
            }

            // 「青嶺 / AOT」「〜株式会社（HLS）」のように1つにまとめられたものは区切りで分ける
            foreach (var (partStart, partLength) in SplitParts(segment.Normalized, span.Start, span.Length))
            {
                var (start, length) = Trim(segment.Normalized, partStart, partLength, category);
                if (length == 0)
                {
                    continue;
                }

                var value = segment.Text.Substring(start, length);
                var key = TextNormalizer.ToKey(value);
                if (!IsPlausible(key, headerWords) || (category == SecretCategory.Company && DepartmentRegex().IsMatch(key)))
                {
                    continue;
                }

                results.Add(new Candidate(
                    segment.Id, start, length, value, key, category,
                    Id, "ner-" + NerLabels.StripBio(span.Label), 5, Math.Round(span.Score * 0.7, 2),
                    $"NER の推定（{SecretCategory.DisplayName(category)} {span.Score:0.00}）"));
            }
        }

        return results;
    }

    private static IEnumerable<(int Start, int Length)> SplitParts(string text, int start, int length)
    {
        var pos = start;
        foreach (Match m in SeparatorRegex().Matches(text.Substring(start, length)))
        {
            yield return (pos, start + m.Index - pos);
            pos = start + m.Index + m.Length;
        }

        yield return (pos, start + length - pos);
    }

    /// <summary>部署名・役職（「情報システム部長」「認証基盤課」など）。社名そのものではないので NER では拾わない。</summary>
    [GeneratedRegex(@"(?:部|課|係|室|局|班|部門|本部|事業部|グループ|チーム|センター)(?:長|員)?$|(?:部長|課長|係長|室長|主任|担当)$")]
    private static partial Regex DepartmentRegex();

    /// <summary>16進数のリテラル（0x9F など）。</summary>
    [GeneratedRegex(@"^0[xX][0-9A-Fa-f]+$")]
    private static partial Regex HexRegex();

    [GeneratedRegex(@"\s*[/／|｜、,，;；（）()「」『』【】<>〈〉]\s*")]
    private static partial Regex SeparatorRegex();

    private static (int Start, int Length) Trim(string text, int start, int length, string category)
    {
        var end = start + length;
        while (start < end && TrimChars.Contains(text[start]))
        {
            start++;
        }

        while (end > start && TrimChars.Contains(text[end - 1]))
        {
            end--;
        }

        if (category == SecretCategory.Person)
        {
            foreach (var h in Honorifics)
            {
                if (end - start > h.Length && text.AsSpan(start, end - start).EndsWith(h, StringComparison.Ordinal))
                {
                    end -= h.Length;
                    break;
                }
            }

            while (end > start && TrimChars.Contains(text[end - 1]))
            {
                end--;
            }
        }

        return (start, end - start);
    }

    internal static bool IsPlausible(string key, IReadOnlySet<string>? headerWords)
    {
        if (new StringInfo(key).LengthInTextElements < 2 || headerWords?.Contains(key) == true)
        {
            return false;
        }

        // 数字・記号だけのものは NER の対象外（電話番号などは正規表現が担当する）
        if (!key.Any(char.IsLetter) || HexRegex().IsMatch(key))
        {
            return false;
        }

        // 置換後のダミー（Person_001 など）を、検証で人名として拾い直さない
        var m = DummyPatterns.Any().Match(key);
        return !(m.Success && m.Length == key.Length);
    }
}
