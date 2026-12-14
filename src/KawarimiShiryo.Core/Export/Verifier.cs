using System.IO.Compression;
using System.Text;
using System.Xml;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Export;

/// <summary>
/// 検証ゲート。置換後の出力をディスクから読み直し、次の3点を確認する。
/// 1. 機密の一覧の値が残っていないか
/// 2. 検出器を当て直して、新たに当たるものがないか（ダミーと除外済みの値は除く）。
///    一覧で採用した値が当たったら、置き換え漏れとして扱う（見つかった場所だけを置き換える短い値も、ここで止まる）
/// 3. Office ファイルは、テキストとして抽出していない XML（グラフ・図形など）にも一覧の値が残っていないか
/// </summary>
public sealed class Verifier(FileScanner scanner, IReadOnlyList<IDetector> detectors, RuleSet rules)
{
    /// <summary>生の XML の照合で読む1エントリの上限（展開後）。</summary>
    public const long MaxXmlEntryBytes = 256L * 1024 * 1024;

    public IReadOnlyList<VerificationFinding> Verify(ExportSession session, SecretCatalog catalog, CancellationToken cancellationToken = default)
    {
        var findings = new List<VerificationFinding>();
        var accepted = catalog.Accepted.Where(e => e.Dummy is not null).ToList();
        var propagating = accepted.Where(e => e.Propagate).ToList();
        var dummies = accepted.Select(e => e.Dummy!)
            .Concat(accepted.Select(e => DummyGenerator.PathSafe(e.Dummy!)))
            .Concat(catalog.Mapping.Entries.Values.Select(e => e.Dummy))
            // 改行を含むダミー（秘密鍵）は、行をつなげたテキスト片では改行の無い形で現れる
            .SelectMany(d => new[] { d, d.Replace("\r", string.Empty).Replace("\n", string.Empty) })
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(d => d.Length)
            .ToList();
        var dummyKeys = dummies.Select(TextNormalizer.ToKey).ToHashSet(StringComparer.Ordinal);

        foreach (var file in session.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = Path.Combine(session.TempDirectory, file.OutputPath);
            var handler = scanner.FindHandler(full);
            if (handler is null)
            {
                continue;
            }

            var bytes = File.ReadAllBytes(full);
            var segments = handler.Extract(file.OutputPath, bytes).Concat(FileScanner.BuildPathSegments(file.OutputPath)).ToList();
            var reported = new HashSet<string>(StringComparer.Ordinal);

            foreach (var segment in segments)
            {
                var dummySpans = DummySpans(segment.Text, dummies);

                // 1. 一覧の値が残っていないか
                foreach (var entry in propagating)
                {
                    foreach (var index in TextNormalizer.FindWithBoundary(segment.Normalized, entry.Key))
                    {
                        if (Overlaps(dummySpans, index, entry.Key.Length))
                        {
                            continue;
                        }

                        reported.Add(entry.Key);
                        findings.Add(Finding(FindingKind.Remaining, file, segment.Location, segment.Text.Substring(index, entry.Key.Length), entry.Category, "置換したはずの値が残っています"));
                    }
                }

                // 2. 検出器の当て直し
                foreach (var detector in detectors)
                {
                    foreach (var c in detector.Detect(segment))
                    {
                        var entry = catalog.Find(c.Key);
                        if (Overlaps(dummySpans, c.Start, c.Length) || dummyKeys.Contains(c.Key) || rules.IsAllowed(c.Key) ||
                            entry is { Status: EntryStatus.Excluded } || IsForcedMaskValue(c.Key) || !reported.Add(c.Key + "\0" + segment.Id))
                        {
                            continue;
                        }

                        findings.Add(entry is null
                            ? Finding(FindingKind.NewDetection, file, segment.Location, c.Value, c.Category, c.Reason)
                            : Finding(FindingKind.Remaining, file, segment.Location, c.Value, entry.Category, "置換したはずの値が残っています（見つかった場所だけを置き換える短い値など）"));
                    }
                }
            }

            // 3. Office の生の XML
            if (handler.IsPackage)
            {
                findings.AddRange(ScanRawXml(file, bytes, propagating, reported));
            }
        }

        return findings;
    }

