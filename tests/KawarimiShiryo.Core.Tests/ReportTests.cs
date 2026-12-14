using System.Text.Json;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Reporting;

namespace KawarimiShiryo.Core.Tests;

public class ReportTests
{
    [Fact]
    public void レポートと記録にスキャン時に外したファイルも載せる()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.In("資料"));
        File.WriteAllText(dir.In(Path.Combine("資料", "メモ.txt")), "連絡先は rena.saegusa@corp.example です");
        File.WriteAllBytes(dir.In(Path.Combine("資料", "図面.bin")), [0, 1, 2, 3]);

        var scan = new FileScanner().Scan(dir.Input);
        Assert.Contains(scan.Skipped, s => s.Reason == SkipReason.Unsupported);
        var catalog = TestSupport.BuildCatalog(scan);
        var session = TestSupport.CreateExporter().Export(scan, catalog, dir.Output);
        session.Commit();

        var summary = ReportWriter.Summary(session, catalog, scan.Skipped);
        Assert.Contains("出力しなかったファイル: 1 件", summary);
        Assert.Contains("図面.bin", summary);

        using var json = JsonDocument.Parse(ReportWriter.Manifest(session, scan.Skipped, scan.InputRoot));
        var root = json.RootElement;
        Assert.Equal(ReportWriter.ManifestFormat, root.GetProperty("format").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());

        var skipped = Assert.Single(root.GetProperty("skipped").EnumerateArray());
        Assert.Equal("資料/図面.bin", skipped.GetProperty("relativePath").GetString());
        Assert.Equal(nameof(SkipReason.Unsupported), skipped.GetProperty("reason").GetString());

        var exported = Assert.Single(root.GetProperty("exported").EnumerateArray());
        Assert.Equal("資料/メモ.txt", exported.GetProperty("sourcePath").GetString());

        // 記録には元の値（置き換えた機密の値）を書かない
        Assert.DoesNotContain("rena.saegusa", root.GetRawText());
    }
}
