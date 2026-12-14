using System.Text;
using System.Text.RegularExpressions;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Detection;

/// <summary>電話・メール・IP・鍵など、形式が決まった値。</summary>
public sealed class RegexDetector(IReadOnlyList<RegexRule> rules) : IDetector
{
    public string Id => DetectorIds.Regex;

    public string Name => "正規表現";

    public IEnumerable<Candidate> Detect(TextSegment segment)
    {
        var results = new List<Candidate>();
        foreach (var rule in rules)
        {
            try
            {
                foreach (var m in rule.Matches(segment.Normalized))
                {
                    var (start, length) = Trimmed(segment, m.Index, m.Length);
                    if (length == 0)
                    {
                        continue;
                    }

                    var value = segment.Text.Substring(start, length);
                    results.Add(new Candidate(
                        segment.Id, start, length, value, TextNormalizer.ToKey(value), rule.Category,
                        Id, rule.Id, rule.Priority, 0.9, $"ルール {rule.Id}"));
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // 1つのテキスト片で時間がかかりすぎたルールは、そのテキスト片についてだけ諦める
            }
        }

        return results;
    }

    internal static (int Start, int Length) Trimmed(TextSegment segment, int start, int length)
    {
        var end = start + length;
        while (start < end && char.IsWhiteSpace(segment.Text[start])) start++;
        while (end > start && char.IsWhiteSpace(segment.Text[end - 1])) end--;
        return (start, end - start);
    }
}

/// <summary>表の列見出しや行ラベルが「SSID」「パスワード」などのとき、そのセルの値全体を候補にする。</summary>
public sealed class ContextRuleDetector(IReadOnlyList<ContextRule> rules, IReadOnlySet<string>? headerWords = null) : IDetector
{
    public string Id => DetectorIds.Context;

    public string Name => "文脈ルール";

    public IEnumerable<Candidate> Detect(TextSegment segment)
    {
        var ctx = segment.Context;
        if (!ctx.HasTableLabels)
        {
            yield break;
        }

        var (start, length) = RegexDetector.Trimmed(segment, 0, segment.Text.Length);
        if (length == 0)
        {
            yield break;
        }

        var normalizedValue = segment.Normalized.Substring(start, length);
        if (LooksLikeHeader(normalizedValue))
        {
            yield break;
        }

        foreach (var rule in rules)
        {
            var label = FindLabel(rule, ctx);
            if (label is null || !Matches(rule, normalizedValue, label))
            {
                continue;
            }

            var value = segment.Text.Substring(start, length);
            yield return new Candidate(
                segment.Id, start, length, value, TextNormalizer.ToKey(value), rule.Category,
                Id, rule.Id, rule.Priority, 0.8, $"「{label}」の値（ルール {rule.Id}）");
            yield break;
        }
    }

