namespace KawarimiShiryo.Core.Catalog;

public sealed class MappingEntry
{
    public required string Key { get; set; }

    public required string Original { get; set; }

    public required string Dummy { get; set; }

    public required string Category { get; set; }

    /// <summary>人が確認画面で採用した値か（重なりの解決で最優先にする）。</summary>
    public bool Confirmed { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>
/// 案件単位のマッピング（元の値 ⇔ ダミー）。日をまたいでも同じ値に同じダミーを割り当てるために保存する。
/// これ自体が機密の一覧なので、保存時は暗号化する（<see cref="Projects.MappingStore"/>）。
/// </summary>
public sealed class MappingTable
{
    public Dictionary<string, MappingEntry> Entries { get; set; } = new(StringComparer.Ordinal);

    /// <summary>種類ごとの次の連番。</summary>
    public Dictionary<string, int> Counters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public MappingEntry? Find(string key) => Entries.GetValueOrDefault(key);

    public bool IsDummyUsedByOtherKey(string dummy, string key) =>
        Entries.Values.Any(e => e.Key != key && string.Equals(e.Dummy, dummy, StringComparison.Ordinal));

    public int NextCounter(string category)
    {
        var n = Counters.GetValueOrDefault(category) + 1;
        Counters[category] = n;
        return n;
    }
}
