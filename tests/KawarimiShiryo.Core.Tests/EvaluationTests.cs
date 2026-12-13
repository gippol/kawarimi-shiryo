using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Extraction;
using Tomlyn;
using Tomlyn.Model;
using Xunit.Abstractions;

namespace KawarimiShiryo.Core.Tests;

/// <summary>
/// 評価用文書（架空データ）で「漏れ」と「誤置換」の2つの数字を記録する。ルールを変えたら必ず確認する。
/// </summary>
public class EvaluationTests(ITestOutputHelper output)
{
    [Fact]
    public void 評価用文書で漏れと誤置換がゼロ()
    {
        var root = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Evaluation", "evaluation.toml")))!;
        var dictionary = ((TomlArray)root["dictionary"]).OfType<TomlTable>()
            .Select(t => new DictionaryTerm((string)t["value"], (string)t["category"])).ToList();
        var secrets = ((TomlArray)root["secrets"]).OfType<string>().ToList();
        var keep = ((TomlArray)root["keep"]).OfType<string>().ToList();

        using var dir = new TempDir();
        File.WriteAllText(dir.In("文書.txt"), (string)root["document"]);
        File.WriteAllText(dir.In("拠点一覧.csv"), ((string)root["table"]).TrimStart());
        TestSupport.CreateDocx(dir.In("文書.docx"), body =>
        {
            foreach (var line in ((string)root["document"]).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // Word ではランが途中で分かれていることが多いので、わざと2つに分ける
                var half = line.Length / 2;
                body.Append(TestSupport.Para(line[..half], line[half..]));
            }
        });

        var scan = new FileScanner().Scan(dir.Input);
        var catalog = TestSupport.BuildCatalog(scan, dictionary);
        var session = TestSupport.CreateExporter(dictionary).Export(scan, catalog, dir.Output);
        var final = session.Commit();

        var sourceText = AllText(dir.Input);
        var outputText = AllText(final);
        var leaks = secrets.Where(s => outputText.Contains(s, StringComparison.Ordinal)).ToList();
        var falseReplacements = keep.Where(k => Count(outputText, k) < Count(sourceText, k)).ToList();

        output.WriteLine($"漏れ: {leaks.Count} 件 {string.Join(" / ", leaks)}");
        output.WriteLine($"誤置換: {falseReplacements.Count} 件 {string.Join(" / ", falseReplacements)}");
        output.WriteLine($"機密の一覧: {catalog.Entries.Count} 件、検証で見つかったもの: {session.Findings.Count} 件");

        Assert.Empty(session.Findings);
        Assert.Empty(leaks);
        Assert.Empty(falseReplacements);
    }

    private static string AllText(string root) =>
        string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .SelectMany(f => new FileScanner().FindHandler(f)!.Extract(f, File.ReadAllBytes(f)).Select(s => s.Text)));

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
