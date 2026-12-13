using KawarimiShiryo.Core.Detection;

namespace KawarimiShiryo.Core.Tests;

/// <summary>ルールファイルの例文テスト。ルールを変えるたびに CI で退行を確認する。</summary>
public class RuleFileTests
{
    [Fact]
    public void 既定ルールはすべて例文に合格する()
    {
        var rules = TestSupport.DefaultRules;
        var failures = rules.Failures.Select(f => $"{f.RuleId}: {f.Message}").ToList();
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Assert.True(rules.RegexRules.Count >= 30);
        Assert.True(rules.ContextRules.Count >= 8);
    }

    [Fact]
    public void 例文の無いルールは読み込まない()
    {
        var rules = RuleSetLoader.Load(("t.toml", """
            [[rules]]
            id = "no-examples"
            category = "secret"
            pattern = 'abc'
            """));
        Assert.Empty(rules.RegexRules);
        Assert.Contains(rules.Checks, c => c.RuleId == "no-examples" && !c.Passed);
    }

    [Fact]
    public void 当たってはいけない例文に当たるルールは読み込まない()
    {
        var rules = RuleSetLoader.Load(("t.toml", """
            [[rules]]
            id = "too-broad"
            category = "password"
            pattern = '(?<=パスワード).+'
            must_match = ["パスワード：abc123"]
            must_not_match = ["パスワードは定期的に変更してください"]
            """));
        Assert.Empty(rules.RegexRules);
        var check = Assert.Single(rules.Checks);
        Assert.Contains("当たってはいけない", check.Message);
    }

    [Fact]
    public void 同じIDのルールは後から読んだ方を読み込まない()
    {
        const string toml = """
            [[rules]]
            id = "dup"
            category = "secret"
            pattern = 'X\d+'
            must_match = ["X1"]
            must_not_match = ["Y1"]
            """;
        var rules = RuleSetLoader.Load(("a.toml", toml), ("b.toml", toml));
        Assert.Single(rules.RegexRules);
        Assert.Contains(rules.Checks, c => c.Source == "b.toml" && !c.Passed);
    }

    [Fact]
    public void 構文エラーのファイルは診断に残る()
    {
        var rules = RuleSetLoader.Load(("broken.toml", "[[rules]\nid = "));
        Assert.Contains(rules.Checks, c => c.Source == "broken.toml" && !c.Passed);
    }

    [Theory]
    [InlineData("4111-1111-1111-1111", true)]
    [InlineData("4111-1111-1111-1112", false)]
    public void Luhn(string value, bool expected) => Assert.Equal(expected, RuleValidators.Luhn(value));

    [Theory]
    [InlineData("123456789018", true)]
    [InlineData("123456789010", false)]
    public void 個人番号のチェックデジット(string value, bool expected) => Assert.Equal(expected, RuleValidators.MyNumber(value));
}
