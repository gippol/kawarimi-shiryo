using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.Core.Tests;

public class TextNormalizerTests
{
    [Fact]
    public void 全角英数字は半角にし全角コロンは残す()
    {
        Assert.Equal("ABC 03-5555：x", TextNormalizer.Normalize("ＡＢＣ　０３－５５５５：ｘ"));
    }

    [Fact]
    public void 正規化しても長さは変わらない()
    {
        const string text = "０３－５５５５　テスト：（株）ＡＢＣ";
        Assert.Equal(text.Length, TextNormalizer.Normalize(text).Length);
    }

    [Fact]
    public void 英数字で始まる値は別の語の一部には当たらない()
    {
        Assert.Empty(TextNormalizer.FindWithBoundary("12345", "1234"));
        Assert.Single(TextNormalizer.FindWithBoundary("番号1234です", "1234"));
    }
}

public class DetectorTests
{
    [Fact]
    public void 文脈ルールは表の列見出しから値を拾う()
    {
        var detector = new ContextRuleDetector(TestSupport.DefaultRules.ContextRules);
        var segment = TestSupport.Segment("corp-wifi-5G", kind: PartKind.Table, context: new SegmentContext(ColumnHeader: "SSID"));
        var c = Assert.Single(detector.Detect(segment));
        Assert.Equal(SecretCategory.Ssid, c.Category);
        Assert.Equal("corp-wifi-5G", c.Value);
    }

    [Fact]
    public void 文脈ルールは左隣のラベルから値を拾う()
    {
        var detector = new ContextRuleDetector(TestSupport.DefaultRules.ContextRules);
        var segment = TestSupport.Segment(@"aot\m-saegusa", kind: PartKind.Table, context: new SegmentContext(LeftLabel: "Windowsアカウント", RowLabel: "Windowsアカウント"));
        var c = Assert.Single(detector.Detect(segment));
        Assert.Equal(SecretCategory.DomainAccount, c.Category);
    }

    [Fact]
    public void 文脈の無いセルは文脈ルールでは拾わない()
    {
        var detector = new ContextRuleDetector(TestSupport.DefaultRules.ContextRules);
        Assert.Empty(detector.Detect(TestSupport.Segment("corp-wifi-5G", kind: PartKind.Table)));
    }

    [Theory]
    [InlineData("株式会社オリオン電機", "(株)オリオン電機")]
    [InlineData("株式会社オリオン電機", "㈱オリオン電機")]
    [InlineData("山田太郎", "山田　太郎")]
    [InlineData("Orion Systems", "ＯＲＩＯＮ　ＳＹＳＴＥＭＳ")]
    public void 辞書は表記ゆれを吸収する(string term, string text)
    {
        var detector = new DictionaryDetector([new DictionaryTerm(term, SecretCategory.Company)]);
        var c = Assert.Single(detector.Detect(TestSupport.Segment($"宛先：{text} 御中")));
        Assert.Equal(TextNormalizer.ToKey(term), c.Key);
        Assert.Equal(text, c.Value);
    }

    [Fact]
    public void 辞書の英字の語は別の語の一部には当たらない()
    {
        var detector = new DictionaryDetector([new DictionaryTerm("Orion", SecretCategory.Product)]);
        Assert.Empty(detector.Detect(TestSupport.Segment("Orionet の説明")));
    }

    [Theory]
    [InlineData("tok_demo_8f2aKx91LmQz7Pq3")]
    [InlineData("wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY")]
    [InlineData("x-api-key: 9f8e7d6c5b4a39281706f5e4d3c2b1a0")]
    public void エントロピー判定は未知の形式のトークンを拾う(string text)
    {
        Assert.NotEmpty(new EntropyDetector().Detect(TestSupport.Segment(text)));
    }

    [Theory]
    [InlineData("KawarimiShiryo_Core_Tests_2024")]
    [InlineData("https://example.com/docs/getting-started")]
    [InlineData("internationalization-and-localization")]
    public void エントロピー判定は識別子や普通の語を拾わない(string text)
    {
        Assert.Empty(new EntropyDetector().Detect(TestSupport.Segment(text)));
    }
}

public class CatalogTests
{
    private static ScanResult Scan(params (string Id, string Text, SegmentContext? Context)[] segments) => new()
    {
        InputRoot = "x",
        Skipped = [],
        Files =
        [
            new ScannedFile
            {
                RelativePath = "a.xlsx",
                FullPath = "a.xlsx",
                Handler = new ExcelHandler(),
                Sha256 = string.Empty,
                Segments = segments.Select(s => new TextSegment(s.Id, "a.xlsx", s.Id, PartKind.Table, s.Context ?? SegmentContext.Empty, s.Text, TextNormalizer.Normalize(s.Text))).ToList(),
                PathSegments = [],
            },
        ],
    };

    [Fact]
    public void 郵便記号で分かった値は表のセルにも広げる()
    {
        var catalog = TestSupport.BuildCatalog(Scan(("a#0", "〒650-0000 兵庫県神戸市中央区港島1-2-3", null), ("a#1", "650-0000", null)));
        var entry = Assert.Single(catalog.Entries, e => e.Key == "650-0000");
        Assert.Equal(2, entry.Occurrences.Count);
        Assert.Contains(entry.Occurrences, o => o.SegmentId == "a#1" && o.DetectorId == DetectorIds.Propagation);
        Assert.Equal("000-0001", entry.Dummy);
    }

