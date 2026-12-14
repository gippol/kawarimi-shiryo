using System.Text;
using System.Text.RegularExpressions;
using KawarimiShiryo.Core.Detection;

namespace KawarimiShiryo.Core.Catalog;

/// <summary>
/// 元の値の形式を保つダミーを作る（LLM が文脈を理解しやすくなる）。種類ごとに連番を振り、
/// 1つのダミーには1つの元の値だけを対応させる。
/// </summary>
public sealed partial class DummyGenerator(MappingTable mapping, Func<string, bool> isTaken)
{
    public string Generate(string category, string original)
    {
        for (var attempt = 0; attempt < 10_000; attempt++)
        {
            var n = mapping.NextCounter(category);
            var dummy = Format(category, original, n);
            if (!isTaken(dummy))
            {
                return dummy;
            }
        }

        throw new InvalidOperationException($"「{SecretCategory.DisplayName(category)}」のダミーを作れませんでした。");
    }

    public static string Format(string category, string original, int n) => category switch
    {
        SecretCategory.Person => $"Person_{n:000}",
        SecretCategory.Company => $"Company_{n:000}",
        SecretCategory.Product => $"Product_{n:000}",
        SecretCategory.Place => $"Place_{n:000}",
        SecretCategory.Term => $"Term_{n:000}",
        SecretCategory.Project => $"PRJ-DUMMY-{n:000}",
        SecretCategory.Phone => DigitTemplate(original, n, keepFirstGroup: true) ?? $"000-0000-{n:0000}",
        SecretCategory.Postal => DigitTemplate(original, n, keepFirstGroup: false) ?? $"000-{n:0000}",
        SecretCategory.Card => DigitTemplate(original, n, keepFirstGroup: false) ?? $"0000-0000-0000-{n:0000}",
        SecretCategory.MyNumber => DigitTemplate(original, n, keepFirstGroup: false) ?? $"0000 0000 {n:0000}",
        SecretCategory.Email => $"user{n:000}@example.com",
        SecretCategory.Address => $"ダミー県ダミー市ダミー町{n}",
        SecretCategory.Ipv4 => TestNetAddress(n),
        SecretCategory.Ipv6 => $"2001:db8::{n:x}",
        SecretCategory.Mac => MacAddress(original, n),
        SecretCategory.Url => $"{(original.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "http" : "https")}://example.com/dummy{n:000}",
        SecretCategory.Host => $"host{n:000}.example.com",
        SecretCategory.UserPath => UserPath(original, n),
        SecretCategory.DomainAccount => $"DOMAIN\\user{n:000}",
        SecretCategory.Account => $"account{n:000}",
        SecretCategory.Password => $"DummyPass{n:000}",
        SecretCategory.Secret => SecretToken(original, n),
        SecretCategory.PrivateKey => $"-----BEGIN PRIVATE KEY-----\nDUMMY_PRIVATE_KEY_{n:000}\n-----END PRIVATE KEY-----",
        SecretCategory.Serial => $"SERIAL-{n:0000}",
        SecretCategory.Model => $"MODEL-{n:000}",
        SecretCategory.Ssid => $"SSID-DUMMY-{n:000}",
        _ => $"Secret_{n:000}",
    };

    /// <summary>ファイル名・フォルダ名に使えない文字（\ : など）を含まない形。</summary>
    public static string PathSafe(string dummy)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(dummy.Length);
        foreach (var c in dummy)
        {
            sb.Append(invalid.Contains(c) || c is '\r' or '\n' ? '_' : c);
        }

