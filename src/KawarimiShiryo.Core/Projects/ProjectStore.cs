using System.Text;
using System.Text.Json;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Text;
using Tomlyn;
using Tomlyn.Model;

namespace KawarimiShiryo.Core.Projects;

/// <summary>
/// 案件。辞書・除外リスト・マッピングを案件ごとに持つ。
/// 案件固有の語はルールファイルに書かず、Git 管理の外（利用者のプロファイル配下）に置く。
/// </summary>
public sealed class Project
{
    public required string Name { get; init; }

    public required string Directory { get; init; }

    public List<DictionaryTerm> Dictionary { get; set; } = [];

    public HashSet<string> Exclusions { get; set; } = new(StringComparer.Ordinal);

    public MappingTable Mapping { get; set; } = new();

    public string DictionaryPath => Path.Combine(Directory, "dictionary.toml");

    public string ExclusionsPath => Path.Combine(Directory, "exclusions.json");

    public string MappingPath => Path.Combine(Directory, "mapping.dat");

    public string LogDirectory => Path.Combine(Directory, "logs");

    /// <summary>辞書の問題（同じダミーを複数の値に割り当てている等）。登録時点で警告する。</summary>
    public IReadOnlyList<string> ValidateDictionary() => ValidateTerms(Dictionary);

    public static IReadOnlyList<string> ValidateTerms(IEnumerable<DictionaryTerm> terms)
    {
        var warnings = new List<string>();
        var list = terms.ToList();

        foreach (var g in list.Where(t => !string.IsNullOrWhiteSpace(t.Dummy))
                     .GroupBy(t => t.Dummy!.Trim(), StringComparer.Ordinal)
                     .Where(g => g.Select(t => TextNormalizer.ToKey(t.Value)).Distinct().Count() > 1))
        {
            warnings.Add($"ダミー「{g.Key}」が複数の値（{string.Join("、", g.Select(t => t.Value))}）に割り当てられています。1つのダミーには1つの値だけにしてください。");
        }

        foreach (var g in list.GroupBy(t => TextNormalizer.ToKey(t.Value), StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            warnings.Add($"「{g.First().Value}」が重複して登録されています。");
        }

        foreach (var t in list.Where(t => TextNormalizer.CountTextElements(TextNormalizer.ToKey(t.Value)) is > 0 and < 2))
        {
            warnings.Add($"「{t.Value}」は短すぎるため、ほかの語の一部にも当たります。");
        }

        foreach (var t in list.Where(t => !SecretCategory.IsKnown(t.Category)))
        {
            warnings.Add($"「{t.Value}」の種類「{t.Category}」は不明です。");
        }

        return warnings;
    }
}

public sealed class ProjectStore(string rootDirectory, MappingStore mappingStore)
{
    public string RootDirectory { get; } = rootDirectory;

    public static string DefaultRoot =>
        Path.Combine(AppIdentity.DefaultDataDirectory, "projects");

    public IReadOnlyList<string> List() =>
        System.IO.Directory.Exists(RootDirectory)
            ? System.IO.Directory.EnumerateDirectories(RootDirectory).Select(Path.GetFileName).OfType<string>().Order(StringComparer.CurrentCulture).ToList()
            : [];

    public Project Create(string name)
    {
        var safe = ValidateName(name);
        var dir = Path.Combine(RootDirectory, safe);
        if (System.IO.Directory.Exists(dir))
        {
            throw new InvalidOperationException($"案件「{safe}」は既にあります。");
        }

        System.IO.Directory.CreateDirectory(dir);
        var project = new Project { Name = safe, Directory = dir };
        SaveDictionary(project);
        SaveExclusions(project);
        return project;
    }

    public Project Open(string name)
    {
        var dir = Path.Combine(RootDirectory, ValidateName(name));
        if (!System.IO.Directory.Exists(dir))
        {
            throw new DirectoryNotFoundException($"案件「{name}」が見つかりません。");
        }

        var project = new Project { Name = name, Directory = dir };
        project.Dictionary = File.Exists(project.DictionaryPath) ? ParseDictionary(File.ReadAllText(project.DictionaryPath)) : [];
        project.Exclusions = File.Exists(project.ExclusionsPath)
            ? new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(project.ExclusionsPath)) ?? [], StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        project.Mapping = mappingStore.Load(project.MappingPath);
        return project;
    }

    public void SaveDictionary(Project project) =>
        WriteAtomic(project.DictionaryPath, FormatDictionary(project.Dictionary));

    public void SaveExclusions(Project project) =>
        WriteAtomic(project.ExclusionsPath, JsonSerializer.Serialize(project.Exclusions.Order(StringComparer.Ordinal).ToList(), new JsonSerializerOptions { WriteIndented = true }));

    public void SaveMapping(Project project) => mappingStore.Save(project.MappingPath, project.Mapping);

    /// <summary>判定ログ（元の値を含む）の保存期限を過ぎたものを消す。</summary>
    public static int PurgeOldLogs(Project project, TimeSpan retention)
    {
        if (!System.IO.Directory.Exists(project.LogDirectory))
        {
            return 0;
        }

        var deleted = 0;
        foreach (var file in System.IO.Directory.EnumerateFiles(project.LogDirectory, "decisions-*.txt"))
        {
            if (File.GetLastWriteTime(file) < DateTime.Now - retention)
            {
                File.Delete(file);
                deleted++;
            }
        }

        return deleted;
    }

    public static List<DictionaryTerm> ParseDictionary(string toml)
    {
        var root = TomlSerializer.Deserialize<TomlTable>(toml) ?? new TomlTable();
        if (!root.TryGetValue("terms", out var v) || v is not TomlTableArray terms)
        {
            return [];
        }

        return terms
            .Select(t => new DictionaryTerm(
                t.TryGetValue("value", out var value) ? value as string ?? string.Empty : string.Empty,
                t.TryGetValue("category", out var cat) ? cat as string ?? SecretCategory.Term : SecretCategory.Term,
                t.TryGetValue("dummy", out var dummy) ? dummy as string : null))
            .Where(t => t.Value.Length > 0)
            .ToList();
    }

    public static string FormatDictionary(IEnumerable<DictionaryTerm> terms)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 案件の辞書（社名・製品名・拠点名など）。この案件の利用者のプロファイル配下にだけ置きます。");
        sb.AppendLine("# category: " + string.Join(", ", SecretCategory.DictionaryChoices));
        foreach (var t in terms)
        {
            sb.AppendLine();
            sb.AppendLine("[[terms]]");
            sb.AppendLine($"value = {Quote(t.Value)}");
            sb.AppendLine($"category = {Quote(t.Category)}");
            if (!string.IsNullOrWhiteSpace(t.Dummy))
            {
                sb.AppendLine($"dummy = {Quote(t.Dummy)}");
            }
        }

        return sb.ToString();
    }

    /// <summary>TOML の基本文字列（"…"）。改行・制御文字もエスケープする。</summary>
    public static string TomlQuote(string value) => Quote(value);

    private static string Quote(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        }

        return sb.Append('"').ToString();
    }

    private static string ValidateName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed is "." or ".." ||
            trimmed.EndsWith('.') || DummyGenerator.SafePathSegment(trimmed) != trimmed)
        {
            throw new ArgumentException("案件名に使えない文字が含まれています（末尾の点や、CON・NUL などの予約名も使えません）。");
        }

        return trimmed;
    }

    private static void WriteAtomic(string path, string content)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
