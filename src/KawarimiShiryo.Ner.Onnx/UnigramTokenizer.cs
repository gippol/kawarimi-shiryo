using System.Text.Json;

namespace KawarimiShiryo.Ner.Onnx;

/// <summary>トークン1つ。位置は元のテキストの位置（先頭の「▁」は元のテキストの空白なので長さに含めない）。</summary>
public readonly record struct Token(int Id, int Start, int Length);

/// <summary>
/// SentencePiece Unigram のトークナイザー（Hugging Face の tokenizer.json を読む）。
/// 正規化はアプリ側の 1文字→1文字 の正規化（全角英数字→半角など）を済ませたテキストを受け取る前提で行わず、
/// その代わり各トークンが元のテキストのどこに当たるかを正確に返す（NER の結果を置換位置にするため）。
/// 前処理は tokenizer.json の WhitespaceSplit + Metaspace（先頭に「▁」）と同じ。
/// </summary>
public sealed class UnigramTokenizer
{
    private const char Metaspace = '▁';
    private const double UnknownPenalty = 10.0;

    private readonly Dictionary<string, (int Id, double Score)> _vocab;
    private readonly Dictionary<string, (int Id, double Score)>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    private readonly int _maxPieceLength;
    private readonly double _unknownScore;

    public UnigramTokenizer(Dictionary<string, (int Id, double Score)> vocab, int unknownId, IReadOnlyDictionary<string, int> specialTokens)
    {
        _vocab = vocab;
        _lookup = vocab.GetAlternateLookup<ReadOnlySpan<char>>();
        _maxPieceLength = vocab.Keys.Max(k => k.Length);
        _unknownScore = vocab.Values.Min(v => v.Score) - UnknownPenalty;
        UnknownId = unknownId;
        SpecialTokens = specialTokens;
    }

    public int UnknownId { get; }

    public IReadOnlyDictionary<string, int> SpecialTokens { get; }

    public int VocabularySize => _vocab.Count;

    public static UnigramTokenizer Load(string tokenizerJsonPath)
    {
        using var stream = File.OpenRead(tokenizerJsonPath);
        using var doc = JsonDocument.Parse(stream);
        var model = doc.RootElement.GetProperty("model");
        if (model.GetProperty("type").GetString() != "Unigram")
        {
            throw new NotSupportedException("tokenizer.json の model.type が Unigram ではありません（SentencePiece Unigram のモデルだけに対応しています）。");
        }

        var vocab = new Dictionary<string, (int, double)>(StringComparer.Ordinal);
        var id = 0;
        foreach (var item in model.GetProperty("vocab").EnumerateArray())
        {
            var piece = item[0].GetString()!;
            vocab.TryAdd(piece, (id, item[1].GetDouble()));
            id++;
        }

        var special = new Dictionary<string, int>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("added_tokens", out var added))
        {
            foreach (var t in added.EnumerateArray())
            {
                special[t.GetProperty("content").GetString()!] = t.GetProperty("id").GetInt32();
            }
        }

        var unk = model.TryGetProperty("unk_id", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt32() : 0;
        return new UnigramTokenizer(vocab, unk, special);
    }

    public List<Token> Encode(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i > start)
            {
                EncodeWord(text, start, i - start, tokens);
            }
        }

        return tokens;
    }

    /// <summary>「▁」+ 単語 を Viterbi で最もスコアの高い分割にする。</summary>
    private void EncodeWord(string text, int wordStart, int wordLength, List<Token> output)
    {
        var word = Metaspace + text.Substring(wordStart, wordLength);
        var n = word.Length;
        var best = new double[n + 1];
        var from = new int[n + 1];
        var ids = new int[n + 1];
        Array.Fill(best, double.NegativeInfinity);
        best[0] = 0;

        for (var i = 0; i < n; i++)
        {
            if (double.IsNegativeInfinity(best[i]))
            {
                continue;
            }

            var hasSingle = false;
            var charLength = char.IsHighSurrogate(word[i]) && i + 1 < n ? 2 : 1;
            for (var len = 1; len <= _maxPieceLength && i + len <= n; len++)
            {
                if (!_lookup.TryGetValue(word.AsSpan(i, len), out var entry))
                {
                    continue;
                }

                if (len == charLength)
                {
                    hasSingle = true;
                }

                var score = best[i] + entry.Score;
                if (score > best[i + len])
                {
                    best[i + len] = score;
                    from[i + len] = i;
                    ids[i + len] = entry.Id;
                }
            }

            if (!hasSingle)
            {
                var score = best[i] + _unknownScore;
                if (score > best[i + charLength])
                {
                    best[i + charLength] = score;
                    from[i + charLength] = i;
                    ids[i + charLength] = UnknownId;
                }
            }
        }

        var pieces = new List<Token>();
        for (var end = n; end > 0; end = from[end])
        {
            var start = from[end];
            // word の位置 p は元のテキストの wordStart + p - 1（先頭の「▁」は元のテキストに無い）
            var textStart = Math.Max(0, start - 1) + wordStart;
            var textEnd = end - 1 + wordStart;
            pieces.Add(new Token(ids[end], textStart, Math.Max(0, textEnd - textStart)));
        }

        pieces.Reverse();
        output.AddRange(pieces);
    }
}
