using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Catalog;

/// <summary>
/// 案件ごとの「機密の一覧」。抽出・検出・確認・置換・検証のすべての段階がこれを共有する。
/// </summary>
public sealed class SecretCatalog
{
    private readonly Dictionary<string, SecretEntry> _byKey;
    private readonly DummyGenerator _generator;

    internal SecretCatalog(List<SecretEntry> entries, MappingTable mapping, int minPropagateLength)
    {
        Entries = entries;
        Mapping = mapping;
        MinPropagateLength = minPropagateLength;
        _byKey = entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        _generator = new DummyGenerator(mapping, IsDummyTaken);
    }

    public IReadOnlyList<SecretEntry> Entries { get; }

    /// <summary>この一覧で使うマッピング（作業用の複製。書き出しを確定したときに保存する）。</summary>
    public MappingTable Mapping { get; }

    public int MinPropagateLength { get; }

    public IEnumerable<SecretEntry> Accepted => Entries.Where(e => e.Status == EntryStatus.Accepted);

    public SecretEntry? Find(string key) => _byKey.GetValueOrDefault(key);

    /// <summary>採用された値にダミーが無ければ割り当てる。</summary>
    public void EnsureDummies()
    {
        foreach (var entry in Accepted.Where(e => e.Dummy is null))
        {
            entry.Dummy = _generator.Generate(entry.Category, entry.Display);
        }
    }

    /// <summary>確認画面でダミーを直接書き換える。1対1が崩れる場合は理由を返して書き換えない。</summary>
    public bool TrySetDummy(SecretEntry entry, string dummy, out string? error)
    {
        dummy = dummy.Trim();
        if (dummy.Length == 0)
        {
            error = "ダミーを空にはできません。";
            return false;
        }

        if (_byKey.ContainsKey(TextNormalizer.ToKey(dummy)))
        {
            error = "ダミーが機密の値そのものと同じです。";
            return false;
        }

        if (Entries.Any(e => e != entry && e.Dummy == dummy) || Mapping.IsDummyUsedByOtherKey(dummy, entry.Key))
        {
            error = $"「{dummy}」は別の値のダミーとして使われています（1つのダミーには1つの値だけ）。";
            return false;
        }

        entry.Dummy = dummy;
        error = null;
        return true;
    }

    private bool IsDummyTaken(string dummy) =>
        _byKey.ContainsKey(TextNormalizer.ToKey(dummy)) ||
        Entries.Any(e => e.Dummy == dummy) ||
        Mapping.Entries.Values.Any(e => e.Dummy == dummy);

    /// <summary>テキスト片ごとの置換（採用された値の出現箇所）。</summary>
    public Dictionary<string, List<(Occurrence Occurrence, SecretEntry Entry)>> OccurrencesBySegment()
    {
        var map = new Dictionary<string, List<(Occurrence, SecretEntry)>>(StringComparer.Ordinal);
        foreach (var entry in Accepted)
        {
            foreach (var occ in entry.Occurrences)
            {
                if (!map.TryGetValue(occ.SegmentId, out var list))
                {
                    map[occ.SegmentId] = list = [];
                }

                list.Add((occ, entry));
            }
        }

        return map;
    }

    /// <summary>書き出しを確定したときに、採用した値をマッピングへ記録する（人が確認済み）。</summary>
    public void RecordAcceptedToMapping()
    {
        foreach (var entry in Accepted)
        {
            if (entry.Dummy is null)
            {
                continue;
            }

            Mapping.Entries[entry.Key] = new MappingEntry
            {
                Key = entry.Key,
                Original = entry.Display,
                Dummy = entry.Dummy,
                Category = entry.Category,
                Confirmed = true,
                UpdatedAt = DateTimeOffset.Now,
            };
        }
    }
}

/// <summary>
/// 検出器の結果をまとめて機密の一覧を作る統合部。重なりの解決はここ1か所だけで行う。
/// </summary>
public sealed class CatalogBuilder
{
    public required RuleSet Rules { get; init; }

    public IReadOnlyList<DictionaryTerm> Dictionary { get; init; } = [];

    public IReadOnlySet<string> Exclusions { get; init; } = new HashSet<string>();

    public MappingTable Mapping { get; init; } = new();

    /// <summary>NER など、追加の検出器。</summary>
    public IReadOnlyList<IDetector> ExtraDetectors { get; init; } = [];

    public IReadOnlyList<IDetector> CreateDetectors() =>
    [
        new RegexDetector(Rules.RegexRules),
        new ContextRuleDetector(Rules.ContextRules, Rules.HeaderWords),
        new DictionaryDetector(Dictionary),
        new EntropyDetector(),
        .. ExtraDetectors,
    ];

    public SecretCatalog Build(ScanResult scan, CancellationToken cancellationToken = default)
    {
        var segments = scan.AllSegments.ToList();
        var detectors = CreateDetectors();
        var mapping = Clone(Mapping);

        // 1. すべての検出器を全テキスト片に当てる
        var candidates = new List<Candidate>();
        foreach (var segment in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var detector in detectors)
            {
                candidates.AddRange(detector.Detect(segment).Where(c => c.Key.Length > 0 && !Rules.IsAllowed(c.Key)));
            }
        }

