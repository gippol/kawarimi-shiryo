using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace KawarimiShiryo.Core.Detection.Ner;

/// <summary>
/// 別プロセスの NER（GiNZA など Python のライブラリ）と、標準入出力の JSON Lines でやり取りするエンジン。
/// <para>
/// 取り決め（1行に JSON 1つ、UTF-8）:
/// 起動直後にサーバーが <c>{"name": "...", "labels": ["Person", ...]}</c> を1行出す。
/// 以後、<c>{"text": "..."}</c> を送ると <c>{"spans": [{"start": 0, "end": 4, "label": "Person", "score": 0.9}]}</c> が1行返る。
/// start・end は Python の文字位置（Unicode のコードポイント）で、こちらで UTF-16 の位置に直す。
/// 失敗したときは <c>{"error": "..."}</c> を返す。
/// </para>
/// サンプルのサーバー: tools/ginza_ner_server.py
/// </summary>
public sealed class ProcessNerEngine : INerEngine, IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly TextWriter _input;
    private readonly TextReader _output;
    private readonly IDisposable? _owner;
    private readonly Lock _gate = new();

    public ProcessNerEngine(TextWriter input, TextReader output, IDisposable? owner = null)
    {
        _input = input;
        _output = output;
        _owner = owner;
        var hello = JsonSerializer.Deserialize<Hello>(ReadLine(), Json)
                    ?? throw new InvalidDataException("NER サーバーの最初の応答が読めません。");
        Name = string.IsNullOrWhiteSpace(hello.Name) ? "外部 NER" : hello.Name;
        Labels = hello.Labels ?? [];
    }

    public string Name { get; }

    public IReadOnlyList<string> Labels { get; }

    /// <summary>コマンドを起動してつなぐ（例: python tools/ginza_ner_server.py）。</summary>
    public static ProcessNerEngine Start(string fileName, string arguments, string? workingDirectory = null)
    {
        var info = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PYTHONUTF8"] = "1";

        var process = Process.Start(info) ?? throw new InvalidOperationException($"NER サーバーを起動できませんでした: {fileName}");
        try
        {
            return new ProcessNerEngine(process.StandardInput, process.StandardOutput, new ProcessOwner(process));
        }
        catch
        {
            new ProcessOwner(process).Dispose();
            throw;
        }
    }

    public IReadOnlyList<NerSpan> Recognize(string text)
    {
        string line;
        lock (_gate)
        {
            _input.WriteLine(JsonSerializer.Serialize(new { text }));
            _input.Flush();
            line = ReadLine();
        }

        var response = JsonSerializer.Deserialize<Response>(line, Json)
                       ?? throw new InvalidDataException("NER サーバーの応答が読めません。");
        if (!string.IsNullOrEmpty(response.Error))
        {
            throw new InvalidOperationException($"NER サーバーのエラー: {response.Error}");
        }

        var index = CodePointIndex(text);
        var spans = new List<NerSpan>();
        foreach (var s in response.Spans ?? [])
        {
            if (s.Start < 0 || s.End <= s.Start || s.End >= index.Length || string.IsNullOrEmpty(s.Label))
            {
                continue;
            }

            var start = index[s.Start];
            spans.Add(new NerSpan(start, index[s.End] - start, s.Label, s.Score ?? 1.0));
        }

        return spans;
    }

    /// <summary>コードポイントの位置 → UTF-16 の位置（末尾の位置も入れる）。</summary>
    internal static int[] CodePointIndex(string text)
    {
        var list = new List<int>(text.Length + 1);
        for (var i = 0; i < text.Length; i++)
        {
            list.Add(i);
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
        }

        list.Add(text.Length);
        return [.. list];
    }

    private string ReadLine() =>
        _output.ReadLine() ?? throw new InvalidOperationException("NER サーバーが終了しました。");

    public void Dispose()
    {
        try
        {
            _input.Dispose();
        }
        catch (IOException)
        {
        }

        _owner?.Dispose();
    }

    private sealed record Hello(string? Name, string[]? Labels);

    private sealed record Response(SpanDto[]? Spans, string? Error);

    private sealed record SpanDto(int Start, int End, string Label, double? Score);

    private sealed class ProcessOwner(Process process) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                if (!process.WaitForExit(2000))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            process.Dispose();
        }
    }
}
