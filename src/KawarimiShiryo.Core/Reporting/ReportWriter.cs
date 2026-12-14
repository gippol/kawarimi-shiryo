using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Export;
using KawarimiShiryo.Core.Extraction;

namespace KawarimiShiryo.Core.Reporting;

/// <summary>
/// 書き出しのレポート。既定では元の値を書かない（件数・種類・ファイル名だけ）。
/// 元の値を含む判定ログはオプトインで、保存期限を過ぎたら自動で消す。
/// </summary>
public static class ReportWriter
{
    /// <param name="scanSkipped">スキャンの時点で外したファイル（未対応の形式・暗号化・マクロ入り等）。書き出し時に外したものと合わせて載せる。</param>
    public static string Summary(ExportSession session, SecretCatalog catalog, IEnumerable<SkippedFile>? scanSkipped = null)
    {
        var skipped = AllSkipped(session, scanSkipped);
        var sb = new StringBuilder();
        sb.AppendLine($"書き出し日時: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"出力先: {(session.IsCommitted ? session.FinalDirectory : "(未確定)")}");
        sb.AppendLine($"出力したファイル: {session.Files.Count} 件");
        sb.AppendLine($"出力しなかったファイル: {skipped.Count} 件");
        sb.AppendLine($"検証で見つかったもの: {session.Findings.Count} 件（確認済み {session.Findings.Count(f => f.Acknowledged)} 件）");
        sb.AppendLine();
        sb.AppendLine("■ 置き換えた値（種類別）");
        foreach (var g in catalog.Accepted.GroupBy(e => e.Category).OrderByDescending(g => g.Count()))
        {
            sb.AppendLine($"  {SecretCategory.DisplayName(g.Key)}: {g.Count()} 種類 / {g.Sum(e => e.Occurrences.Count)} か所");
        }

        sb.AppendLine($"  除外した値: {catalog.Entries.Count(e => e.Status == EntryStatus.Excluded)} 種類");
        sb.AppendLine();
        sb.AppendLine("■ 出力したファイル（出力側の名前）");
        foreach (var f in session.Files)
        {
            sb.AppendLine($"  {f.OutputPath}（{f.Format}）");
        }

        sb.AppendLine();
        sb.AppendLine("■ 出力しなかったファイル");
        foreach (var s in skipped)
        {
            sb.AppendLine($"  [{s.ReasonText}] {s.RelativePath}  {s.Detail}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 書き出しの記録（機械で読める形）。出力しなかったファイルの一覧を、検証ツール（DocVerifier 等）が
    /// 「復元側に無くて当然のファイル」として扱えるようにする。元の値は書かない（ファイル名は report-*.txt と同じく載る）。
    /// </summary>
    public static string Manifest(ExportSession session, IEnumerable<SkippedFile>? scanSkipped = null, string? inputRoot = null)
    {
        var manifest = new
        {
            format = ManifestFormat,
            version = 1,
            generatedAt = DateTimeOffset.Now,
            inputRoot,
            outputDirectory = session.IsCommitted ? session.FinalDirectory : null,
            exported = session.Files.Select(f => new { sourcePath = Slash(f.SourcePath), outputPath = Slash(f.OutputPath), format = f.Format }),
            skipped = AllSkipped(session, scanSkipped).Select(s => new
            {
                relativePath = Slash(s.RelativePath),
                reason = s.Reason.ToString(),
                reasonText = s.ReasonText,
                detail = s.Detail,
            }),
        };

        return JsonSerializer.Serialize(manifest, ManifestJsonOptions);
    }

    public const string ManifestFormat = "kawarimi-export-manifest";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static List<SkippedFile> AllSkipped(ExportSession session, IEnumerable<SkippedFile>? scanSkipped) =>
        (scanSkipped ?? []).Concat(session.Skipped).ToList();

    private static string Slash(string path) => path.Replace('\\', '/');

    /// <summary>元の値を含む判定ログ（オプトイン）。</summary>
    public static string Decisions(SecretCatalog catalog, ExportSession session)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 判定ログ（元の値を含みます。保存期限を過ぎると自動で削除されます）");
        foreach (var e in catalog.Entries)
        {
            sb.AppendLine($"{(e.Status == EntryStatus.Accepted ? "採用" : "除外")}\t{e.CategoryName}\t{e.Display}\t→ {e.Dummy}\t{e.Occurrences.Count}か所\t{e.DetectorNames}\t{e.ReasonText}");
        }

        foreach (var f in session.Findings)
        {
            sb.AppendLine($"検証\t{f.KindText}\t{f.OutputPath}\t{f.Location}\t{f.Value}\t{(f.Acknowledged ? "確認済み" : "未確認")}");
        }

        return sb.ToString();
    }
}
