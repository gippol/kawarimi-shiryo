using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Projects;
using KawarimiShiryo.Core.Restore;

namespace KawarimiShiryo.Core.Tests;

public class ProjectTests
{
    [Fact]
    public void 案件の辞書と除外リストとマッピングを保存して読み直せる()
    {
        using var dir = new TempDir();
        var store = new ProjectStore(Path.Combine(dir.Path, "projects"), new MappingStore(new PlainProtector()));
        var project = store.Create("案件A");
        project.Dictionary.Add(new DictionaryTerm("オリオン \"電機\"", SecretCategory.Company, "Company_A"));
        project.Exclusions.Add("650-0000");
        project.Mapping.Entries["k"] = new MappingEntry { Key = "k", Original = "元", Dummy = "D", Category = SecretCategory.Other };
        project.Mapping.Counters["other"] = 5;
        store.SaveDictionary(project);
        store.SaveExclusions(project);
        store.SaveMapping(project);

        var reopened = store.Open("案件A");
        Assert.Equal(project.Dictionary, reopened.Dictionary);
        Assert.Contains("650-0000", reopened.Exclusions);
        Assert.Equal("D", reopened.Mapping.Entries["k"].Dummy);
        Assert.Equal(5, reopened.Mapping.Counters["other"]);
        Assert.Equal(["案件A"], store.List());
    }

    [Fact]
    public void マッピングはDPAPIで暗号化され平文を含まない()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDir();
        var store = new MappingStore(new DpapiProtector());
        var table = new MappingTable();
        table.Entries["rena.saegusa@corp.example"] = new MappingEntry { Key = "rena.saegusa@corp.example", Original = "rena.saegusa@corp.example", Dummy = "user001@example.com", Category = SecretCategory.Email };
        var path = Path.Combine(dir.Path, "mapping.dat");
        store.Save(path, table);

        Assert.DoesNotContain("saegusa", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        Assert.Equal("user001@example.com", store.Load(path).Entries["rena.saegusa@corp.example"].Dummy);
    }

    [Fact]
    public void 辞書で同じダミーを複数の値に割り当てると警告する()
    {
        var warnings = Project.ValidateTerms(
        [
            new DictionaryTerm("オリオン電機", SecretCategory.Company, "Company_A"),
            new DictionaryTerm("アトラス工業", SecretCategory.Company, "Company_A"),
        ]);
        Assert.Contains(warnings, w => w.Contains("1つのダミーには1つの値"));
    }

    [Fact]
    public void 判定ログは保存期限を過ぎたら消す()
    {
        using var dir = new TempDir();
        var project = new Project { Name = "p", Directory = dir.Path };
        Directory.CreateDirectory(project.LogDirectory);
        var old = Path.Combine(project.LogDirectory, "decisions-old.txt");
        var fresh = Path.Combine(project.LogDirectory, "decisions-new.txt");
        File.WriteAllText(old, "x");
        File.WriteAllText(fresh, "x");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-8));

        Assert.Equal(1, ProjectStore.PurgeOldLogs(project, TimeSpan.FromDays(7)));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }
}

public class RestoreTests
{
    private static MappingTable Mapping()
    {
        var m = new MappingTable();
        void Add(string original, string dummy, string category) =>
            m.Entries[original] = new MappingEntry { Key = original, Original = original, Dummy = dummy, Category = category };
        Add("三枝 玲奈", "Person_001", SecretCategory.Person);
        Add("三枝 健", "Person_010", SecretCategory.Person);
        Add(@"aot\m-saegusa", @"DOMAIN\user001", SecretCategory.DomainAccount);
        return m;
    }

    [Fact]
    public void 回答のダミーを元に戻し戻せなかったものを示す()
    {
        var restorer = new Restorer(Mapping());
        var result = restorer.RestoreText(@"Person_001 さんと Person_010 さんへ。DOMAIN\user001 で再ログイン。Person_002 と Person 001 は不明");

        Assert.Equal(@"三枝 玲奈 さんと 三枝 健 さんへ。aot\m-saegusa で再ログイン。Person_002 と Person 001 は不明", result.Text);
        Assert.Equal(3, result.Replaced);
        Assert.Equal(["Person_002", "Person 001"], result.Unresolved.Select(u => u.Value));
    }

    [Fact]
    public void 英数字に隣り合う位置に入った日本語の値のダミーも元に戻す()
    {
        // 匿名化は「元の値」の端が英数字のときだけ境界を見るので、日本語の値は英数字の隣でも置き換わる。
        // 復元も同じ規則にしないと、&CCompany_001（Excel のヘッダーの書式コード）や 第3Company_001 が戻らない
        var m = new MappingTable();
        m.Entries["鳳凰商事"] = new MappingEntry { Key = "鳳凰商事", Original = "鳳凰商事", Dummy = "Company_001", Category = SecretCategory.Company };
        var restorer = new Restorer(m);

        Assert.Equal("&C鳳凰商事 社外秘", restorer.RestoreText("&CCompany_001 社外秘").Text);
        Assert.Equal("第3鳳凰商事", restorer.RestoreText("第3Company_001").Text);
        Assert.Equal("鳳凰商事2024年度", restorer.RestoreText("Company_0012024年度").Text);
        Assert.Equal("ABC鳳凰商事XYZ", restorer.RestoreText("ABCCompany_001XYZ").Text);
    }

    [Fact]
    public void 英数字の値のダミーは英数字の語の一部では元に戻さない()
    {
        // 匿名化側でも "ACME" は "ACMEX" の中では置き換わらないので、復元側も境界を見る
        var m = new MappingTable();
        m.Entries["ACME"] = new MappingEntry { Key = "ACME", Original = "ACME", Dummy = "Company_002", Category = SecretCategory.Company };
        var restorer = new Restorer(m);

        Assert.Equal("ACME 御中", restorer.RestoreText("Company_002 御中").Text);
        Assert.Equal("XCompany_002", restorer.RestoreText("XCompany_002").Text);
        Assert.Equal("Company_0021", restorer.RestoreText("Company_0021").Text);
    }

    [Fact]
    public void ファイルとファイル名を元に戻す()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.In("DOMAIN_user001_手順.txt"), "Person_001 が DOMAIN\\user001 で作業");
        var result = new Restorer(Mapping()).RestoreFolder(dir.Input, dir.Output, new FileScanner());

        var file = Assert.Single(Directory.GetFiles(result.OutputDirectory));
        Assert.Equal("aot_m-saegusa_手順.txt", Path.GetFileName(file));
        Assert.Equal(@"三枝 玲奈 が aot\m-saegusa で作業", File.ReadAllText(file));
        Assert.Empty(result.Unresolved);
    }
}
