using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Export;

/// <summary>比較表示の1片。<see cref="IsChanged"/> のものを強調する。</summary>
public sealed record ComparePiece(string Text, bool IsChanged, string? Category = null);

/// <summary>置換前と置換後の1か所（テキスト片1つ）。</summary>
public sealed class CompareRow
{
    public required string Location { get; init; }

    public required PartKind Kind { get; init; }

    public required string Before { get; init; }

    public required string After { get; init; }

    public required IReadOnlyList<ComparePiece> BeforePieces { get; init; }

    public required IReadOnlyList<ComparePiece> AfterPieces { get; init; }

    public bool IsChanged => !string.Equals(Before, After, StringComparison.Ordinal);

    /// <summary>機密の一覧による置換ではない変更（作成者などのメタデータの匿名化）や、想定と違う書き換え。</summary>
    public bool IsUnexpected { get; init; }

    public string KindName => Kind.ToDisplay();

    public string Note => !IsChanged ? string.Empty : IsUnexpected ? "一覧以外の変更（匿名化など）" : string.Empty;
}

public sealed class FileComparison
{
    public required string SourcePath { get; init; }

    public required string OutputPath { get; init; }

    public required IReadOnlyList<CompareRow> Rows { get; init; }

    public int ChangedCount => Rows.Count(r => r.IsChanged);

    public string Display => $"{SourcePath}（{ChangedCount}か所）";
}

/// <summary>
/// 書き出した結果をディスクから読み直し、入力と同じ位置のテキスト片どうしを並べる。
/// 置換した範囲は機密の一覧から求め、実際の出力がそれと一致しない片は前後の一致部分を除いた差分を強調する。
/// </summary>
public sealed class ComparisonBuilder(FileScanner scanner)
{
    public IReadOnlyList<FileComparison> Build(ScanResult scan, ExportSession session, SecretCatalog catalog, CancellationToken cancellationToken = default)
    {
        var occurrences = catalog.OccurrencesBySegment();
        var sources = scan.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        var result = new List<FileComparison>();

        foreach (var file in session.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sources.TryGetValue(file.SourcePath, out var source))
            {
                continue;
            }

            var full = Path.Combine(session.TempDirectory, file.OutputPath);
            var handler = scanner.FindHandler(full);
            if (handler is null || !File.Exists(full))
            {
                continue;
            }

            var outSegments = handler.Extract(file.OutputPath, File.ReadAllBytes(full))
                .Concat(FileScanner.BuildPathSegments(file.OutputPath))
                .ToDictionary(s => LocalId(file.OutputPath, s.Id), StringComparer.Ordinal);

            var rows = new List<CompareRow>();
            foreach (var before in source.Segments.Concat(source.PathSegments))
            {
                var after = outSegments.TryGetValue(LocalId(source.RelativePath, before.Id), out var a) ? a.Text : string.Empty;
                rows.Add(CreateRow(before, after, occurrences.GetValueOrDefault(before.Id)));
            }

            result.Add(new FileComparison { SourcePath = file.SourcePath, OutputPath = file.OutputPath, Rows = rows });
        }

        return result;
    }

    /// <summary>セグメント ID からファイルの相対パスを除いた部分（出力側はファイル名が変わるため）。</summary>
    private static string LocalId(string relativePath, string id) =>
        id.StartsWith(relativePath + "#", StringComparison.Ordinal) ? id[relativePath.Length..] : id;

    public static CompareRow CreateRow(TextSegment before, string after, List<(Occurrence Occurrence, SecretEntry Entry)>? occurrences)
    {
        var text = before.Text;
        var edits = new List<(TextEdit Edit, string Category)>();
        foreach (var (occ, entry) in occurrences ?? [])
        {
            if (entry.Dummy is null || occ.Start + occ.Length > text.Length)
            {
                continue;
            }

            var replacement = before.Kind == PartKind.FileName ? DummyGenerator.PathSafe(entry.Dummy) : entry.Dummy;
            edits.Add((new TextEdit(occ.Start, occ.Length, replacement), entry.Category));
        }

        var normalized = TextEditApplier.Normalize(edits.Select(e => e.Edit));
        var categories = new Dictionary<TextEdit, string>();
        foreach (var (edit, category) in edits)
        {
            categories.TryAdd(edit, category);
        }

        var expected = TextEditApplier.Apply(text, normalized);

        if (string.Equals(expected, after, StringComparison.Ordinal))
        {
            var beforePieces = new List<ComparePiece>();
            var afterPieces = new List<ComparePiece>();
            var pos = 0;
            foreach (var e in normalized)
            {
                if (e.Start > pos)
                {
                    beforePieces.Add(new ComparePiece(text[pos..e.Start], false));
                    afterPieces.Add(new ComparePiece(text[pos..e.Start], false));
                }

                var category = categories.GetValueOrDefault(e);
                beforePieces.Add(new ComparePiece(text.Substring(e.Start, e.Length), true, category));
                afterPieces.Add(new ComparePiece(e.Replacement, true, category));
                pos = e.End;
            }

            if (pos < text.Length)
            {
                beforePieces.Add(new ComparePiece(text[pos..], false));
                afterPieces.Add(new ComparePiece(text[pos..], false));
            }

            return new CompareRow
            {
                Location = before.Location,
                Kind = before.Kind,
                Before = text,
                After = after,
                BeforePieces = beforePieces,
                AfterPieces = afterPieces,
            };
        }

        // 一覧からの想定と違う（メタデータの匿名化など）: 前後の一致部分を除いた範囲を強調する
        var (b, a) = DiffPieces(text, after);
        return new CompareRow
        {
            Location = before.Location,
            Kind = before.Kind,
            Before = text,
            After = after,
            BeforePieces = b,
            AfterPieces = a,
            IsUnexpected = true,
        };
    }

    private static (List<ComparePiece> Before, List<ComparePiece> After) DiffPieces(string before, string after)
    {
        var prefix = 0;
        var max = Math.Min(before.Length, after.Length);
        while (prefix < max && before[prefix] == after[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < max - prefix && before[before.Length - 1 - suffix] == after[after.Length - 1 - suffix])
        {
            suffix++;
        }

        return (Split(before, prefix, suffix), Split(after, prefix, suffix));

        static List<ComparePiece> Split(string s, int prefix, int suffix)
        {
            var list = new List<ComparePiece>(3);
            if (prefix > 0) list.Add(new ComparePiece(s[..prefix], false));
            if (s.Length - prefix - suffix > 0) list.Add(new ComparePiece(s[prefix..(s.Length - suffix)], true));
            if (suffix > 0) list.Add(new ComparePiece(s[^suffix..], false));
            return list;
        }
    }
}
