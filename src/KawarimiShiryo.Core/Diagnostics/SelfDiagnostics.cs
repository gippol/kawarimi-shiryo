using System.Runtime.InteropServices;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Projects;

namespace KawarimiShiryo.Core.Diagnostics;

public enum CheckStatus
{
    Ok,
    Warning,
    Error,
}

public sealed record DiagnosticItem(string Name, CheckStatus Status, string Detail)
{
    public string StatusText => Status switch
    {
        CheckStatus.Ok => "OK",
        CheckStatus.Warning => "注意",
        _ => "エラー",
    };
}

/// <summary>起動時の自己診断（「診断」画面にも表示）。</summary>
public static class SelfDiagnostics
{
    public static IReadOnlyList<DiagnosticItem> Run(RuleSet rules, IDataProtector protector, string appDirectory, DiagnosticItem? ner = null)
    {
        var items = new List<DiagnosticItem>
        {
            new("アプリ", CheckStatus.Ok, $"{typeof(SelfDiagnostics).Assembly.GetName().Version} / {RuntimeInformation.FrameworkDescription} / {RuntimeInformation.ProcessArchitecture}"),
            new("配置場所", CheckStatus.Ok, appDirectory),
        };

        var failed = rules.Failures.ToList();
        items.Add(failed.Count == 0
            ? new DiagnosticItem("ルールの例文テスト", CheckStatus.Ok, $"正規表現 {rules.RegexRules.Count} 件・文脈 {rules.ContextRules.Count} 件がすべて合格")
            : new DiagnosticItem("ルールの例文テスト", CheckStatus.Error, $"{failed.Count} 件のルールを読み込みませんでした: {string.Join("、", failed.Select(f => f.RuleId))}（詳細はルール一覧）"));

        try
        {
            var probe = "probe"u8.ToArray();
            var ok = protector.Unprotect(protector.Protect(probe)).AsSpan().SequenceEqual(probe);
            items.Add(new DiagnosticItem("マッピングの暗号化", ok ? CheckStatus.Ok : CheckStatus.Error, protector.Name));
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem("マッピングの暗号化", CheckStatus.Error, ErrorText.Describe(ex)));
        }

        items.Add(ner ?? new DiagnosticItem("NER（人名・組織名の推定）", CheckStatus.Warning, "使っていません。人名・社名は辞書・正規表現・文脈ルールで検出します"));
        items.Add(new DiagnosticItem("外部通信", CheckStatus.Ok, "このアプリは外部と通信しません"));
        return items;
    }
}
