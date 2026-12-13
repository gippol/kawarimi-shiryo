using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Export;
using KawarimiShiryo.Core.Extraction;

namespace KawarimiShiryo.Core.Tests;

public class ComparisonTests
{
    [Fact]
    public void 置換前後を同じ位置どうしで並べ置換した部分だけを強調する()
    {
        using var dir = new TempDir();
        TestSupport.CreateDocx(dir.In("北辰_報告.docx"), body =>
        {
            body.Append(TestSupport.Para("担当は三枝", " 玲奈です。"));
            body.Append(TestSupport.Para("変更のない段落"));
        });
        var dictionary = new List<DictionaryTerm> { new("三枝 玲奈", "person"), new("北辰", "company") };

        var scan = new FileScanner().Scan(dir.Input);
        var catalog = TestSupport.BuildCatalog(scan, dictionary);
        var session = TestSupport.CreateExporter(dictionary).Export(scan, catalog, dir.Output);
        var files = new ComparisonBuilder(new FileScanner()).Build(scan, session, catalog);

        var file = Assert.Single(files);
        Assert.Equal("北辰_報告.docx", file.SourcePath);
        Assert.DoesNotContain("北辰", file.OutputPath);

        var person = catalog.Find(Text.TextNormalizer.ToKey("三枝 玲奈"))!;
        var row = Assert.Single(file.Rows, r => r.Kind == PartKind.Body && r.Before.Contains("三枝"));
        Assert.Equal($"担当は{person.Dummy}です。", row.After);
        Assert.False(row.IsUnexpected);
        Assert.Equal(["担当は", "三枝 玲奈", "です。"], row.BeforePieces.Select(p => p.Text));
        Assert.Equal([false, true, false], row.BeforePieces.Select(p => p.IsChanged));
        Assert.Equal(person.Dummy, Assert.Single(row.AfterPieces, p => p.IsChanged).Text);

        var unchanged = Assert.Single(file.Rows, r => r.Before == "変更のない段落");
        Assert.False(unchanged.IsChanged);

        Assert.Contains(file.Rows, r => r.Kind == PartKind.FileName && r.IsChanged && !r.IsUnexpected);

        // 作成者などのメタデータは一覧と関係なく匿名化されるので、「一覧以外の変更」として示す
        var meta = Assert.Single(file.Rows, r => r.Kind == PartKind.Metadata && r.IsChanged);
        Assert.True(meta.IsUnexpected);
        session.Discard();
    }
}
