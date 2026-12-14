using System.Security.Cryptography;
using DocumentFormat.OpenXml.Packaging;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Extraction;

public enum SkipReason
{
    LockFile,
    Unsupported,
    Encrypted,
    ReadFailed,
    ParseFailed,
    ChangedAfterScan,
    WriteFailed,
    ExcludedByUser,
    UnsafeContent,
    TooLarge,
}

public static class SkipReasonNames
{
    public static string ToDisplay(this SkipReason reason) => reason switch
    {
        SkipReason.LockFile => "Office / LibreOffice のロックファイル",
        SkipReason.Unsupported => "対応していない形式",
        SkipReason.Encrypted => "パスワード保護・暗号化された Office ファイル",
        SkipReason.ReadFailed => "読み込めない",
        SkipReason.ParseFailed => "解析に失敗",
        SkipReason.ChangedAfterScan => "スキャン後に変更された",
        SkipReason.WriteFailed => "書き出しに失敗",
        SkipReason.ExcludedByUser => "利用者が出力から外した",
        SkipReason.UnsafeContent => "マクロ・埋め込みファイルを含む",
        SkipReason.TooLarge => "大きすぎる",
        _ => reason.ToString(),
    };
}

/// <summary>出力に含めなかったファイル。理由付きで一覧に出す。</summary>
public sealed record SkippedFile(string RelativePath, SkipReason Reason, string Detail)
{
    public string ReasonText => Reason.ToDisplay();
}

public sealed class ScannedFile
{
    public required string RelativePath { get; init; }

    public required string FullPath { get; init; }

    public required DocumentHandler Handler { get; init; }

    public required string Sha256 { get; init; }

    public required IReadOnlyList<TextSegment> Segments { get; init; }

    /// <summary>パスの各部分（フォルダ名・ファイル名）。ファイル名も照合の対象にする。</summary>
    public required IReadOnlyList<TextSegment> PathSegments { get; init; }
}

public sealed class ScanResult
{
    public required string InputRoot { get; init; }

    public required IReadOnlyList<ScannedFile> Files { get; init; }

    public required IReadOnlyList<SkippedFile> Skipped { get; init; }

    public IEnumerable<TextSegment> AllSegments => Files.SelectMany(f => f.Segments.Concat(f.PathSegments));
}

public sealed record ScanProgress(int Done, int Total, string CurrentFile);

/// <summary>
/// 入力フォルダの全ファイルを1回だけ解析し、テキスト片の一覧にする。
/// 迷ったら出力しない: 読めない・解析できない・暗号化されたファイルとロックファイルは除外して理由を残す。
/// </summary>
public sealed class FileScanner
{
    private static readonly string[] IgnoredDirectories = [".git", ".svn", ".hg"];

    /// <summary>読み込む1ファイルの上限（メモリに丸ごと読むため）。</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    /// <summary>Office ファイル（ZIP）を展開したときの合計の上限（ZIP 爆弾を避ける）。</summary>
    public const long MaxUncompressedBytes = 1024L * 1024 * 1024;

    public FileScanner(IEnumerable<DocumentHandler>? handlers = null)
    {
        Handlers = handlers?.ToList() ??
        [
            new WordHandler(),
            new ExcelHandler(),
            new PowerPointHandler(),
            new DelimitedTextHandler(),
            new PlainTextHandler(),
        ];
    }

    public IReadOnlyList<DocumentHandler> Handlers { get; }

    public DocumentHandler? FindHandler(string path) => Handlers.FirstOrDefault(h => h.CanHandle(path));