        return sb.ToString();
    }

    private static readonly HashSet<string> ReservedNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 置き換えた後のフォルダ名・ファイル名（拡張子を除く）を、Windows で安全に使える形にする。
    /// 「.」「..」（上のフォルダを指す）、予約名（CON・NUL など）、末尾の点・空白を避ける。
    /// </summary>
    public static string SafePathSegment(string name)
    {
        var safe = PathSafe(name);
        if (safe.Length == 0 || safe.All(c => c == '.'))
        {
            return "_";
        }

        var trimmed = safe.TrimEnd('.', ' ');
        if (trimmed.Length < safe.Length)
        {
            safe = trimmed + new string('_', safe.Length - trimmed.Length);
        }

        var stem = safe.Split('.')[0];
        return ReservedNames.Contains(stem.TrimEnd(' ')) ? "_" + safe : safe;
    }

    /// <summary>
    /// 区切り（ハイフン・括弧・空白）の位置を保ち、数字だけを 0 と連番に置き換える。
    /// 電話番号は先頭の数字のまとまり（市外局番）を残す。例: 03-5555-0181 → 03-0000-0001
    /// </summary>
    private static string? DigitTemplate(string original, int n, bool keepFirstGroup)
    {
        var chars = original.ToCharArray();
        var digitPositions = new List<int>();
        var keepUntil = -1;
        if (keepFirstGroup)
        {
            var first = Array.FindIndex(chars, char.IsAsciiDigit);
            if (first >= 0)
            {
                var end = first;
                while (end < chars.Length && char.IsAsciiDigit(chars[end])) end++;
                // 区切りの無い番号（09012345678）は先頭3桁だけ残す
                keepUntil = end - first > 5 ? first + 3 : end;
            }
        }

        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsAsciiDigit(chars[i]) && i >= keepUntil)
            {
                digitPositions.Add(i);
                chars[i] = '0';
            }
        }

        var counter = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (digitPositions.Count < counter.Length + 1)
        {
            return null;
        }

        for (var i = 0; i < counter.Length; i++)
        {
            chars[digitPositions[digitPositions.Count - counter.Length + i]] = counter[i];
        }

        return new string(chars);
    }

    /// <summary>
    /// 文書用に予約されたアドレス（RFC 5737）を順に使う。使い切ったら（762 件を超えたら）
    /// 試験用に予約された 198.18.0.0/15（RFC 2544）を使う。
    /// </summary>
    internal static string TestNetAddress(int n)
    {
        string[] blocks = ["192.0.2", "198.51.100", "203.0.113"];
        var block = (n - 1) / 254;
        if (block < blocks.Length)
        {
            return $"{blocks[block]}.{(n - 1) % 254 + 1}";
        }

        var rest = n - 1 - blocks.Length * 254;
        var third = rest / 254;
        return $"198.{18 + third / 256}.{third % 256}.{rest % 254 + 1}";
    }

    private static string MacAddress(string original, int n)
    {
        var sep = original.Contains('-') ? "-" : ":";
        return n <= 255
            ? string.Join(sep, "00", "00", "5E", "00", "53", n.ToString("X2"))
            : string.Join(sep, "00", "00", "5E", "EF", ((n >> 8) & 0xFF).ToString("X2"), (n & 0xFF).ToString("X2"));
    }

    private static string UserPath(string original, int n)
    {
        var idx = original.IndexOf("Users", StringComparison.OrdinalIgnoreCase);
        var prefix = idx >= 0 && idx + 6 <= original.Length ? original[..(idx + 6)] : "C:\\Users\\";
        return $"{prefix}user{n:000}";
    }

    /// <summary>tok_demo_… や ghp_… のような接頭辞は残す（種類が分かるように）。</summary>
    private static string SecretToken(string original, int n)
    {
        var m = TokenPrefix().Match(original);
        return m.Success ? $"{m.Value}DUMMY{n:000}" : $"DUMMY_SECRET_{n:000}";
    }

    [GeneratedRegex(@"^(?:[A-Za-z]{2,4}_(?:[A-Za-z]{2,8}_)?|[A-Za-z]{2,4}-(?:[a-z]{2,6}-)?)")]
    private static partial Regex TokenPrefix();
}

/// <summary>復元時に「元に戻せなかったダミー」を見つけるための、ダミーの形（LLM が少し崩した形も含む）。</summary>
public static partial class DummyPatterns
{
    [GeneratedRegex(
        @"(?:Person|Company|Product|Place|Term|Secret)[ _-]?\d{1,5}" +
        @"|PRJ[ _-]?DUMMY[ _-]?\d{1,5}" +
        @"|user\d{1,5}@example\.com" +
        @"|DOMAIN[\\_]user\d{1,5}" +
        @"|Users[\\/]user\d{1,5}" +
        @"|DummyPass\d{1,5}" +
        @"|account\d{1,5}" +
        @"|DUMMY(?:_[A-Z]+)*_?\d{1,5}" +
        @"|(?:SERIAL|MODEL)[ _-]?\d{1,5}" +
        @"|SSID[ _-]?DUMMY[ _-]?\d{1,5}" +
        @"|ダミー県ダミー市ダミー町\d{1,5}" +
        @"|host\d{1,5}\.example\.com" +
        @"|example\.com/dummy\d{1,5}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex Any();
}
