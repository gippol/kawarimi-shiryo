using System.IO.Compression;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Export;

/// <summary>
/// 検証ゲート。置換後の出力をディスクから読み直し、次の3点を確認する。
/// 1. 機密の一覧の値が残っていないか
/// 2. 検出器を当て直して、新たに当たるものがないか（ダミーと除外済みの値は除く）
/// 3. Office ファイルは、テキストとして抽出していない XML（グラフ・図形など）にも一覧の値が残っていないか
/// </summary>
public sealed class Verifier(FileScanner scanner, IReadOnlyList<IDetector> detectors, RuleSet rules)
{
    /// <summary>照合の対象にしない内部データ（customXml のプロパティ GUID など。実験で誤検知の原因になった）。</summary>
    private static readonly string[] InternalEntryPrefixes = ["customXml/", "[Content_Types].xml"];

    public IReadOnlyList<VerificationFinding> Verify(ExportSession session, SecretCatalog catalog, CancellationToken cancellationToken = default)
    {
        var findings = new List<VerificationFinding>();
        var accepted = catalog.Accepted.Where(e => e.Dummy is not null).ToList();
        var propagating = accepted.Where(e => e.Propagate).ToList();
        var dummies = accepted.Select(e => e.Dummy!)
            .Concat(accepted.Select(e => DummyGenerator.PathSafe(e.Dummy!)))
            .Concat(catalog.Mapping.Entries.Values.Select(e => e.Dummy))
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
                        if (Overlaps(dummySpans, c.Start, c.Length) || dummyKeys.Contains(c.Key) || rules.IsAllowed(c.Key) ||
                            catalog.Find(c.Key) is not null || IsForcedMaskValue(c.Key) || !reported.Add(c.Key + "\0" + segment.Id))
                        {
                            continue;
                        }

                        findings.Add(Finding(FindingKind.NewDetection, file, segment.Location, c.Value, c.Category, c.Reason));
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

    private static IEnumerable<VerificationFinding> ScanRawXml(ExportedFile file, byte[] bytes, List<SecretEntry> entries, HashSet<string> reported)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        var results = new List<VerificationFinding>();
        foreach (var zipEntry in zip.Entries)
        {
            var name = zipEntry.FullName;
            if (!(name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) ||
                InternalEntryPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string xml;
            using (var reader = new StreamReader(zipEntry.Open()))
            {
                xml = reader.ReadToEnd();
            }

            foreach (var entry in entries)
            {
                if (reported.Contains(entry.Key))
                {
                    continue;
                }

                var hit = entry.Variants.Append(entry.Key)
                    .Select(v => v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"))
                    .FirstOrDefault(v => TextNormalizer.FindWithBoundary(xml, v).Any());
                if (hit is null)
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
