using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Detection.Ner;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Ner.Onnx;
using Xunit.Abstractions;

namespace KawarimiShiryo.Core.Tests;

public class NerTests(ITestOutputHelper output)
{
    /// <summary>決まった結果を返すエンジン（値で位置を指定する）。</summary>
    private sealed class FakeEngine(params (string Value, string Label, double Score)[] results) : INerEngine
    {
        public string Name => "テスト用";

        public IReadOnlyList<string> Labels => ["PER", "ORG", "PRD", "LOC"];

        public IReadOnlyList<NerSpan> Recognize(string text) =>
            results.Where(r => text.Contains(r.Value, StringComparison.Ordinal))
                .Select(r => new NerSpan(text.IndexOf(r.Value, StringComparison.Ordinal), r.Value.Length, r.Label, r.Score))
                .ToList();
    }

    [Fact]
    public void ラベルを機密の種類に対応させ地名やイベントは対象外にする()
    {
        Assert.Equal(SecretCategory.Person, NerLabels.ToCategory("PER"));
        Assert.Equal(SecretCategory.Person, NerLabels.ToCategory("B-PER"));
        Assert.Equal(SecretCategory.Company, NerLabels.ToCategory("ORG-P"));
        Assert.Equal(SecretCategory.Company, NerLabels.ToCategory("法人名"));
        Assert.Equal(SecretCategory.Company, NerLabels.ToCategory("Company"));
        Assert.Equal(SecretCategory.Person, NerLabels.ToCategory("Person"));
        Assert.Equal(SecretCategory.Product, NerLabels.ToCategory("PRD"));
        Assert.Equal(SecretCategory.Place, NerLabels.ToCategory("INS"));
        Assert.Null(NerLabels.ToCategory("LOC"));
        Assert.Null(NerLabels.ToCategory("EVT"));
        Assert.Null(NerLabels.ToCategory("O"));
    }

    [Theory]
    [InlineData("GOE_Other", SecretCategory.Place)]          // 川崎第二工場・横浜みなと病院・品川データセンター
    [InlineData("Research_Institute", SecretCategory.Company)] // 青葉中央研究所
    [InlineData("School", SecretCategory.Company)]           // 東都大学
    [InlineData("Company_Group", SecretCategory.Company)]
    [InlineData("Product_Other", SecretCategory.Product)]
    public void GiNZAの施設と組織のラベルを機密の種類に対応させる(string label, string category)
    {
        Assert.Equal(category, NerLabels.ToCategory(label));
    }

    [Theory]
    [InlineData("Government")]       // 経済産業省
    [InlineData("City")]             // 横浜市
    [InlineData("Province")]
    [InlineData("Station")]
    [InlineData("Position_Vocation")] // 部長・医師
    [InlineData("Title_Other")]      // さん
    public void GiNZAの公の名前と地名と役職は対象外にする(string label)
    {
        Assert.Null(NerLabels.ToCategory(label));
    }

    [Fact]
    public void 診断用のラベルの説明は使うラベルだけを種類ごとにまとめる()
    {
        // BERT: B-/I- の接頭辞は1つにまとめ、O・LOC・EVT は対象外として数だけ出す
        Assert.Equal(
            "使うラベル: 人名（PER）・会社名（ORG）・拠点名（INS）・製品名（PRD）。ほかの 3 個は対象外",
            NerLabels.Describe(["O", "B-PER", "I-PER", "B-ORG", "I-ORG", "B-LOC", "I-LOC", "B-INS", "B-PRD", "B-EVT"]));

        // GiNZA: 並び順に関係なく 人名 → 会社名 → 拠点名 → 製品名 の順
        Assert.Equal(
            "使うラベル: 人名（Person）・会社名（Company・School）・拠点名（GOE_Other）。ほかの 2 個は対象外",
            NerLabels.Describe(["City", "GOE_Other", "Company", "Person", "Government", "School"]));

        Assert.Equal("使うラベル: 人名（Person）", NerLabels.Describe(["Person"]));
        Assert.Equal("置き換えに使うラベルがありません（2 個はすべて対象外）", NerLabels.Describe(["City", "LOC"]));
        Assert.Equal("ラベルがありません", NerLabels.Describe([]));
    }

    [Fact]
    public void 敬称と区切りを除き確からしさの低いものと見出し語とダミーは拾わない()
    {
        var engine = new FakeEngine(
            ("高橋様", "PER", 0.99),
            ("青嶺 / AOT", "ORG", 0.9),
            ("情報システム部", "ORG-P", 0.6),
            ("備考", "ORG", 0.95),
            ("Person_001", "PER", 0.99),
            ("神戸", "LOC", 0.99));
        var detector = new NerDetector(engine, new HashSet<string> { "備考" });

        var found = detector.Detect(TestSupport.Segment("担当は高橋様、青嶺 / AOT の情報システム部。備考: Person_001 さん、神戸")).ToList();

        Assert.Equal(["高橋", "青嶺", "AOT"], found.Select(c => c.Value));
        Assert.All(found, c => Assert.Equal(DetectorIds.Ner, c.DetectorId));
        Assert.Equal(SecretCategory.Person, found[0].Category);
        Assert.Equal(SecretCategory.Company, found[1].Category);
    }

