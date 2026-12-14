using System.IO;
using System.Text.Json;
using KawarimiShiryo.Core;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Projects;

namespace KawarimiShiryo.App;

/// <summary>利用者ごとの設定（最後に使った案件・フォルダ、判定ログの扱い）。</summary>
public sealed class AppSettings
{
    public string? LastProject { get; set; }

    public string? LastInputFolder { get; set; }

    public string? LastOutputFolder { get; set; }

    /// <summary>元の値を含む判定ログを残すか（既定: 残さない）。</summary>
    public bool KeepDecisionLog { get; set; }

    public int DecisionLogRetentionDays { get; set; } = 7;

    /// <summary>スキャンで NER を使うか（スキャン画面のチェック）。</summary>
    public bool UseNer { get; set; } = true;

    /// <summary>NER エンジン: auto（BERT のモデルがあれば使う）/ onnx / ginza / process（GiNZA 以外も含む別プロセス）/ off。</summary>
    public string? NerEngine { get; set; } = "auto";

    /// <summary>NerEngine = ginza のときの GiNZA のモデル（空なら ja_ginza_electra）。</summary>
    public string? GinzaModel { get; set; }

    /// <summary>BERT（ONNX）のモデルのフォルダ（空なら既定の場所を探す）。</summary>
    public string? NerModelDirectory { get; set; }

    /// <summary>
    /// NerEngine = process のときに起動するコマンドと引数（例: python と tools\ginza_ner_server.py）。
    /// NerEngine = ginza のときは NerCommand だけを使い、Python の場所として扱う（空なら .venv-ginza を探す）。
    /// </summary>
    public string? NerCommand { get; set; }

    public string? NerArguments { get; set; }
}

/// <summary>アプリ全体で使う部品と保存場所。</summary>
public sealed class AppServices
{
    public required string DataDirectory { get; init; }

    public required string AppDirectory { get; init; }

    public required IDataProtector Protector { get; init; }

    public required ProjectStore Projects { get; init; }

    public required FileScanner Scanner { get; init; }

    public required AppSettings Settings { get; init; }

    public required NerService Ner { get; init; }

    /// <summary>起動時に改名前のデータフォルダを移したときの知らせ（なければ null）。</summary>
    public string? MigrationNote { get; init; }

    public RuleSet Rules { get; private set; } = null!;

    public string DefaultRulesPath => Path.Combine(AppDirectory, "Rules", "default-rules.toml");

    /// <summary>利用者が追加したルール（既定ルールと同じ形式・同じ例文テスト）。</summary>
    public string UserRulesPath => Path.Combine(DataDirectory, "user-rules.toml");

    private string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static AppServices Create()
    {
        var (data, migrationNote) = PrepareDataDirectory();
        Directory.CreateDirectory(data);
        var protector = new DpapiProtector();
        var settings = LoadSettings(Path.Combine(data, "settings.json"));

        var services = new AppServices
        {
            DataDirectory = data,
            AppDirectory = AppContext.BaseDirectory,
            Protector = protector,
            Projects = new ProjectStore(Path.Combine(data, "projects"), new MappingStore(protector)),
            Scanner = new FileScanner(),
            Settings = settings,
            Ner = new NerService(settings, AppContext.BaseDirectory, data),
            MigrationNote = migrationNote,
        };
        services.ReloadRules();
        return services;
    }

    /// <summary>
    /// データフォルダを決める。改名前（%LOCALAPPDATA%\SecretMasker）だけがあるときは新しい名前へ移す。
    /// 移せなかったとき（別のプロセスが使っているなど）は、データを失わないよう今回は古いフォルダをそのまま使う。
    /// </summary>
    private static (string Directory, string? Note) PrepareDataDirectory()
    {
        var data = AppIdentity.DefaultDataDirectory;
        var legacy = Path.Combine(AppIdentity.LocalAppDataRoot, AppIdentity.LegacyDataFolderName);
        if (Directory.Exists(data) || !Directory.Exists(legacy))
        {
            return (data, null);
        }

        try
        {
            Directory.Move(legacy, data);
            return (data, $"改名に合わせて、案件と設定を {data} に移しました。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (legacy, $"案件と設定を新しいフォルダへ移せなかったため、今回は {legacy} を使います（{ex.Message}）。古いアプリを閉じてから起動し直してください。");
        }
    }

    /// <summary>壊れた settings.json で起動できなくならないよう、読めなければ退避して既定の設定で始める。</summary>
    private static AppSettings LoadSettings(string path)
    {
        if (!File.Exists(path))
        {
            return new AppSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
        }
        catch (JsonException)
        {
            File.Move(path, $"{path}.broken-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
            return new AppSettings();
        }
    }

    /// <summary>検証前の書き出しを置く一時フォルダ（利用者のプロファイル配下。出力先が OneDrive などでも同期されない）。</summary>
    public string StagingDirectory => Path.Combine(DataDirectory, "staging");

    public void ReloadRules() => Rules = RuleSetLoader.LoadFiles(DefaultRulesPath, UserRulesPath);

    /// <summary>書きかけで止まっても壊れないよう、一時ファイルに書いてから置き換える。</summary>
    public void SaveSettings()
    {
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, SettingsPath, overwrite: true);
    }
}
