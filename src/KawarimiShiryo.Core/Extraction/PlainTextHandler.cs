using System.Text;
using System.Text.RegularExpressions;

namespace KawarimiShiryo.Core.Extraction;

/// <summary>
/// テキストファイル。1行を1つのテキスト片にする。文字コード（UTF-8 / BOM 付き / CP932）は保つ。
/// PEM 形式の秘密鍵（BEGIN … END）だけは、ブロック全体を1つのテキスト片にする（行ごとだと最後の短い行などが残るため）。
/// </summary>
public partial class PlainTextHandler : DocumentHandler
{
    /// <summary>1つの鍵のブロックとして扱う最大の行数。</summary>
    private const int MaxPemLines = 200;

    public override string FormatName => "テキスト";

    public override IReadOnlyCollection<string> Extensions { get; } =
    [
        ".txt", ".md", ".log", ".json", ".xml", ".yaml", ".yml", ".ini", ".cfg", ".conf", ".config",
        ".toml", ".properties", ".env", ".sql", ".html", ".htm", ".ps1", ".bat", ".cmd", ".sh",
        ".cs", ".py", ".js", ".ts", ".java", ".go", ".rb", ".php", ".c", ".cpp", ".h",
    ];

    protected override byte[]? Walk(byte[] content, bool write, Action<TextUnit> visit)
    {
        var decoded = TextDecoder.Decode(content);
        var lines = SplitLines(decoded.Text);
        WalkLines(lines, visit);
        return write ? decoded.Encode(string.Concat(lines.Select(l => l.Text + l.Ending))) : null;
    }

    protected virtual void WalkLines(List<Line> lines, Action<TextUnit> visit)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (PemBegin().IsMatch(lines[i].Text) && FindPemEnd(lines, i) is { } end)
            {
                var block = lines.GetRange(i, end - i + 1);
                visit(new TextUnit
                {
                    Location = $"{i + 1}〜{end + 1}行目",
                    Kind = PartKind.Body,
                    Slots = block.Select(l => new TextSlot(() => l.Text, v => l.Text = v)).ToList(),
                });
                i = end;
                continue;
            }

            var line = lines[i];
            visit(new TextUnit
            {
                Location = $"{i + 1}行目",
                Kind = PartKind.Body,
                Slots = [new TextSlot(() => line.Text, v => line.Text = v)],
            });
        }
    }

    private static int? FindPemEnd(List<Line> lines, int begin)
    {
        for (var j = begin; j < lines.Count && j < begin + MaxPemLines; j++)
        {
            if (PemEnd().IsMatch(lines[j].Text))
            {
                return j;
            }
        }

        return null;
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY( BLOCK)?-----")]
    private static partial Regex PemBegin();

    [GeneratedRegex(@"-----END [A-Z0-9 ]*PRIVATE KEY( BLOCK)?-----")]
    private static partial Regex PemEnd();

    protected static List<Line> SplitLines(string text)
    {
        var lines = new List<Line>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n'))
            {
                continue;
            }

            var endingLength = text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
            lines.Add(new Line { Text = text[start..i], Ending = text.Substring(i, endingLength) });
            i += endingLength - 1;
            start = i + 1;
        }

        if (start < text.Length || lines.Count == 0)
        {
            lines.Add(new Line { Text = text[start..], Ending = string.Empty });
        }

        return lines;
    }

    protected sealed class Line
    {
        public required string Text { get; set; }

        public required string Ending { get; init; }
    }
}

/// <summary>CSV / TSV。セルごとのテキスト片にして、1行目を列見出しとして文脈に付ける。</summary>
public sealed class DelimitedTextHandler : PlainTextHandler
{
    public override string FormatName => "CSV";

    public override IReadOnlyCollection<string> Extensions { get; } = [".csv", ".tsv"];