    [Fact]
    public void 辞書と重なったときは辞書の判定を使いNERだけの値はNERと分かる()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("メモ.txt"), "北辰物流の高瀬 直人さんと、白梟エッジノードの件で打ち合わせ。");
        var scan = new FileScanner().Scan(dir.Input);
        var engine = new FakeEngine(("北辰物流", "PER", 0.95), ("高瀬 直人", "PER", 0.99), ("白梟エッジノード", "PRD", 0.98));

        var catalog = new CatalogBuilder
        {
            Rules = TestSupport.DefaultRules,
            Dictionary = [new DictionaryTerm("北辰物流", SecretCategory.Company)],
            ExtraDetectors = [new NerDetector(engine)],
        }.Build(scan);

        output.WriteLine(string.Join(" / ", catalog.Entries.Select(e => $"{e.Key}:{e.Category}:{e.DetectorNames}")));
        Assert.Equal(SecretCategory.Company, catalog.Find("北辰物流")!.Category);
        var person = catalog.Find("高瀬 直人")!;
        Assert.Equal(SecretCategory.Person, person.Category);
        Assert.Contains(DetectorIds.Ner, person.Detectors);
        Assert.Contains("NER の推定", person.ReasonText);
        Assert.Equal(SecretCategory.Product, catalog.Find("白梟エッジノード")!.Category);
    }

    [Fact]
    public async Task 外部プロセスのNERとJSONLinesでやり取りしコードポイントの位置を直す()
    {
        using var toServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromClient = new AnonymousPipeClientStream(PipeDirection.In, toServer.ClientSafePipeHandle);
        using var fromServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var toClient = new AnonymousPipeClientStream(PipeDirection.Out, fromServer.ClientSafePipeHandle);

        // GiNZA の代わりのサーバー: 「𠮷田」（サロゲートペアを含む）を Person として返す
        var server = Task.Run(() =>
        {
            using var reader = new StreamReader(fromClient, Encoding.UTF8);
            using var writer = new StreamWriter(toClient, new UTF8Encoding(false)) { AutoFlush = true };
            writer.WriteLine("""{"name": "偽の GiNZA", "labels": ["Person", "Company"]}""");
            while (reader.ReadLine() is { } line)
            {
                var text = JsonDocument.Parse(line).RootElement.GetProperty("text").GetString()!;
                var codePoints = text.EnumerateRunes().Select(r => r.ToString()).ToList();
                var start = codePoints.IndexOf("𠮷");
                writer.WriteLine(start < 0
                    ? """{"spans": []}"""
                    : $$"""{"spans": [{"start": {{start}}, "end": {{start + 2}}, "label": "Person"}]}""");
            }
        });

        var engine = new ProcessNerEngine(
            new StreamWriter(toServer, new UTF8Encoding(false)), new StreamReader(fromServer, Encoding.UTF8));
        Assert.Equal("偽の GiNZA", engine.Name);

        var text = "😀 担当は𠮷田です";
        var span = Assert.Single(engine.Recognize(text));
        Assert.Equal("𠮷田", text.Substring(span.Start, span.Length));
        Assert.Equal("Person", span.Label);

        engine.Dispose();
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>tools/download-ner-model.ps1 でモデルを取得してあるときだけ、本物の BERT で確かめる。</summary>
    [Fact]
    public void BERTのモデルで人名と社名を推定できる()
    {
        var dir = FindModel();
        if (dir is null)
        {
            output.WriteLine("BERT のモデルが無いので省略しました（tools/download-ner-model.ps1 で取得できます）");
            return;
        }

        using var engine = OnnxNerEngine.Load(dir);
        var detector = new NerDetector(engine);
        var text = "案件責任者は三枝 玲奈、顧客は北辰物流サービス株式会社 （HLS）。対象拠点は第一開発センター。電話番号";
        var found = detector.Detect(TestSupport.Segment(text)).ToDictionary(c => c.Value, c => c.Category);
        output.WriteLine(string.Join(" / ", found.Select(kv => $"{kv.Key}:{kv.Value}")));

        Assert.Equal(SecretCategory.Person, found["三枝 玲奈"]);
        Assert.Equal(SecretCategory.Company, found["北辰物流サービス株式会社"]);
        Assert.Equal(SecretCategory.Place, found["第一開発センター"]);
        Assert.DoesNotContain("電話番号", found.Keys);
    }

    [Fact]
    public void トークナイザーは元のテキストの位置を返す()
    {
        var dir = FindModel();
        if (dir is null)
        {
            return;
        }

        var tokenizer = UnigramTokenizer.Load(Path.Combine(dir, "tokenizer.json"));
        var text = "  三枝 玲奈は Orion Gate 4 を使う";
        var tokens = tokenizer.Encode(text);
        var rebuilt = string.Concat(tokens.Select(t => text.Substring(t.Start, t.Length)));
        Assert.Equal(text.Replace(" ", string.Empty), rebuilt.Replace(" ", string.Empty));
        Assert.All(tokens, t => Assert.True(t.Start >= 0 && t.Start + t.Length <= text.Length));
    }

    private static string? FindModel()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "models", "ner-ja-xlmr");
            if (OnnxNerEngine.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
