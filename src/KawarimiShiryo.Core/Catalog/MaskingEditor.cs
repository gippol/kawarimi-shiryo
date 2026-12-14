using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Catalog;

/// <summary>
/// 機密の一覧に従ってテキスト片を書き換える。置換は一覧に記録した出現箇所だけに行う（検出はしない）。
/// </summary>
public sealed class MaskingEditor : ITextEditor
{
    private readonly Dictionary<string, List<(Occurrence Occurrence, SecretEntry Entry)>> _bySegment;

    public MaskingEditor(SecretCatalog catalog)
    {
        catalog.EnsureDummies();
        _bySegment = catalog.OccurrencesBySegment();
    }

    public bool ApplyForcedMasks => true;

    /// <summary>位置がずれていた件数（入力がスキャン後に変わっていなければ 0 になる）。</summary>
    public int Mismatches { get; private set; }

    public IReadOnlyList<TextEdit> GetEdits(string segmentId, PartKind kind, string text)
    {
        if (!_bySegment.TryGetValue(segmentId, out var list))
        {
            return [];
        }

        var edits = new List<TextEdit>(list.Count);
        foreach (var (occ, entry) in list)
        {
            var replacement = kind == PartKind.FileName ? DummyGenerator.PathSafe(entry.Dummy!) : entry.Dummy!;
            if (occ.Start + occ.Length <= text.Length &&
                string.CompareOrdinal(text, occ.Start, occ.Value, 0, occ.Length) == 0)
            {
                edits.Add(new TextEdit(occ.Start, occ.Length, replacement));
                continue;
            }

            // 念のため: 位置がずれていたら、同じ値を探して置き換える
            Mismatches++;
            foreach (var index in TextNormalizer.FindWithBoundary(TextNormalizer.Normalize(text), entry.Key))
            {
                edits.Add(new TextEdit(index, entry.Key.Length, replacement));
            }
        }

        return edits;
    }

    /// <summary>出力先の相対パス（フォルダ名・ファイル名に含まれる機密も置き換える）。</summary>
    public string MaskPath(string relativePath)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            var isFile = i == parts.Length - 1;
            var stem = isFile ? Path.GetFileNameWithoutExtension(parts[i]) : parts[i];
            var ext = isFile ? Path.GetExtension(parts[i]) : string.Empty;
            var edits = TextEditApplier.Normalize(GetEdits(FileScanner.PathSegmentId(relativePath, i), PartKind.FileName, stem));
            if (edits.Count > 0)
            {
                // 置き換えた部分だけ、「..」や予約名にならないようにする（元の名前はそのまま）
                parts[i] = DummyGenerator.SafePathSegment(TextEditApplier.Apply(stem, edits)) + ext;
            }
        }

        return Path.Combine(parts);
    }
}
