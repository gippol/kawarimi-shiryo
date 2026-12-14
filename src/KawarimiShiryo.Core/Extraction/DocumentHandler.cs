using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Extraction;

/// <summary>書き換え可能なテキストの入れ物1つ（Word のラン内のテキスト要素など）。</summary>
public readonly record struct TextSlot(Func<string> Get, Action<string> Set);

/// <summary>
/// 文書を走査したときに見つかるテキストのまとまり。抽出と書き換えは同じ走査を使うので、
/// テキスト片の ID（ファイル内の通し番号）は抽出時と書き換え時で一致する。
/// </summary>
public sealed class TextUnit
{
    public required string Location { get; init; }

    public required PartKind Kind { get; init; }

    public SegmentContext Context { get; init; } = SegmentContext.Empty;

    public required IReadOnlyList<TextSlot> Slots { get; init; }

    /// <summary>
    /// 一致の有無にかかわらず、書き出し時にこの値へ置き換える（作成者などの個人を特定するプロパティ）。
    /// </summary>
    public string? ForcedMaskValue { get; init; }

    public string GetText() => Slots.Count == 1 ? Slots[0].Get() ?? string.Empty : string.Concat(Slots.Select(s => s.Get() ?? string.Empty));
}

/// <summary>書き換え時に、テキスト片ごとの編集を決める側。マスキングと復元で別の実装を使う。</summary>
public interface ITextEditor
{
    /// <summary>マスキング時は true（作成者などを固定値に置き換える）。復元時は false。</summary>
    bool ApplyForcedMasks { get; }

    IReadOnlyList<TextEdit> GetEdits(string segmentId, PartKind kind, string text);
}

/// <summary>ファイル形式ごとの抽出・書き換え。</summary>
public abstract class DocumentHandler
{
    public abstract string FormatName { get; }

    public abstract IReadOnlyCollection<string> Extensions { get; }

    /// <summary>Office ファイル（ZIP パッケージ）か。検証で生の XML も調べる対象になる。</summary>
    public virtual bool IsPackage => false;

    /// <summary>書き出してはいけない中身（マクロ・埋め込みファイルなど）の説明。無ければ null。</summary>
    public virtual string? FindUnsafeContent(byte[] content) => null;

    public bool CanHandle(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<TextSegment> Extract(string relativePath, byte[] content)
    {
        var segments = new List<TextSegment>();
        var ordinal = 0;
        Walk(content, write: false, unit =>
        {
            var id = SegmentId(relativePath, ordinal++);
            var text = unit.GetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            segments.Add(new TextSegment(id, relativePath, unit.Location, unit.Kind, unit.Context, text, TextNormalizer.Normalize(text)));
        });
        return segments;
    }

    public byte[] Rewrite(string relativePath, byte[] content, ITextEditor editor)
    {
        var ordinal = 0;
        var result = Walk(content, write: true, unit =>
        {
            var id = SegmentId(relativePath, ordinal++);
            if (editor.ApplyForcedMasks && unit.ForcedMaskValue is { } forced)
            {
                var current = unit.GetText();
                if (current.Length > 0 && current != forced)
                {
                    unit.Slots[0].Set(forced);
                    for (var i = 1; i < unit.Slots.Count; i++)
                    {
                        unit.Slots[i].Set(string.Empty);
                    }
                }

                return;
            }

            var parts = unit.Slots.Select(s => s.Get() ?? string.Empty).ToArray();
            var text = string.Concat(parts);
            if (text.Length == 0)
            {
                return;
            }

            var edits = TextEditApplier.Normalize(editor.GetEdits(id, unit.Kind, text));
            if (edits.Count == 0)
            {
                return;
            }

            if (parts.Length == 1)
            {
                unit.Slots[0].Set(TextEditApplier.Apply(text, edits));
                return;
            }

            var distributed = TextEditApplier.Distribute(parts, edits);
            for (var i = 0; i < parts.Length; i++)
            {
                if (!string.Equals(parts[i], distributed[i], StringComparison.Ordinal))
                {
                    unit.Slots[i].Set(distributed[i]);
                }
            }
        });

        return result ?? throw new InvalidOperationException("書き換え結果がありません。");
    }

    public static string SegmentId(string relativePath, int ordinal) => $"{relativePath}#{ordinal}";

    /// <summary>
    /// 文書を走査し、テキストのまとまりごとに <paramref name="visit"/> を呼ぶ。
    /// <paramref name="write"/> が true のときは、走査後の内容を返す。
    /// </summary>
    protected abstract byte[]? Walk(byte[] content, bool write, Action<TextUnit> visit);
}
