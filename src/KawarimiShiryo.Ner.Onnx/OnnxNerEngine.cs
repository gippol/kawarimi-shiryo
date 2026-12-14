using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using KawarimiShiryo.Core.Detection.Ner;

namespace KawarimiShiryo.Ner.Onnx;

/// <summary>
/// BERT 系のトークン分類モデル（ONNX）で固有表現を推定する。モデルのフォルダには
/// model.onnx・tokenizer.json（SentencePiece Unigram）・config.json（id2label）を置く。
/// 推論は CPU だけで行い、外部とは通信しない。
/// </summary>
public sealed class OnnxNerEngine : INerEngine, IDisposable
{
    /// <summary>モデルの最大長 512 から、先頭・末尾の特殊トークンの分を引いた長さ。</summary>
    private const int MaxTokens = 510;

    private readonly InferenceSession _session;
    private readonly UnigramTokenizer _tokenizer;
    private readonly string[] _labels;
    private readonly int _bos;
    private readonly int _eos;
    private readonly bool _needsTokenTypes;

    private OnnxNerEngine(InferenceSession session, UnigramTokenizer tokenizer, string[] labels, string name)
    {
        _session = session;
        _tokenizer = tokenizer;
        _labels = labels;
        Name = name;
        _bos = tokenizer.SpecialTokens.GetValueOrDefault("<s>", tokenizer.SpecialTokens.GetValueOrDefault("[CLS]", 0));
        _eos = tokenizer.SpecialTokens.GetValueOrDefault("</s>", tokenizer.SpecialTokens.GetValueOrDefault("[SEP]", 2));
        _needsTokenTypes = session.InputMetadata.ContainsKey("token_type_ids");
    }

    public string Name { get; }

    public IReadOnlyList<string> Labels => _labels;

    public string ModelDirectory { get; private init; } = string.Empty;

    public static bool Exists(string modelDirectory) =>
        File.Exists(Path.Combine(modelDirectory, "model.onnx")) &&
        File.Exists(Path.Combine(modelDirectory, "tokenizer.json")) &&
        File.Exists(Path.Combine(modelDirectory, "config.json"));

    public static OnnxNerEngine Load(string modelDirectory)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(modelDirectory, "config.json")));
        var config = document.RootElement;
        var id2label = config.GetProperty("id2label");
        var labels = new string[id2label.EnumerateObject().Count()];
        foreach (var p in id2label.EnumerateObject())
        {
            // 壊れた（差し替えられた）config.json で範囲外の番号や抜けがあれば、読み込まない
            if (!int.TryParse(p.Name, out var index) || index < 0 || index >= labels.Length || p.Value.GetString() is not { Length: > 0 } label)
            {
                throw new InvalidDataException($"config.json の id2label が正しくありません（{p.Name}）。");
            }

            labels[index] = label;
        }

        if (labels.Any(l => l is null))
        {
            throw new InvalidDataException("config.json の id2label に抜けている番号があります。");
        }

        var baseName = config.TryGetProperty("_name_or_path", out var n) ? n.GetString() : null;
        var name = $"BERT 系 NER（{(string.IsNullOrEmpty(baseName) ? Path.GetFileName(modelDirectory) : baseName.Split('/').Last())}）";

        var tokenizer = UnigramTokenizer.Load(Path.Combine(modelDirectory, "tokenizer.json"));
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
        };
        var session = new InferenceSession(Path.Combine(modelDirectory, "model.onnx"), options);
        return new OnnxNerEngine(session, tokenizer, labels, name) { ModelDirectory = modelDirectory };
    }

    public IReadOnlyList<NerSpan> Recognize(string text)
    {
        var tokens = _tokenizer.Encode(text);
        var spans = new List<NerSpan>();
        for (var offset = 0; offset < tokens.Count; offset += MaxTokens)
        {
            var chunk = tokens.GetRange(offset, Math.Min(MaxTokens, tokens.Count - offset));
            var predictions = Predict(chunk);
            spans.AddRange(Merge(text, chunk, predictions));
        }

        return spans;
    }

    private (int Label, float Probability)[] Predict(List<Token> chunk)
    {
        var length = chunk.Count + 2;
        var ids = new long[length];
        var mask = new long[length];
        ids[0] = _bos;
        ids[^1] = _eos;
        for (var i = 0; i < chunk.Count; i++)
        {
            ids[i + 1] = chunk[i].Id;
        }

        Array.Fill(mask, 1L);
        var shape = new[] { 1, length };
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, shape)),
        };
        if (_needsTokenTypes)
        {
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[length], shape)));
        }

        using var results = _session.Run(inputs);
        var logits = results.First().AsTensor<float>();
        var labelCount = _labels.Length;
        var output = new (int, float)[chunk.Count];
        for (var t = 0; t < chunk.Count; t++)
        {
            // 先頭の特殊トークンの分だけずらす。softmax で最大のラベルとその確率
            var max = float.NegativeInfinity;
            var arg = 0;
            for (var k = 0; k < labelCount; k++)
            {
                var v = logits[0, t + 1, k];
                if (v > max)
                {
                    max = v;
                    arg = k;
                }
            }

            double sum = 0;
            for (var k = 0; k < labelCount; k++)
            {
                sum += Math.Exp(logits[0, t + 1, k] - max);
            }

            output[t] = (arg, (float)(1.0 / sum));
        }

        return output;
    }

    /// <summary>同じラベルが続くトークンを1つの固有表現にまとめる（間の空白1つは「三枝 玲奈」のような氏名のためにまたぐ）。</summary>
    private IEnumerable<NerSpan> Merge(string text, List<Token> tokens, (int Label, float Probability)[] predictions)
    {
        string? label = null;
        int start = 0, end = 0;
        var scores = new List<float>();

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var raw = _labels[predictions[i].Label];
            var current = raw == "O" ? null : NerLabels.StripBio(raw);
            var begins = raw.StartsWith("B-", StringComparison.Ordinal);

            if (token.Length == 0)
            {
                // 単独の「▁」（空白）。同じラベルの続きなら続ける
                if (current != label && label is not null)
                {
                    if (Flush() is { } s) yield return s;
                }

                continue;
            }

            if (current is not null && label == current && !begins && IsJoinable(text, end, token.Start))
            {
                end = token.Start + token.Length;
                scores.Add(predictions[i].Probability);
                continue;
            }

            if (Flush() is { } flushed)
            {
                yield return flushed;
            }

            if (current is not null)
            {
                label = current;
                start = token.Start;
                end = token.Start + token.Length;
                scores.Add(predictions[i].Probability);
            }
        }

        if (Flush() is { } last)
        {
            yield return last;
        }

        NerSpan? Flush()
        {
            if (label is null || scores.Count == 0)
            {
                label = null;
                scores.Clear();
                return null;
            }

            var span = new NerSpan(start, end - start, label, scores.Average());
            label = null;
            scores.Clear();
            return span;
        }
    }

    private static bool IsJoinable(string text, int end, int nextStart) =>
        nextStart == end || (nextStart == end + 1 && text[end] is ' ' or '　');

    public void Dispose() => _session.Dispose();
}
