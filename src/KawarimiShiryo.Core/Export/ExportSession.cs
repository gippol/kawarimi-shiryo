using KawarimiShiryo.Core.Extraction;

namespace KawarimiShiryo.Core.Export;

public enum FindingKind
{
    /// <summary>機密の一覧の値が、置換後のテキストに残っている。</summary>
    Remaining,

    /// <summary>検出器を出力に当て直したら、新たに当たった。</summary>
    NewDetection,

    /// <summary>テキストとしては抽出していない部分（グラフ・図形など）の XML に、一覧の値が残っている。</summary>
    RawRemaining,
}

public sealed class VerificationFinding
{
    public required FindingKind Kind { get; init; }

    public required string OutputPath { get; init; }

    public required string SourcePath { get; init; }

    public required string Location { get; init; }

    public required string Value { get; init; }

    public required string Category { get; init; }

    public required string Detail { get; init; }

    /// <summary>人が確認して「問題なし」とした。</summary>
    public bool Acknowledged { get; set; }

    public string KindText => Kind switch
    {
        FindingKind.Remaining => "一覧の値が残っている",
        FindingKind.NewDetection => "新たな検出",
        FindingKind.RawRemaining => "XML に値が残っている",
        _ => Kind.ToString(),
    };

    public string CategoryName => Detection.SecretCategory.DisplayName(Category);
}

public sealed record ExportedFile(string SourcePath, string OutputPath, string Format);

/// <summary>
/// 書き出しの途中経過。出力は一時フォルダにあり、検証の結果が問題なし（検出ゼロか、全件確認済み）に
/// なったときだけ <see cref="Commit"/> で出力フォルダへ移す。
/// </summary>
public sealed class ExportSession
{
    public required string TempDirectory { get; init; }

    public required string FinalDirectory { get; init; }

    public List<ExportedFile> Files { get; } = [];

    public List<SkippedFile> Skipped { get; } = [];

    public List<VerificationFinding> Findings { get; } = [];

    /// <summary>位置がずれていて探し直した件数（通常 0）。</summary>
    public int Mismatches { get; set; }

    public bool IsCommitted { get; private set; }

    public bool IsDiscarded { get; private set; }

    public bool CanCommit => !IsCommitted && !IsDiscarded && Findings.All(f => f.Acknowledged);

    public string Commit()
    {
        if (!CanCommit)
        {
            throw new InvalidOperationException("検証で見つかったものをすべて確認するまで、出力を確定できません。");
        }

        if (SameVolume(TempDirectory, FinalDirectory))
        {
            Directory.Move(TempDirectory, FinalDirectory);
        }
        else
        {
            // 一時フォルダ（プロファイル配下）と出力先が別のドライブなら、コピーしてから消す
            CopyDirectory(TempDirectory, FinalDirectory);
            Directory.Delete(TempDirectory, recursive: true);
        }

        File.SetAttributes(FinalDirectory, File.GetAttributes(FinalDirectory) & ~FileAttributes.Hidden);
        IsCommitted = true;
        return FinalDirectory;
    }

    private static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static void CopyDirectory(string source, string destination)
    {
        var staging = destination + ".partial-" + Guid.NewGuid().ToString("N");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(staging, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        Directory.CreateDirectory(staging);
        Directory.Move(staging, destination);
    }

    public void Discard()
    {
        if (IsCommitted || IsDiscarded)
        {
            return;
        }

        try
        {
            if (Directory.Exists(TempDirectory))
            {
                Directory.Delete(TempDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 消せなかった一時フォルダは次回の起動時に掃除する
        }

        IsDiscarded = true;
    }

    /// <summary>問題のあるファイルを出力から外す。</summary>
    public void ExcludeFile(string outputPath)
    {
        var file = Files.FirstOrDefault(f => f.OutputPath == outputPath);
        if (file is null)
        {
            return;
        }

        var full = Path.Combine(TempDirectory, outputPath);
        if (File.Exists(full))
        {
            File.Delete(full);
        }

        Files.Remove(file);
        Findings.RemoveAll(f => f.OutputPath == outputPath);
        Skipped.Add(new SkippedFile(file.SourcePath, SkipReason.ExcludedByUser, "検証で見つかったものがあるため"));
    }

    public const string TempPrefix = ".secretmasker-tmp-";

    /// <summary>前回の異常終了などで残った一時フォルダを消す。</summary>
    public static void CleanupStale(string outputParent)
    {
        if (!Directory.Exists(outputParent))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(outputParent, TempPrefix + "*"))
        {
            try
            {
                if (Directory.GetLastWriteTime(dir) < DateTime.Now.AddHours(-12))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