    public ScanResult Scan(string inputRoot, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(inputRoot);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"入力フォルダが見つかりません: {root}");
        }

        var paths = EnumerateFiles(root).ToList();
        var files = new List<ScannedFile>();
        var skipped = new List<SkippedFile>();

        for (var i = 0; i < paths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = paths[i];
            var rel = Path.GetRelativePath(root, full);
            progress?.Report(new ScanProgress(i, paths.Count, rel));

            var outcome = ScanFile(full, rel);
            if (outcome.File is not null)
            {
                files.Add(outcome.File);
            }
            else
            {
                skipped.Add(outcome.Skipped!);
            }
        }

        progress?.Report(new ScanProgress(paths.Count, paths.Count, string.Empty));
        return new ScanResult { InputRoot = root, Files = files, Skipped = skipped };
    }

    private (ScannedFile? File, SkippedFile? Skipped) ScanFile(string full, string rel)
    {
        var name = Path.GetFileName(full);
        if (IsOfficeLockFile(name))
        {
            return (null, new SkippedFile(rel, SkipReason.LockFile, "所有者名を含むため出力しません"));
        }

        var handler = FindHandler(full);
        if (handler is null)
        {
            return (null, new SkippedFile(rel, SkipReason.Unsupported, $"拡張子 {Path.GetExtension(full)} は対象外です"));
        }

        byte[] bytes;
        try
        {
            if (new FileInfo(full).Length > MaxFileBytes)
            {
                return (null, new SkippedFile(rel, SkipReason.TooLarge, $"{MaxFileBytes / 1024 / 1024} MB を超えるファイルは扱いません"));
            }

            bytes = ReadAllBytesShared(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, new SkippedFile(rel, SkipReason.ReadFailed, ErrorText.Describe(ex)));
        }

        if (handler.IsPackage && IsOleCompoundFile(bytes))
        {
            return (null, new SkippedFile(rel, SkipReason.Encrypted, "パスワードを外してから入力してください"));
        }

        try
        {
            if (handler.IsPackage && UncompressedSize(bytes) > MaxUncompressedBytes)
            {
                return (null, new SkippedFile(rel, SkipReason.TooLarge, $"展開すると {MaxUncompressedBytes / 1024 / 1024} MB を超えます"));
            }

            if (handler.FindUnsafeContent(bytes) is { } unsafeContent)
            {
                return (null, new SkippedFile(rel, SkipReason.UnsafeContent, unsafeContent + "。中身を確かめられないため出力しません"));
            }

            return (new ScannedFile
            {
                RelativePath = rel,
                FullPath = full,
                Handler = handler,
                Sha256 = Hash(bytes),
                Segments = handler.Extract(rel, bytes),
                PathSegments = BuildPathSegments(rel),
            }, null);
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or FileFormatException or IOException or InvalidOperationException or System.Xml.XmlException)
        {
            return (null, new SkippedFile(rel, SkipReason.ParseFailed, ErrorText.Describe(ex)));
        }
    }

    public static IReadOnlyList<TextSegment> BuildPathSegments(string relativePath)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var list = new List<TextSegment>(parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var text = i == parts.Length - 1 ? Path.GetFileNameWithoutExtension(parts[i]) : parts[i];
            list.Add(new TextSegment(PathSegmentId(relativePath, i), relativePath, i == parts.Length - 1 ? "ファイル名" : "フォルダ名", PartKind.FileName, SegmentContext.Empty, text, TextNormalizer.Normalize(text)));
        }

        return list;
    }

    public static string PathSegmentId(string relativePath, int index) => $"{relativePath}#path{index}";

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var file in Directory.EnumerateFiles(dir, "*", options).Order(StringComparer.OrdinalIgnoreCase))
            {
                yield return file;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir, "*", options).OrderDescending(StringComparer.OrdinalIgnoreCase))
            {
                if (!IgnoredDirectories.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase))
                {
                    stack.Push(sub);
                }
            }
        }
    }

    /// <summary>LibreOffice: ".~lock.&lt;名前&gt;#"、Microsoft Office: "~$&lt;名前&gt;"。</summary>
    public static bool IsOfficeLockFile(string fileName) =>
        (fileName.StartsWith(".~lock.", StringComparison.Ordinal) && fileName.EndsWith('#')) ||
        fileName.StartsWith("~$", StringComparison.Ordinal);

    /// <summary>暗号化された Office ファイルは ZIP ではなく OLE 複合ファイルになる。</summary>
    public static bool IsOleCompoundFile(ReadOnlySpan<byte> header) =>
        header.Length >= 8 && header[..8].SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 });

    /// <summary>他のアプリが開いていても読めるよう、書き込み・削除を許可して開く。入力は絶対に書き換えない。</summary>
    public static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>ZIP の各エントリの展開後の大きさの合計（中央ディレクトリの値）。</summary>
    public static long UncompressedSize(byte[] zip)
    {
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip, writable: false), System.IO.Compression.ZipArchiveMode.Read);
        return archive.Entries.Sum(e => e.Length);
    }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
