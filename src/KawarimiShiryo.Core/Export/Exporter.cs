using DocumentFormat.OpenXml.Packaging;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Extraction;

namespace KawarimiShiryo.Core.Export;

public sealed record ExportProgress(int Done, int Total, string Stage);

/// <summary>
/// 置換して一時フォルダへ書き出し、検証する。入力ファイルは絶対に開いて書き込まない。
/// 一時フォルダは利用者のプロファイル配下（<paramref name="stagingRoot"/>）に作る。出力先が OneDrive や共有フォルダでも、
/// 検証を通って確定するまでは同期・共有されない。
/// </summary>
public sealed class Exporter(Verifier verifier, string? stagingRoot = null)
{
    public static string DefaultStagingRoot => Path.Combine(AppIdentity.DefaultDataDirectory, "staging");

    public string StagingRoot { get; } = Path.GetFullPath(stagingRoot ?? DefaultStagingRoot);

    public ExportSession Export(
        ScanResult scan,
        SecretCatalog catalog,
        string outputParent,
        IProgress<ExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var parent = Path.GetFullPath(outputParent);
        var input = Path.GetFullPath(scan.InputRoot);
        if (IsSameOrInside(parent, input))
        {
            throw new InvalidOperationException("出力先は入力フォルダの外にしてください（次のスキャンで出力を読み込んでしまうため）。");
        }

        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(StagingRoot);
        ExportSession.CleanupStale(parent);
        ExportSession.CleanupStale(StagingRoot);

        var session = new ExportSession
        {
            TempDirectory = Path.Combine(StagingRoot, ExportSession.TempPrefix + Guid.NewGuid().ToString("N")),
            FinalDirectory = UniqueDirectory(Path.Combine(parent, $"masked_{DateTime.Now:yyyyMMdd_HHmmss}")),
        };
        var temp = Directory.CreateDirectory(session.TempDirectory);
        temp.Attributes |= FileAttributes.Hidden;

        try
        {
            var editor = new MaskingEditor(catalog);
            var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var total = scan.Files.Count;

            for (var i = 0; i < total; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = scan.Files[i];
                progress?.Report(new ExportProgress(i, total, "書き出し"));

                byte[] bytes;
                try
                {
                    bytes = FileScanner.ReadAllBytesShared(file.FullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    session.Skipped.Add(new SkippedFile(file.RelativePath, SkipReason.ReadFailed, ErrorText.Describe(ex)));
                    continue;
                }

                if (FileScanner.Hash(bytes) != file.Sha256)
                {
                    session.Skipped.Add(new SkippedFile(file.RelativePath, SkipReason.ChangedAfterScan, "もう一度スキャンしてください"));
                    continue;
                }

                byte[] output;
                try
                {
                    output = file.Handler.Rewrite(file.RelativePath, bytes, editor);
                }
                catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or IOException or InvalidOperationException or System.Text.EncoderFallbackException or System.Xml.XmlException)
                {
                    session.Skipped.Add(new SkippedFile(file.RelativePath, SkipReason.WriteFailed, ErrorText.Describe(ex)));
                    continue;
                }

                var outRel = UniquePath(editor.MaskPath(file.RelativePath), usedPaths);
                var outFull = EnsureInside(session.TempDirectory, outRel);
                Directory.CreateDirectory(Path.GetDirectoryName(outFull)!);
                File.WriteAllBytes(outFull, output);
                session.Files.Add(new ExportedFile(file.RelativePath, outRel, file.Handler.FormatName));
            }

            session.Mismatches = editor.Mismatches;
            progress?.Report(new ExportProgress(total, total, "検証"));
            session.Findings.AddRange(verifier.Verify(session, catalog, cancellationToken));
            return session;
        }
        catch
        {
            session.Discard();
            throw;
        }
    }

    /// <summary>書き込み先が base の中にあることを確かめる（ダミーが「..」などでも外に書かない）。</summary>
    public static string EnsureInside(string baseDirectory, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(baseDirectory, relative));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"書き込み先がフォルダの外になります: {relative}");
        }

        return full;
    }

    private static bool IsSameOrInside(string path, string root)
    {
        var p = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
        var r = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    public static string UniqueDirectory(string path)
    {
        var candidate = path;
        for (var n = 2; Directory.Exists(candidate); n++)
        {
            candidate = $"{path}_{n}";
        }

        return candidate;
    }

    /// <summary>ファイル名の置換で同じ名前になったときは番号を付ける。</summary>
    private static string UniquePath(string relative, HashSet<string> used)
    {
        if (used.Add(relative))
        {
            return relative;
        }

        var dir = Path.GetDirectoryName(relative) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(relative);
        var ext = Path.GetExtension(relative);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(dir, $"{stem}_{n}{ext}");
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