    /// <summary>時間がかかりすぎたルールは、このテキスト片についてだけ諦める（利用者のルールで止まらないように）。</summary>
    private static bool Matches(ContextRule rule, string normalizedValue, string label)
    {
        try
        {
            return rule.ValueMatches(normalizedValue, label);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>「電話番号」「備考」のような見出しの語は値として扱わない（見出し行のセルを拾わないため）。</summary>
    private bool LooksLikeHeader(string value) =>
        (headerWords?.Contains(value) ?? false) ||
        (value.Length <= 12 && !value.Any(char.IsAsciiDigit) && rules.Any(r => r.Labels.Any(l => ContextRule.ContainsLabel(value, TextNormalizer.Normalize(l)))));

    private static string? FindLabel(ContextRule rule, SegmentContext ctx)
    {
        if (rule.Positions.HasFlag(LabelPosition.LeftLabel) && rule.LabelMatches(ctx.LeftLabel)) return ctx.LeftLabel;
        if (rule.Positions.HasFlag(LabelPosition.ColumnHeader) && rule.LabelMatches(ctx.ColumnHeader)) return ctx.ColumnHeader;
        if (rule.Positions.HasFlag(LabelPosition.RowLabel) && rule.LabelMatches(ctx.RowLabel)) return ctx.RowLabel;
        return null;
    }
}

/// <summary>案件の辞書に登録した語。表記ゆれ（全半角・空白・法人格）を吸収して探す。</summary>
public sealed class DictionaryDetector : IDetector
{
    private static readonly string[][] LegalForms =
    [
        ["株式会社", "(株)", "㈱"],
        ["有限会社", "(有)", "㈲"],
        ["合同会社", "(同)"],
    ];

    private readonly List<(DictionaryTerm Term, string Key, Regex Regex)> _terms;

    public DictionaryDetector(IEnumerable<DictionaryTerm> terms)
    {
        _terms = terms
            .Where(t => !string.IsNullOrWhiteSpace(t.Value))
            .Select(t => (t, TextNormalizer.ToKey(t.Value), BuildPattern(t.Value)))
            .OrderByDescending(x => x.Item2.Length)
            .ToList();
    }

    public string Id => DetectorIds.Dictionary;

    public string Name => "辞書";

    public IEnumerable<Candidate> Detect(TextSegment segment)
    {
        var results = new List<Candidate>();
        foreach (var (term, key, regex) in _terms)
        {
            try
            {
                foreach (Match m in regex.Matches(segment.Normalized))
                {
                    results.Add(new Candidate(
                        segment.Id, m.Index, m.Length, segment.Text.Substring(m.Index, m.Length), key, term.Category,
                        Id, "dictionary", 100, 1.0, $"辞書「{term.Value}」"));
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // 辞書の語は正規表現の記号を逃がしてあるので通常は起きない。起きたらこの語だけ諦める
            }
        }

        return results;
    }

    /// <summary>空白の有無と法人格の書き方（株式会社・(株)・㈱）を区別しない正規表現にする。</summary>
    public static Regex BuildPattern(string term)
    {
        var normalized = TextNormalizer.ToKey(term);
        var tokens = new List<string>();
        var i = 0;
        while (i < normalized.Length)
        {
            var form = LegalForms.SelectMany(f => f.Select(v => (Variant: v, Forms: f)))
                .FirstOrDefault(x => normalized.AsSpan(i).StartsWith(x.Variant, StringComparison.Ordinal));
            if (form.Variant is not null)
            {
                tokens.Add("(?:" + string.Join("|", form.Forms.Select(Regex.Escape)) + ")");
                i += form.Variant.Length;
                continue;
            }

            if (!char.IsWhiteSpace(normalized[i]))
            {
                tokens.Add(Regex.Escape(normalized[i].ToString()));
            }

            i++;
        }

        var sb = new StringBuilder();
        if (normalized.Length > 0 && TextNormalizer.IsAsciiWordChar(normalized[0])) sb.Append("(?<![A-Za-z0-9_])");
        sb.Append(string.Join("[ \\t]*", tokens));
        if (normalized.Length > 0 && TextNormalizer.IsAsciiWordChar(normalized[^1])) sb.Append("(?![A-Za-z0-9_])");
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexRule.MatchTimeout);
    }
}

/// <summary>
/// 未知の形式のトークン・鍵を拾う安全網。英字と数字が混ざり、ばらつき（シャノンエントロピー）が大きい長い文字列。
/// </summary>
public sealed partial class EntropyDetector(double threshold = 3.5, int minLength = 20) : IDetector
{
    public string Id => DetectorIds.Entropy;

    public string Name => "エントロピー";

    public IEnumerable<Candidate> Detect(TextSegment segment)
    {
        if (segment.Kind == PartKind.FileName)
        {
            yield break;
        }

        foreach (Match m in TokenRegex().Matches(segment.Normalized))
        {
            if (m.Length < minLength || !LooksRandom(m.Value, out var entropy) || entropy < threshold)
            {
                continue;
            }

            var value = segment.Text.Substring(m.Index, m.Length);
            yield return new Candidate(
                segment.Id, m.Index, m.Length, value, TextNormalizer.ToKey(value), SecretCategory.Secret,
                Id, "entropy", 10, 0.5, $"ランダムな文字列（エントロピー {entropy:0.0}）");
        }
    }

    public static double ShannonEntropy(string value)
    {
        var counts = new Dictionary<char, int>();
        foreach (var c in value)
        {
            counts[c] = counts.GetValueOrDefault(c) + 1;
        }

        return counts.Values.Sum(n =>
        {
            var p = (double)n / value.Length;
            return -p * Math.Log2(p);
        });
    }

    /// <summary>
    /// 区切り文字（_ - / + =）で分けた部分のどれかが、8文字以上で英字と数字が混ざっているか、
    /// 16文字以上で大文字と小文字が混ざっていること。"KawarimiShiryo_Core_Tests_2024" のような識別子は除く。
    /// </summary>
    private static bool LooksRandom(string token, out double entropy)
    {
        entropy = ShannonEntropy(token);
        foreach (var part in token.Split('_', '-', '/', '+', '='))
        {
            var hasDigit = part.Any(char.IsAsciiDigit);
            var hasLetter = part.Any(char.IsAsciiLetter);
            if (part.Length >= 8 && hasDigit && hasLetter && part.Count(char.IsAsciiDigit) >= 2)
            {
                return true;
            }

            if (part.Length >= 16 && part.Any(char.IsAsciiLetterUpper) && part.Any(char.IsAsciiLetterLower) && CaseChanges(part) >= 4)
            {
                return true;
            }
        }

        return false;
    }

    private static int CaseChanges(string part)
    {
        var changes = 0;
        for (var i = 1; i < part.Length; i++)
        {
            if (char.IsAsciiLetterUpper(part[i]) != char.IsAsciiLetterUpper(part[i - 1]))
            {
                changes++;
            }
        }

        return changes;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_\-+/=])[A-Za-z0-9_\-+/=]{16,256}(?![A-Za-z0-9_\-+/=])")]
    private static partial Regex TokenRegex();
}
