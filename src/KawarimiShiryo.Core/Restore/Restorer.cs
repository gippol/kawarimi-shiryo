using System.Text.RegularExpressions;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Restore;

public sealed record UnresolvedDummy(string FilePath, string Location, string Value);

public sealed record TextRestoreResult(string Text, int Replaced, IReadOnlyList<UnresolvedDummy> Unresolved);

public sealed record FolderRestoreResult(
    string OutputDirectory,
    int FileCount,
    int Replaced,
    IReadOnlyList<UnresolvedDummy> Unresolved,
    IReadOnlyList<SkippedFile> Skipped);

/// <summary>
/// LLM の回答（貼り付けたテキスト、または戻ってきたファイル）のダミーを元の値に戻す。
/// 元に戻せなかったダミー（LLM が形を崩したもの、存在しない番号など）は一覧で示す。
/// </summary>
public sealed class Restorer
{
    private readonly Dictionary<string, string> _toOriginal = new(StringComparer.Ordinal);
    private readonly Regex? _pattern;

    public Restorer(MappingTable mapping)
    {
        foreach (var e in mapping.Entries.Values.Where(e => !string.IsNullOrEmpty(e.Dummy)))
        {
            _toOriginal.TryAdd(e.Dummy, e.Original);
            var safe = DummyGenerator.PathSafe(e.Dummy);
            _toOriginal.TryAdd(safe, e.Original);
        }

        if (_toOriginal.Count > 0)
        {
            // 長いダミーから先に当てる（Person_001 が Person_0010 の一部に当たらないように境界も見る）
            var alternatives = _toOriginal.Keys.OrderByDescending(k => k.Length).Select(k =>
                (TextNormalizer.IsAsciiWordChar(k[0]) ? @"(?<![A-Za-z0-9])" : string.Empty) +
                Regex.Escape(k) +
                (TextNormalizer.IsAsciiWordChar(k[^1]) ? @"(?![A-Za-z0-9])" : string.Empty));
            _pattern = new Regex(string.Join("|", alternatives), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        }
    }

    public int DummyCount => _toOriginal.Count;

    public TextRestoreResult RestoreText(string text, string location = "貼り付けたテキスト")
    {
        var edits = FindEdits(text);
        var restored = TextEditApplier.Apply(text, edits);
        return new TextRestoreResult(restored, edits.Count, FindUnresolved(restored, string.Empty, location).ToList());
    }

    public FolderRestoreResult RestoreFolder(string inputRoot, string outputParent, FileScanner scanner, CancellationToken cancellationToken = default)
    {
        var scan = scanner.Scan(inputRoot, cancellationToken: cancellationToken);
        var output = Export.Exporter.UniqueDirectory(Path.Combine(Path.GetFullPath(outputParent), $"restored_{DateTime.Now:yyyyMMdd_HHmmss}"));
        var editor = new RestoreEditor(this);
        var unresolved = new List<UnresolvedDummy>();
        var skipped = scan.Skipped.ToList();
        var count = 0;

        foreach (var file in scan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var bytes = FileScanner.ReadAllBytesShared(file.FullPath);
                var restored = file.Handler.Rewrite(file.RelativePath, bytes, editor);
                var outRel = RestorePath(file.RelativePath);
                var full = Export.Exporter.EnsureInside(output, outRel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, restored);
                count++;

                foreach (var segment in file.Handler.Extract(outRel, restored))
                {
                    unresolved.AddRange(FindUnresolved(segment.Text, outRel, segment.Location));
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or RegexMatchTimeoutException)
            {
                skipped.Add(new SkippedFile(file.RelativePath, SkipReason.WriteFailed, ErrorText.Describe(ex)));
            }
        }

        return new FolderRestoreResult(output, count, editor.Replaced, unresolved, skipped);
    }

    internal List<TextEdit> FindEdits(string text)
    {
        if (_pattern is null)
        {
            return [];
        }

        return _pattern.Matches(text).Select(m => new TextEdit(m.Index, m.Length, _toOriginal[m.Value])).ToList();
    }

    private IEnumerable<UnresolvedDummy> FindUnresolved(string text, string file, string location) =>
        DummyPatterns.Any().Matches(text)
            .Where(m => !_toOriginal.ContainsKey(m.Value))
            .Select(m => new UnresolvedDummy(file, location, m.Value));

    private string RestorePath(string relative)
    {
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            var isFile = i == parts.Length - 1;
            var stem = isFile ? Path.GetFileNameWithoutExtension(parts[i]) : parts[i];
            var ext = isFile ? Path.GetExtension(parts[i]) : string.Empty;
            var edits = FindEdits(stem);
            if (edits.Count > 0)
            {
                parts[i] = DummyGenerator.SafePathSegment(TextEditApplier.Apply(stem, edits)) + ext;
            }
        }

        return Path.Combine(parts);
    }

    private sealed class RestoreEditor(Restorer restorer) : ITextEditor
    {
        public bool ApplyForcedMasks => false;

        public int Replaced { get; private set; }

        public IReadOnlyList<TextEdit> GetEdits(string segmentId, PartKind kind, string text)
        {
            var edits = restorer.FindEdits(text);
            Replaced += edits.Count;
            return edits;
        }
    }
}
