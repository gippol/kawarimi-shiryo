using System.Text.RegularExpressions;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Detection;

public sealed class RegexRule
{
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    public required string Id { get; init; }

    public required string Category { get; init; }

    public required string Pattern { get; init; }

    public bool IgnoreCase { get; init; }

    public int Priority { get; init; } = 50;

    public string? Validator { get; init; }

    public IReadOnlyList<string> MustMatch { get; init; } = [];

    public IReadOnlyList<string> MustNotMatch { get; init; } = [];

    public string Source { get; init; } = string.Empty;

    private Regex? _regex;

    public Regex Regex => _regex ??= new Regex(
        Pattern,
        RegexOptions.CultureInvariant | (IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None),
        MatchTimeout);

    /// <summary>照合（正規化後の文字列に対して）。検証器（Luhn 等）を通ったものだけ返す。</summary>
    public IEnumerable<Match> Matches(string normalized)
    {
        foreach (Match m in Regex.Matches(normalized))
        {
            if (m.Length > 0 && RuleValidators.Validate(Validator, m.Value))
            {
                yield return m;
            }
        }
    }

    public bool IsMatch(string example) => Matches(TextNormalizer.Normalize(example)).Any();
}

[Flags]
public enum LabelPosition
{
    None = 0,
    ColumnHeader = 1,
    RowLabel = 2,
    LeftLabel = 4,
    All = ColumnHeader | RowLabel | LeftLabel,
}

public sealed record ContextExample(string Label, string Value);

/// <summary>
/// 表の列見出し・行ラベル・左隣のセルがラベルに当たるとき、そのセルの値全体を機密とみなすルール。
/// </summary>
public sealed class ContextRule
{
    public required string Id { get; init; }

    public required string Category { get; init; }

    public required IReadOnlyList<string> Labels { get; init; }

    public LabelPosition Positions { get; init; } = LabelPosition.All;

    /// <summary>セルの値全体がこの形に当てはまるときだけ対象にする（前後の空白は除いて判定）。</summary>
    public string ValuePattern { get; init; } = @"\S.{0,63}";

    public int Priority { get; init; } = 80;

    public IReadOnlyList<ContextExample> MustMatch { get; init; } = [];

    public IReadOnlyList<ContextExample> MustNotMatch { get; init; } = [];

    public string Source { get; init; } = string.Empty;

    private Regex? _valueRegex;

    public Regex ValueRegex => _valueRegex ??= new Regex(
        $"^(?:{ValuePattern})$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline,
        RegexRule.MatchTimeout);

    public bool LabelMatches(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return false;
        }

        var normalized = TextNormalizer.Normalize(label).Trim().TrimEnd(':', '：', '=');
        return Labels.Any(l => ContainsLabel(normalized, TextNormalizer.Normalize(l)));
    }

    /// <summary>英数字のラベルは語として含まれるときだけ当てる（「SSID」は「BSSID」に当てない）。</summary>
    public static bool ContainsLabel(string text, string label)
    {
        if (label.Length == 0)
        {
            return false;
        }

        var index = 0;
        while ((index = text.IndexOf(label, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var end = index + label.Length;
            var okStart = !char.IsAsciiLetterOrDigit(label[0]) || index == 0 || !char.IsAsciiLetterOrDigit(text[index - 1]);
            var okEnd = !char.IsAsciiLetterOrDigit(label[^1]) || end == text.Length || !char.IsAsciiLetterOrDigit(text[end]);
            if (okStart && okEnd)
            {
                return true;
            }

            index++;
        }

        return false;
    }

    public bool ValueMatches(string normalizedValue, string? label) =>
        ValueRegex.IsMatch(normalizedValue) &&
        !(label is not null && LabelMatches(normalizedValue));

    public bool IsMatch(ContextExample example) =>
        LabelMatches(example.Label) && ValueMatches(TextNormalizer.ToKey(example.Value), example.Label);
}

public static class RuleValidators
{
    public static IReadOnlyCollection<string> Known { get; } = ["luhn", "mynumber"];

    public static bool Validate(string? validator, string value) => validator?.ToLowerInvariant() switch
    {
        null or "" => true,
        "luhn" => Luhn(value),
        "mynumber" => MyNumber(value),
        _ => false,
    };

    public static bool Luhn(string value)
    {
        var digits = value.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();
        if (digits.Length < 12)
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i];
            if (i % 2 == 1)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }

            sum += d;
        }

        return sum % 10 == 0;
    }

    /// <summary>個人番号（12桁）のチェックデジット。</summary>
    public static bool MyNumber(string value)
    {
        var digits = value.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();
        if (digits.Length != 12)
        {
            return false;
        }

        var sum = 0;
        for (var n = 1; n <= 11; n++)
        {
            var p = digits[11 - n];
            var q = n <= 6 ? n + 1 : n - 5;
            sum += p * q;
        }

        var remainder = sum % 11;
        var check = remainder <= 1 ? 0 : 11 - remainder;
        return check == digits[11];
    }
}

public sealed record RuleCheck(string RuleId, string Source, bool Passed, string Message);

/// <summary>読み込んだルールの一式。例文に1件でも失敗したルールは含めず、<see cref="Checks"/> に結果を残す。</summary>
public sealed class RuleSet
{
    public required IReadOnlyList<RegexRule> RegexRules { get; init; }

    public required IReadOnlyList<ContextRule> ContextRules { get; init; }

    public required IReadOnlySet<string> Allowlist { get; init; }

    /// <summary>この文字数未満の値は、見つかった場所以外へ広げない（「田中」が「田中央」に当たるのを防ぐ）。</summary>
    public int MinPropagateLength { get; init; } = 4;

    /// <summary>表の見出しによく使う語。セルの値がこれと同じなら、見出しとみなして文脈ルールで拾わない。</summary>
    public IReadOnlySet<string> HeaderWords { get; init; } = new HashSet<string>();

    public required IReadOnlyList<RuleCheck> Checks { get; init; }

    public IEnumerable<RuleCheck> Failures => Checks.Where(c => !c.Passed);

    public bool IsAllowed(string key) => Allowlist.Contains(key);
}
