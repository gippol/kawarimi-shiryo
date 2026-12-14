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

    /// <summary>ダミーごとに、前後の英数字の境界を見るか。</summary>
    private readonly Dictionary<string, (bool Start, bool End)> _boundaries = new(StringComparer.Ordinal);

    private readonly Regex? _pattern;

    public Restorer(MappingTable mapping)
    {
        foreach (var e in mapping.Entries.Values.Where(e => !string.IsNullOrEmpty(e.Dummy)))
        {
            Add(e.Dummy, e);
            Add(DummyGenerator.PathSafe(e.Dummy), e);
        }

        if (_toOriginal.Count > 0)
        {
            // 長いダミーから先に当てる（Person_1000 の一部が Person_100 に当たらないように）
            var alternatives = _toOriginal.Keys.OrderByDescending(k => k.Length).Select(k =>
                (_boundaries[k].Start ? @"(?<![A-Za-z0-9])" : string.Empty) +
                Regex.Escape(k) +
                (_boundaries[k].End ? @"(?![A-Za-z0-9])" : string.Empty));
            _pattern = new Regex(string.Join("|", alternatives), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>
    /// 境界は匿名化（<see cref="TextNormalizer.FindWithBoundary"/>）と同じ規則にする: 元の値の端が英数字のときだけ、
    /// その側の隣が英数字の位置を除く。日本語の値は英数字の隣（"&amp;C鳳凰商事"・"第3鳳凰商事"）でも置き換わるので、
    /// ダミーの形（Company_001 は英数字で始まる）で境界を決めると、その位置のダミーが元に戻らない。
    /// </summary>
    private void Add(string dummy, MappingEntry entry)
    {
        if (!_toOriginal.TryAdd(dummy, entry.Original))
        {
            return;
        }

        var key = string.IsNullOrEmpty(entry.Key) ? TextNormalizer.ToKey(entry.Original) : entry.Key;
        _boundaries[dummy] = (
            TextNormalizer.IsAsciiWordChar(dummy[0]) && (key.Length == 0 || TextNormalizer.IsAsciiWordChar(key[0])),
            TextNormalizer.IsAsciiWordChar(dummy[^1]) && (key.Length == 0 || TextNormalizer.IsAsciiWordChar(key[^1])));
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