        // 2. 一度機密と判定された値は、文脈の無い場所（表のセルなど）でも同じ値として拾う。短い値は広げない
        var bestByKey = candidates
            .GroupBy(c => c.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(c => c.Priority).First(), StringComparer.Ordinal);

        foreach (var (key, best) in bestByKey)
        {
            if (TextNormalizer.CountTextElements(key) < Rules.MinPropagateLength)
            {
                continue;
            }

            foreach (var segment in segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var index in TextNormalizer.FindWithBoundary(segment.Normalized, key))
                {
                    candidates.Add(new Candidate(
                        segment.Id, index, key.Length, segment.Text.Substring(index, key.Length), key, best.Category,
                        DetectorIds.Propagation, best.RuleId, best.Priority, best.Confidence, $"「{best.Value}」と同じ値"));
                }
            }
        }

        // 3. 重なりの解決: 確認済みの判定 > 優先度 > 最長一致 > 位置
        //    ただし NER が同じ種類でより長い範囲を示したもの（「直人さん」に対する「高瀬 直人」など）は、
        //    辞書以外の部分一致より NER の範囲を使う
        var kept = new List<Candidate>();
        foreach (var group in candidates.GroupBy(c => c.SegmentId, StringComparer.Ordinal))
        {
            var ner = group.Where(c => c.DetectorId == DetectorIds.Ner).ToList();
            var ordered = group
                .Where(c => c.DetectorId is DetectorIds.Dictionary or DetectorIds.Ner || mapping.Find(c.Key)?.Confirmed == true ||
                            !ner.Any(n => n.Category == c.Category && n.Length > c.Length && n.Start <= c.Start && c.End <= n.End))
                .OrderByDescending(c => mapping.Find(c.Key)?.Confirmed == true)
                .ThenByDescending(c => c.Priority)
                .ThenByDescending(c => c.Length)
                .ThenBy(c => c.Start)
                .ThenBy(c => c.DetectorId == DetectorIds.Propagation);
            var chosen = new List<Candidate>();
            foreach (var c in ordered)
            {
                if (!chosen.Any(k => k.Overlaps(c)))
                {
                    chosen.Add(c);
                }
            }

            kept.AddRange(chosen);
        }

        // 4. 値ごとにまとめる（出現順に並べて、ダミーの連番も出現順になるようにする）
        var segmentOrder = segments.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        var segmentById = segments.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var dictionaryDummies = Dictionary
            .Where(t => !string.IsNullOrWhiteSpace(t.Dummy))
            .GroupBy(t => TextNormalizer.ToKey(t.Value), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Dummy!, StringComparer.Ordinal);

        var entries = new List<SecretEntry>();
        foreach (var group in kept
                     .OrderBy(c => segmentOrder[c.SegmentId]).ThenBy(c => c.Start)
                     .GroupBy(c => c.Key, StringComparer.Ordinal))
        {
            var key = group.Key;
            var best = group.Where(c => c.DetectorId != DetectorIds.Propagation).OrderByDescending(c => c.Priority).FirstOrDefault()
                       ?? group.First();
            var known = mapping.Find(key);
            var entry = new SecretEntry
            {
                Key = key,
                Category = known?.Category ?? best.Category,
                Display = best.Value.Trim(),
                Priority = group.Max(c => c.Priority),
                Confidence = group.Max(c => c.Confidence),
                Propagate = TextNormalizer.CountTextElements(key) >= Rules.MinPropagateLength,
                Status = Exclusions.Contains(key) ? EntryStatus.Excluded : EntryStatus.Accepted,
                Dummy = known?.Dummy ?? dictionaryDummies.GetValueOrDefault(key),
                IsNew = known is null,
            };

            foreach (var c in group)
            {
                var segment = segmentById[c.SegmentId];
                entry.Variants.Add(c.Value);
                entry.Detectors.Add(c.DetectorId);
                if (c.DetectorId != DetectorIds.Propagation && !entry.Reasons.Contains(c.Reason))
                {
                    entry.Reasons.Add(c.Reason);
                }

                entry.Occurrences.Add(new Occurrence(
                    c.SegmentId, segment.FilePath, segment.Location, segment.Kind, c.Start, c.Length, c.Value,
                    c.DetectorId, c.Reason, Snippet(segment.Text, c.Start, c.Length)));
            }

            entries.Add(entry);
        }

        var catalog = new SecretCatalog(entries, mapping, Rules.MinPropagateLength);
        catalog.EnsureDummies();
        return catalog;
    }

    private static string Snippet(string text, int start, int length)
    {
        const int Around = 20;
        var from = Math.Max(0, start - Around);
        var to = Math.Min(text.Length, start + length + Around);
        var s = text[from..to].Replace('\r', ' ').Replace('\n', ' ');
        return (from > 0 ? "…" : string.Empty) + s + (to < text.Length ? "…" : string.Empty);
    }

    private static MappingTable Clone(MappingTable source) => new()
    {
        Entries = source.Entries.ToDictionary(
            kv => kv.Key,
            kv => new MappingEntry
            {
                Key = kv.Value.Key,
                Original = kv.Value.Original,
                Dummy = kv.Value.Dummy,
                Category = kv.Value.Category,
                Confirmed = kv.Value.Confirmed,
                UpdatedAt = kv.Value.UpdatedAt,
            },
            StringComparer.Ordinal),
        Counters = new Dictionary<string, int>(source.Counters, StringComparer.OrdinalIgnoreCase),
    };
}