    [Fact]
    public void 短い値はほかの場所に広げない()
    {
        var catalog = TestSupport.BuildCatalog(Scan(("a#0", "田中", new SegmentContext(ColumnHeader: "担当者")), ("a#1", "田中央駅で集合", null)));
        var entry = Assert.Single(catalog.Entries, e => e.Key == "田中");
        Assert.Single(entry.Occurrences);
        Assert.False(entry.Propagate);
    }

    [Fact]
    public void 重なりは優先度の高い検出器が勝つ()
    {
        var dict = new[] { new DictionaryTerm("オリオン電機", SecretCategory.Company, "Company_A") };
        var catalog = TestSupport.BuildCatalog(Scan(("a#0", "株式会社オリオン電機の件", null)), dict);
        // 正規表現（会社名・優先度 40）より辞書（100）が勝ち、「株式会社」は残る
        var entry = Assert.Single(catalog.Entries);
        Assert.Equal("Company_A", entry.Dummy);
        Assert.Equal("オリオン電機", entry.Display);
    }

    [Fact]
    public void 除外リストの値は除外として一覧に出る()
    {
        var catalog = TestSupport.BuildCatalog(Scan(("a#0", "TEL 03-5555-0181", null)), exclusions: new HashSet<string> { "03-5555-0181" });
        Assert.Equal(EntryStatus.Excluded, Assert.Single(catalog.Entries).Status);
    }

    [Fact]
    public void 前回のマッピングがあれば同じダミーを使う()
    {
        var mapping = new MappingTable();
        mapping.Entries["03-5555-0181"] = new MappingEntry { Key = "03-5555-0181", Original = "03-5555-0181", Dummy = "03-0000-0042", Category = SecretCategory.Phone, Confirmed = true };
        var catalog = TestSupport.BuildCatalog(Scan(("a#0", "TEL 03-5555-0181", null)), mapping: mapping);
        var entry = Assert.Single(catalog.Entries);
        Assert.Equal("03-0000-0042", entry.Dummy);
        Assert.False(entry.IsNew);
    }

    [Fact]
    public void 全角で書かれた値も同じキーにまとまる()
    {
        var catalog = TestSupport.BuildCatalog(Scan(("a#0", "TEL 03-5555-0181", null), ("a#1", "電話：０３－５５５５－０１８１", null)));
        var entry = Assert.Single(catalog.Entries);
        Assert.Equal(2, entry.Occurrences.Count);
        Assert.Equal(2, entry.Variants.Count);
    }

    [Fact]
    public void ダミーの書き換えは1対1を守る()
    {
        var catalog = TestSupport.BuildCatalog(Scan(("a#0", "TEL 03-5555-0181 / 03-5555-0182", null)));
        var (a, b) = (catalog.Entries[0], catalog.Entries[1]);
        Assert.False(catalog.TrySetDummy(b, a.Dummy!, out var error));
        Assert.Contains("1つのダミーには1つの値", error);
        Assert.True(catalog.TrySetDummy(b, "03-9999-9999", out _));
    }
}

public class DummyGeneratorTests
{
    [Theory]
    [InlineData(SecretCategory.Phone, "03-5555-0181", 1, "03-0000-0001")]
    [InlineData(SecretCategory.Phone, "09012345678", 12, "09000000012")]
    [InlineData(SecretCategory.Postal, "650-0000", 3, "000-0003")]
    [InlineData(SecretCategory.Email, "rena.saegusa@corp.example", 1, "user001@example.com")]
    [InlineData(SecretCategory.UserPath, @"C:\Users\Taro Yamada", 1, @"C:\Users\user001")]
    [InlineData(SecretCategory.DomainAccount, @"aot\m-saegusa", 1, @"DOMAIN\user001")]
    [InlineData(SecretCategory.Person, "三枝 玲奈", 1, "Person_001")]
    [InlineData(SecretCategory.Ipv4, "10.1.2.3", 1, "192.0.2.1")]
    [InlineData(SecretCategory.Ipv4, "10.1.2.3", 255, "198.51.100.1")]
    [InlineData(SecretCategory.Mac, "00-1A-2B-3C-4D-5E", 2, "00-00-5E-00-53-02")]
    [InlineData(SecretCategory.Secret, "tok_demo_8f2aKx91LmQz7Pq3", 1, "tok_demo_DUMMY001")]
    [InlineData(SecretCategory.Card, "4111-1111-1111-1111", 7, "0000-0000-0000-0007")]
    public void 形式を保つダミー(string category, string original, int n, string expected) =>
        Assert.Equal(expected, DummyGenerator.Format(category, original, n));

    [Fact]
    public void ファイル名用のダミーには使えない文字を含めない() =>
        Assert.Equal("DOMAIN_user001", DummyGenerator.PathSafe(@"DOMAIN\user001"));
}
