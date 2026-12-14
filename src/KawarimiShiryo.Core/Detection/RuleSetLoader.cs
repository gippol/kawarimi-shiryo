using System.Text.RegularExpressions;
using KawarimiShiryo.Core.Text;
using Tomlyn;
using Tomlyn.Model;

namespace KawarimiShiryo.Core.Detection;

public sealed class RuleFileException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// ルールファイル（TOML）の読み込み。すべてのルールに「当たるべき例文」と「当たってはいけない例文」を求め、
/// 読み込み時に確認する。例文が無い・1件でも失敗したルールは読み込まない。
/// </summary>
public static class RuleSetLoader
{
    public static RuleSet Load(params (string Source, string Toml)[] files)
    {
        var regexRules = new List<RegexRule>();
        var contextRules = new List<ContextRule>();
        var allowlist = new HashSet<string>(StringComparer.Ordinal);
        var checks = new List<RuleCheck>();
        var minPropagate = 4;
        var headerWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (source, toml) in files)
        {
            TomlTable root;
            try
            {
                root = TomlSerializer.Deserialize<TomlTable>(toml) ?? new TomlTable();
            }
            catch (Exception ex)
            {
                checks.Add(new RuleCheck("(ファイル)", source, false, $"TOML の構文エラー: {ex.Message}"));
                continue;
            }

            if (root.TryGetValue("settings", out var s) && s is TomlTable settings &&
                settings.TryGetValue("min_propagate_length", out var mp) && mp is long mpl)
            {
                minPropagate = (int)mpl;
            }

            if (root.TryGetValue("settings", out var s2) && s2 is TomlTable settings2)
            {
                foreach (var w in Strings(settings2, "header_words"))
                {
                    headerWords.Add(TextNormalizer.ToKey(w));
                }
            }

            if (root.TryGetValue("allowlist", out var a) && a is TomlTable allow)
            {
                foreach (var v in Strings(allow, "values"))
                {
                    allowlist.Add(TextNormalizer.ToKey(v));
                }
            }

            foreach (var table in Tables(root, "rules"))
            {
                var check = TryRegexRule(table, source, out var rule);
                checks.Add(check);
                if (rule is not null && check.Passed && Unique(rule.Id, source, checks, ids))
                {
                    regexRules.Add(rule);
                }
            }

            foreach (var table in Tables(root, "context_rules"))
            {
                var check = TryContextRule(table, source, out var rule);
                checks.Add(check);
                if (rule is not null && check.Passed && Unique(rule.Id, source, checks, ids))
                {
                    contextRules.Add(rule);
                }
            }
        }

