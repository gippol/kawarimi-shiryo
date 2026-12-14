using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Diagnostics;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.App.ViewModels;

/// <summary>診断（起動時の自己診断・ルールの例文テスト）と、例文付きでルールを追加する画面。</summary>
public sealed partial class MainViewModel
{
    public ObservableCollection<DiagnosticItem> DiagnosticItems { get; } = [];

    public ObservableCollection<RuleCheck> RuleChecks { get; } = [];

    public IReadOnlyList<NormalizationRow> NormalizationRows { get; } =
        TextNormalizer.Conversions.Select(c => new NormalizationRow(c.From, c.To, c.Note)).ToList();

    public IReadOnlyList<CategoryChoice> AllCategories { get; } =
        SecretCategory.All.Select(c => new CategoryChoice(c, SecretCategory.DisplayName(c))).OrderBy(c => c.Name).ToList();

    [ObservableProperty]
    private string _testerId = "my-rule";

    [ObservableProperty]
    private string _testerCategory = SecretCategory.Other;

    [ObservableProperty]
    private string _testerPattern = string.Empty;

    [ObservableProperty]
    private string _testerMustMatch = string.Empty;

    [ObservableProperty]
    private string _testerMustNotMatch = string.Empty;

    [ObservableProperty]
    private bool _testerIgnoreCase;

    [ObservableProperty]
    private string _testerResult = "パターンと例文を入力して「試す」を押してください。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddUserRuleCommand))]
    private bool _testerPassed;

    private void RunDiagnostics()
    {
        DiagnosticItems.Clear();
        foreach (var item in SelfDiagnostics.Run(_services.Rules, _services.Protector, _services.AppDirectory, _services.Ner.Diagnose()))
        {
            DiagnosticItems.Add(item);
        }

        RuleChecks.Clear();
        foreach (var c in _services.Rules.Checks.OrderBy(c => c.Passed).ThenBy(c => c.Source).ThenBy(c => c.RuleId))
        {
            RuleChecks.Add(c);
        }
    }

    [RelayCommand]
    private void ReloadRules()
    {
        _services.ReloadRules();
        RunDiagnostics();
        StatusText = "ルールを読み直しました。反映するにはもう一度スキャンしてください。";
    }

    // 試した後に中身を変えたら、もう一度「試す」まで追加できない（未検証のルールを保存しない）
    partial void OnTesterIdChanged(string value) => TesterPassed = false;

    partial void OnTesterCategoryChanged(string value) => TesterPassed = false;

    partial void OnTesterIgnoreCaseChanged(bool value) => TesterPassed = false;

    partial void OnTesterPatternChanged(string value) => TesterPassed = false;

    partial void OnTesterMustMatchChanged(string value) => TesterPassed = false;

    partial void OnTesterMustNotMatchChanged(string value) => TesterPassed = false;

    private RegexRule BuildTesterRule() => new()
    {
        Id = TesterId.Trim(),
        Category = TesterCategory,
        Pattern = TesterPattern,
        IgnoreCase = TesterIgnoreCase,
        MustMatch = Lines(TesterMustMatch),
        MustNotMatch = Lines(TesterMustNotMatch),
        Source = "user-rules.toml",
    };

    private static List<string> Lines(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();

    [RelayCommand]
    private void TestRule()
    {
        var rule = BuildTesterRule();
        var check = RuleSetLoader.ValidateRegexRule(rule);
        var sb = new StringBuilder();
        sb.AppendLine(check.Passed ? "合格: " + check.Message : "不合格: " + check.Message);

        if (!check.Message.StartsWith("正規表現の誤り", StringComparison.Ordinal))
        {
            foreach (var example in rule.MustMatch.Concat(rule.MustNotMatch))
            {
                try
                {
                    var hits = rule.Matches(TextNormalizer.Normalize(example)).Select(m => $"「{m.Value}」").ToList();
                    sb.AppendLine($"  {example}  →  {(hits.Count == 0 ? "当たらない" : string.Join(" ", hits))}");
                }
                catch (RegexMatchTimeoutException)
                {
                    sb.AppendLine($"  {example}  →  タイムアウト");
                }
            }
        }

        if (rule.Id.Length == 0)
        {
            sb.AppendLine("ID を入力してください。");
            check = check with { Passed = false };
        }

        if (_services.Rules.RegexRules.Any(r => r.Id == rule.Id) || _services.Rules.ContextRules.Any(r => r.Id == rule.Id))
        {
            sb.AppendLine($"ID「{rule.Id}」は既にあります。別の ID にしてください。");
            check = check with { Passed = false };
        }

        TesterResult = sb.ToString();
        TesterPassed = check.Passed;
    }

    /// <summary>例文に合格したルールだけを利用者のルールファイルへ追加する。</summary>
    [RelayCommand(CanExecute = nameof(TesterPassed))]
    private void AddUserRule()
    {
        var rule = BuildTesterRule();
        var sb = new StringBuilder();
        if (!File.Exists(_services.UserRulesPath))
        {
            sb.AppendLine("# 利用者が追加したルール（既定ルールと同じ形式。例文に失敗したルールは読み込まれません）");
        }

        sb.AppendLine();
        sb.AppendLine("[[rules]]");
        sb.AppendLine($"id = {TomlString(rule.Id)}");
        sb.AppendLine($"category = {TomlString(rule.Category)}");
        sb.AppendLine($"pattern = {TomlLiteral(rule.Pattern)}");
        if (rule.IgnoreCase)
        {
            sb.AppendLine("ignore_case = true");
        }

        sb.AppendLine($"must_match = [{string.Join(", ", rule.MustMatch.Select(TomlString))}]");
        sb.AppendLine($"must_not_match = [{string.Join(", ", rule.MustNotMatch.Select(TomlString))}]");
        File.AppendAllText(_services.UserRulesPath, sb.ToString(), new UTF8Encoding(false));

        ReloadRules();
        TesterPassed = false;
        TesterResult = $"ルール「{rule.Id}」を追加しました（{_services.UserRulesPath}）。";
    }

    private static string TomlString(string value) => Core.Projects.ProjectStore.TomlQuote(value);

    /// <summary>
    /// 正規表現は TOML のリテラル文字列（'…'。バックスラッシュをそのまま書ける）で保存する。
    /// リテラル文字列で書けない値（' や改行・制御文字を含むもの）は、エスケープした基本文字列にする。
    /// </summary>
    private static string TomlLiteral(string value) =>
        value.Contains('\'') || value.Any(char.IsControl) ? TomlString(value) : $"'{value}'";
}

public sealed record NormalizationRow(string From, string To, string Note);