    protected override void WalkLines(List<Line> lines, Action<TextUnit> visit)
    {
        if (lines.Count == 0)
        {
            return;
        }

        var delimiter = lines[0].Text.Contains('\t') && !lines[0].Text.Contains(',') ? '\t' : ',';
        var rows = lines.Select(l => SplitFields(l.Text, delimiter)).ToList();
        var header = rows[0].Select(f => Unquote(f.Text)).ToList();
        var delimiterText = delimiter.ToString();

        for (var r = 0; r < rows.Count; r++)
        {
            var fields = rows[r];
            var line = lines[r];
            for (var c = 0; c < fields.Count; c++)
            {
                var field = fields[c];
                var wasQuoted = IsQuoted(field.Text);
                var rowsForContext = new List<IReadOnlyList<string>> { header, fields.Select(f => Unquote(f.Text)).ToList() };
                var context = OfficeCommon.TableContext(rowsForContext, r == 0 ? 0 : 1, c, heading: null);
                visit(new TextUnit
                {
                    Location = $"{r + 1}行{c + 1}列",
                    Kind = PartKind.Table,
                    Context = context,
                    Slots =
                    [
                        new TextSlot(
                            () => field.Text,
                            v =>
                            {
                                // 置き換えた値に区切り文字・引用符・改行が入るなら、引用符で囲んで CSV を壊さない
                                field.Text = !wasQuoted && NeedsQuotes(v, delimiterText) ? Quote(v) : v;
                                line.Text = string.Join(delimiter, fields.Select(f => f.Text));
                            }),
                    ],
                });
            }
        }
    }

    private static List<Field> SplitFields(string line, char delimiter)
    {
        var fields = new List<Field>();
        var sb = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in line)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }

            if (ch == delimiter && !inQuotes)
            {
                fields.Add(new Field { Text = sb.ToString() });
                sb.Clear();
                continue;
            }

            sb.Append(ch);
        }

        fields.Add(new Field { Text = sb.ToString() });
        return fields;
    }

    private static bool IsQuoted(string field)
    {
        var t = field.Trim();
        return t.Length >= 2 && t[0] == '"' && t[^1] == '"';
    }

    private static bool NeedsQuotes(string value, string delimiter) =>
        value.Contains(delimiter, StringComparison.Ordinal) || value.Contains('"') || value.Contains('\n') || value.Contains('\r');

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static string Unquote(string field)
    {
        var t = field.Trim();
        return t.Length >= 2 && t[0] == '"' && t[^1] == '"' ? t[1..^1].Replace("\"\"", "\"") : t;
    }

    private sealed class Field
    {
        public required string Text { get; set; }
    }
}

/// <summary>UTF-8（BOM の有無）と CP932 を判定して読み、同じ文字コードで書き戻す。</summary>
public sealed class TextDecoder
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Encoding Cp932;

    static TextDecoder()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp932 = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private TextDecoder(string text, Encoding encoding, bool bom, string name)
    {
        Text = text;
        Encoding = encoding;
        HasBom = bom;
        Name = name;
    }

    public string Text { get; }

    public Encoding Encoding { get; }

    public bool HasBom { get; }

    public string Name { get; }

    public static TextDecoder Decode(byte[] bytes)
    {
        if (bytes.AsSpan().IndexOf((byte)0) >= 0)
        {
            throw new InvalidDataException("バイナリファイルです（NUL バイトを含む）。");
        }

        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        try
        {
            return new TextDecoder(StrictUtf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), StrictUtf8, bom, bom ? "UTF-8 (BOM)" : "UTF-8");
        }
        catch (DecoderFallbackException)
        {
        }

        try
        {
            return new TextDecoder(Cp932.GetString(bytes), Cp932, false, "Shift_JIS (CP932)");
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("UTF-8 と Shift_JIS のどちらとしても読めません。", ex);
        }
    }

    public byte[] Encode(string text)
    {
        var body = Encoding.GetBytes(text);
        if (!HasBom)
        {
            return body;
        }

        var result = new byte[body.Length + 3];
        result[0] = 0xEF;
        result[1] = 0xBB;
        result[2] = 0xBF;
        body.CopyTo(result, 3);
        return result;
    }
}
