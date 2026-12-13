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