        return new RuleSet
        {
            RegexRules = regexRules,
            ContextRules = contextRules,
            Allowlist = allowlist,
            MinPropagateLength = minPropagate,
            HeaderWords = headerWords,
            Checks = checks,
        };
    }

    public static RuleSet LoadFiles(params string[] paths) =>
        Load(paths.Where(File.Exists).Select(p => (Path.GetFileName(p), File.ReadAllText(p))).ToArray());

    private static bool Unique(string id, string source, List<RuleCheck> checks, HashSet<string> ids)
    {
        if (ids.Add(id))
        {
            return true;
        }

        checks[^1] = new RuleCheck(id, source, false, "同じ ID のルールが既にあるため読み込みませんでした");
        return false;
    }

    /// <summary>正規表現ルールの検証。利用者がルールを追加する画面からも使う。</summary>
    public static RuleCheck ValidateRegexRule(RegexRule rule)
    {
        if (!SecretCategory.IsKnown(rule.Category))
        {
            return new RuleCheck(rule.Id, rule.Source, false, $"category「{rule.Category}」は不明な種類です");
        }

        if (rule.Validator is { Length: > 0 } v && !RuleValidators.Known.Contains(v, StringComparer.OrdinalIgnoreCase))
        {
            return new RuleCheck(rule.Id, rule.Source, false, $"validator「{v}」は不明です");
        }

        try
        {
            _ = rule.Regex;
        }
        catch (ArgumentException ex)
        {
            return new RuleCheck(rule.Id, rule.Source, false, $"正規表現の誤り: {ex.Message}");
        }

        if (rule.MustMatch.Count == 0 || rule.MustNotMatch.Count == 0)
        {
            return new RuleCheck(rule.Id, rule.Source, false, "must_match と must_not_match の例文をそれぞれ1件以上書いてください");
        }

        try
        {
            var missed = rule.MustMatch.Where(e => !rule.IsMatch(e)).ToList();
            var wrong = rule.MustNotMatch.Where(rule.IsMatch).ToList();
            if (missed.Count > 0 || wrong.Count > 0)
            {
                return new RuleCheck(rule.Id, rule.Source, false, Describe(missed, wrong));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new RuleCheck(rule.Id, rule.Source, false, "例文の照合がタイムアウトしました（正規表現を見直してください）");
        }

        return new RuleCheck(rule.Id, rule.Source, true, $"例文 {rule.MustMatch.Count + rule.MustNotMatch.Count} 件すべて合格");
    }

    public static RuleCheck ValidateContextRule(ContextRule rule)
    {
        if (!SecretCategory.IsKnown(rule.Category))
        {
            return new RuleCheck(rule.Id, rule.Source, false, $"category「{rule.Category}」は不明な種類です");
        }

        if (rule.Labels.Count == 0 || rule.Labels.Any(string.IsNullOrWhiteSpace))
        {
            return new RuleCheck(rule.Id, rule.Source, false, "labels を1件以上書いてください（空のラベルは使えません）");
        }

        try
        {
            _ = rule.ValueRegex;
        }
        catch (ArgumentException ex)
        {
            return new RuleCheck(rule.Id, rule.Source, false, $"value_pattern の誤り: {ex.Message}");
        }

        if (rule.MustMatch.Count == 0 || rule.MustNotMatch.Count == 0)
        {
            return new RuleCheck(rule.Id, rule.Source, false, "must_match と must_not_match の例をそれぞれ1件以上書いてください");
        }

        List<string> missed, wrong;
        try
        {
            missed = rule.MustMatch.Where(e => !rule.IsMatch(e)).Select(e => $"{e.Label}={e.Value}").ToList();
            wrong = rule.MustNotMatch.Where(rule.IsMatch).Select(e => $"{e.Label}={e.Value}").ToList();
        }
        catch (RegexMatchTimeoutException)
        {
            return new RuleCheck(rule.Id, rule.Source, false, "例の照合がタイムアウトしました（value_pattern を見直してください）");
        }

        return missed.Count > 0 || wrong.Count > 0
            ? new RuleCheck(rule.Id, rule.Source, false, Describe(missed, wrong))
            : new RuleCheck(rule.Id, rule.Source, true, $"例 {rule.MustMatch.Count + rule.MustNotMatch.Count} 件すべて合格");
    }

    private static string Describe(List<string> missed, List<string> wrong)
    {
        var parts = new List<string>();
        if (missed.Count > 0) parts.Add($"当たるべき例文に当たらない: {string.Join(" / ", missed)}");
        if (wrong.Count > 0) parts.Add($"当たってはいけない例文に当たる: {string.Join(" / ", wrong)}");
        return string.Join("。", parts);
    }

    private static RuleCheck TryRegexRule(TomlTable t, string source, out RegexRule? rule)
    {
        rule = null;
        var id = Str(t, "id");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrEmpty(Str(t, "pattern")))
        {
            return new RuleCheck(id ?? "(ID なし)", source, false, "id と pattern は必須です");
        }

        rule = new RegexRule
        {
            Id = id,
            Category = Str(t, "category") ?? SecretCategory.Other,
            Pattern = Str(t, "pattern")!,
            IgnoreCase = Bool(t, "ignore_case"),
            Priority = Int(t, "priority", 50),
            Validator = Str(t, "validator"),
            MustMatch = Strings(t, "must_match").ToList(),
            MustNotMatch = Strings(t, "must_not_match").ToList(),
            Source = source,
        };
        return ValidateRegexRule(rule);
    }

    private static RuleCheck TryContextRule(TomlTable t, string source, out ContextRule? rule)
    {
        rule = null;
        var id = Str(t, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return new RuleCheck("(ID なし)", source, false, "id は必須です");
        }

        var positions = LabelPosition.None;
        foreach (var p in Strings(t, "positions"))
        {
            positions |= p switch
            {
                "column_header" => LabelPosition.ColumnHeader,
                "row_label" => LabelPosition.RowLabel,
                "left_label" => LabelPosition.LeftLabel,
                _ => LabelPosition.None,
            };
        }

        rule = new ContextRule
        {
            Id = id,
            Category = Str(t, "category") ?? SecretCategory.Other,
            Labels = Strings(t, "labels").ToList(),
            Positions = positions == LabelPosition.None ? LabelPosition.All : positions,
            ValuePattern = Str(t, "value_pattern") ?? @"\S.{0,63}",
            Priority = Int(t, "priority", 80),
            MustMatch = Examples(t, "must_match"),
            MustNotMatch = Examples(t, "must_not_match"),
            Source = source,
        };
        return ValidateContextRule(rule);
    }

    private static List<ContextExample> Examples(TomlTable t, string key) =>
        t.TryGetValue(key, out var v) && v is TomlArray array
            ? array.OfType<TomlTable>().Select(e => new ContextExample(Str(e, "label") ?? string.Empty, Str(e, "value") ?? string.Empty)).ToList()
            : [];

    private static IEnumerable<TomlTable> Tables(TomlTable root, string key) =>
        root.TryGetValue(key, out var v) && v is TomlTableArray array ? array : [];

    private static IEnumerable<string> Strings(TomlTable t, string key) =>
        t.TryGetValue(key, out var v) && v is TomlArray array ? array.OfType<string>() : [];

    private static string? Str(TomlTable t, string key) => t.TryGetValue(key, out var v) ? v as string : null;

    private static bool Bool(TomlTable t, string key) => t.TryGetValue(key, out var v) && v is true;

    private static int Int(TomlTable t, string key, int fallback) => t.TryGetValue(key, out var v) && v is long l ? (int)l : fallback;
}