    /// <summary>
    /// 照合しない内部データ。customXml のうち、GUID だけが入るプロパティ（itemProps）と関係の定義だけを除く
    /// （customXml/item*.xml には差し込みのコンテンツコントロールや参考文献の値が平文で入る）。
    /// </summary>
    internal static bool IsInternalEntry(string name) =>
        name.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase) ||
        (name.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase) &&
         (Path.GetFileName(name).StartsWith("itemProps", StringComparison.OrdinalIgnoreCase) ||
          name.Contains("/_rels/", StringComparison.OrdinalIgnoreCase)));

    private static IEnumerable<VerificationFinding> ScanRawXml(ExportedFile file, byte[] bytes, List<SecretEntry> entries, HashSet<string> reported)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        var results = new List<VerificationFinding>();
        foreach (var zipEntry in zip.Entries)
        {
            var name = zipEntry.FullName;
            if (!(name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) ||
                IsInternalEntry(name))
            {
                continue;
            }

            string[] texts;
            try
            {
                using var stream = new CappedReadStream(zipEntry.Open(), MaxXmlEntryBytes);
                texts = XmlTexts(stream);
            }
            catch (Exception ex) when (ex is XmlException or InvalidDataException or IOException)
            {
                // 読めない XML は中を確かめられないので、確認なしでは通さない
                results.Add(Finding(FindingKind.RawRemaining, file, name, name, SecretCategory.Other,
                    $"XML を読めないため、値が残っていないか確かめられません（{ErrorText.Describe(ex)}）"));
                continue;
            }

            foreach (var entry in entries)
            {
                if (reported.Contains(entry.Key) || !texts.Any(t => TextNormalizer.FindWithBoundary(t, entry.Key).Any()))
                {
                    continue;
                }

                reported.Add(entry.Key);
                results.Add(Finding(FindingKind.RawRemaining, file, name, entry.Display, entry.Category,
                    "テキストとして扱っていない部分（グラフ・図形・新しい形式のコメントなど）に残っています"));
            }
        }

        return results;
    }

    /// <summary>
    /// XML の文字を、照合できる形（正規化済み）にして返す。
    /// 1つ目はすべてのテキストノードをつなげたもの（タグで分かれた「株」「式会社」もつながる。文字参照は戻る）。
    /// 2つ目は属性の値（作成者名・リンク先など）を改行で区切ってつなげたもの。% エンコードは戻した形も加える。
    /// </summary>
    internal static string[] XmlTexts(Stream stream)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = false,
            IgnoreProcessingInstructions = true,
        };
        var text = new StringBuilder();
        var attributes = new StringBuilder();
        using (var reader = XmlReader.Create(stream, settings))
        {
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        while (reader.MoveToNextAttribute())
                        {
                            AppendAttribute(attributes, reader.Value);
                        }

                        break;
                    // 要素の間の書式用の空白（Whitespace）は入れない（タグで分かれた文字をつなげるため）
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Comment:
                        text.Append(reader.Value);
                        break;
                }
            }
        }

        return [TextNormalizer.Normalize(text.ToString()), TextNormalizer.Normalize(attributes.ToString())];
    }

    private static void AppendAttribute(StringBuilder sb, string value)
    {
        sb.Append(value).Append('\n');
        if (!value.Contains('%'))
        {
            return;
        }

        try
        {
            sb.Append(Uri.UnescapeDataString(value)).Append('\n');
        }
        catch (UriFormatException)
        {
        }
    }

    private static bool IsForcedMaskValue(string key) => key is OfficeCommon.AnonymousName or "AN" or "Company";

    private static List<(int Start, int End)> DummySpans(string text, List<string> dummies)
    {
        var spans = new List<(int, int)>();
        foreach (var d in dummies)
        {
            var i = 0;
            while ((i = text.IndexOf(d, i, StringComparison.Ordinal)) >= 0)
            {
                spans.Add((i, i + d.Length));
                i += d.Length;
            }
        }

        return spans;
    }

    private static bool Overlaps(List<(int Start, int End)> spans, int start, int length) =>
        spans.Any(s => start < s.End && s.Start < start + length);

    private static VerificationFinding Finding(FindingKind kind, ExportedFile file, string location, string value, string category, string detail) =>
        new()
        {
            Kind = kind,
            OutputPath = file.OutputPath,
            SourcePath = file.SourcePath,
            Location = location,
            Value = value,
            Category = category,
            Detail = detail,
        };
}

/// <summary>読める量に上限を付けたストリーム（ZIP の展開で上限を超えたら止める）。</summary>
internal sealed class CappedReadStream(Stream inner, long limit) : Stream
{
    private long _read;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, count);
        _read += n;
        if (_read > limit)
        {
            throw new InvalidDataException($"展開すると {limit / 1024 / 1024} MB を超えます。");
        }

        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
