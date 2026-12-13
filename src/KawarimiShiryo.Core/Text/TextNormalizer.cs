namespace KawarimiShiryo.Core.Text;

/// <summary>
/// 照合用の正規化。変換対象の文字を一覧で明示し、すべて「1文字→1文字」にすることで
/// 正規化後の位置がそのまま原文の位置になる（位置の対応表を持つ必要がない）。
/// 全角コロン「：」のように文の区切りとして意味を持つ文字は変換しない。
/// </summary>
public static class TextNormalizer
{
    private const char FullWidthColon = (char)0xFF1A;      // ：
    private const char FullWidthFirst = (char)0xFF01;      // ！
    private const char FullWidthLast = (char)0xFF5E;       // ～
    private const char IdeographicSpace = (char)0x3000;

    /// <summary>変換規則の一覧（診断画面と設計の確認用）。</summary>
    public static IReadOnlyList<(string From, string To, string Note)> Conversions { get; } =
    [
        ("！〜～（U+FF01〜U+FF5E）", "! 〜 ~", "全角英数字・記号を半角へ（全角コロン「：」は除く）"),
        ("全角スペース（U+3000）", "半角スペース", "空白の表記ゆれを吸収"),
        ("‐ ‑ ‒ −（U+2010〜2012, U+2212）、﹣（U+FE63）", "-", "ハイフンに似た文字"),
    ];

    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        char[]? buffer = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var n = NormalizeChar(c);
            if (n == c)
            {
                continue;
            }

            buffer ??= text.ToCharArray();
            buffer[i] = n;
        }

        return buffer is null ? text : new string(buffer);
    }

    public static char NormalizeChar(char c)
    {
        if (c >= FullWidthFirst && c <= FullWidthLast && c != FullWidthColon)
        {
            return (char)(c - 0xFEE0);
        }

        return c switch
        {
            IdeographicSpace => ' ',
            (char)0x2010 or (char)0x2011 or (char)0x2012 or (char)0x2212 or (char)0xFE63 => '-',
            _ => c,
        };
    }

    /// <summary>機密の一覧のキー（正規化して前後の空白を除いたもの）。</summary>
    public static string ToKey(string value) => Normalize(value).Trim();

    /// <summary>ASCII の英数字か（照合時の語の境界判定に使う）。</summary>
    public static bool IsAsciiWordChar(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_';

    /// <summary>
    /// <paramref name="text"/> の中から <paramref name="key"/> を探す。キーの先頭・末尾が英数字なら、
    /// 隣が英数字の位置（別の語の一部）は除く。例: "1234" は "12345" の中では当たらない。
    /// </summary>
    public static IEnumerable<int> FindWithBoundary(string text, string key)
    {
        if (key.Length == 0 || text.Length < key.Length)
        {
            yield break;
        }

        var checkStart = IsAsciiWordChar(key[0]);
        var checkEnd = IsAsciiWordChar(key[^1]);
        var index = 0;
        while ((index = text.IndexOf(key, index, StringComparison.Ordinal)) >= 0)
        {
            var end = index + key.Length;
            var okStart = !checkStart || index == 0 || !IsAsciiWordChar(text[index - 1]);
            var okEnd = !checkEnd || end == text.Length || !IsAsciiWordChar(text[end]);
            if (okStart && okEnd)
            {
                yield return index;
                index = end;
            }
            else
            {
                index++;
            }
        }
    }

    /// <summary>文字数（サロゲートペアは1文字）。短い値を伝播させない判定に使う。</summary>
    public static int CountTextElements(string value)
    {
        var count = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsLowSurrogate(value[i]))
            {
                count++;
            }
        }

        return count;
    }
}
