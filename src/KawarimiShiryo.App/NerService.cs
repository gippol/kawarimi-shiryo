using System.IO;
using System.Text.RegularExpressions;
using KawarimiShiryo.Core;
using KawarimiShiryo.Core.Detection.Ner;
using KawarimiShiryo.Core.Diagnostics;
using KawarimiShiryo.Ner.Onnx;

namespace KawarimiShiryo.App;

/// <summary>
/// NER エンジンの読み込み。起動を遅らせないよう裏で読み込み、スキャンのときに待つ。
/// 設定の NerEngine で切り替える: auto（BERT のモデルがあれば使う）/ onnx / process（GiNZA など）/ off。
/// </summary>
public sealed partial class NerService : IDisposable
{
    public const string ModelFolderName = "ner-ja-xlmr";

    private readonly Task<INerEngine?> _loading;

    public NerService(AppSettings settings, string appDirectory, string dataDirectory)
    {
        Mode = (settings.NerEngine ?? "auto").Trim().ToLowerInvariant();
        _loading = Mode == "off"
            ? Task.FromResult<INerEngine?>(null)
            : Task.Run(() => Load(settings, appDirectory, dataDirectory));
    }

    public string Mode { get; }

    public string Status { get; private set; } = "読み込み中…";

    public bool IsAvailable => _loading.IsCompletedSuccessfully && _loading.Result is not null;

    public Task<INerEngine?> GetEngineAsync() => _loading;

    private INerEngine? Load(AppSettings settings, string appDirectory, string dataDirectory)
    {
        try
        {
            if (Mode == "process")
            {
                if (string.IsNullOrWhiteSpace(settings.NerCommand))
                {
                    Status = "設定の NerCommand が空です（例: python）";
                    return null;
                }

                // NerEngine = process は利用者が settings.json に書いたコマンドそのもの（探索はしない）
                var engine = ProcessNerEngine.Start(settings.NerCommand, settings.NerArguments ?? string.Empty, dataDirectory);
                Status = $"{engine.Name} を使います";
                return engine;
            }

            if (Mode == "ginza")
            {
                return LoadGinza(settings, appDirectory, dataDirectory);
            }

            var dir = FindModelDirectory(settings.NerModelDirectory, appDirectory, dataDirectory);
            if (dir is null)
            {
                Status = $"BERT のモデルが見つかりません。tools\\download-ner-model.ps1 で取得し、{Path.Combine(dataDirectory, "models", ModelFolderName)} かアプリの models フォルダに置いてください";
                return null;
            }

            var onnx = OnnxNerEngine.Load(dir);
            Status = $"{onnx.Name} を使います（{dir}）";
            return onnx;
        }
        catch (Exception ex)
        {
            Status = "読み込めませんでした: " + ErrorText.Describe(ex);
            return null;
        }
    }

    /// <summary>
    /// GiNZA を別プロセスで起動する。Python とサーバーのスクリプトは自動で探すので、
    /// tools\setup-ginza.ps1 で .venv-ginza を作れば設定は NerEngine = ginza だけでよい。
    /// </summary>
    private INerEngine? LoadGinza(AppSettings settings, string appDirectory, string dataDirectory)
    {
        var python = string.IsNullOrWhiteSpace(settings.NerCommand)
            ? FindGinzaPython(appDirectory, dataDirectory)
            : settings.NerCommand.Trim();
        if (python is null)
        {
            Status = $"GiNZA 用の Python（{GinzaVenvFolderName}）が見つかりません。tools\\setup-ginza.ps1 で作るか、設定の NerCommand に python.exe の場所を書いてください";
            return null;
        }

        var script = SearchRoots(appDirectory).Select(root => Path.Combine(root, "tools", GinzaScriptName)).FirstOrDefault(File.Exists);
        if (script is null)
        {
            Status = $"アプリのフォルダに tools\\{GinzaScriptName} が見つかりません";
            return null;
        }

        var model = string.IsNullOrWhiteSpace(settings.GinzaModel) ? DefaultGinzaModel : settings.GinzaModel.Trim();
        if (!ModelNamePattern().IsMatch(model))
        {
            Status = $"設定の GinzaModel「{model}」は使えません（英数字と _ . - だけ）";
            return null;
        }

        var engine = ProcessNerEngine.Start(python, [script, "--model", model], dataDirectory);
        Status = $"{engine.Name} を使います（{python}）";
        return engine;
    }

    public const string GinzaVenvFolderName = ".venv-ginza";
    public const string GinzaScriptName = "ginza_ner_server.py";
    public const string DefaultGinzaModel = "ja_ginza_electra";

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+$")]
    private static partial Regex ModelNamePattern();

    /// <summary>データフォルダ → アプリのフォルダ（開発用のビルドではその上の階層も）の順に .venv-ginza を探す。</summary>
    public static string? FindGinzaPython(string appDirectory, string dataDirectory)
    {
        var relative = Path.Combine(GinzaVenvFolderName, "Scripts", "python.exe");
        return new[] { dataDirectory }.Concat(SearchRoots(appDirectory)).Select(root => Path.Combine(root, relative)).FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// 実行するファイル・読み込むモデルを探すフォルダ。配布用のビルド（Release）はアプリのフォルダだけ。
    /// 上の階層まで探すと、そこに書き込める人が置いたプログラムを実行してしまうため（CWE-427）。
    /// 開発用のビルド（Debug）だけ、リポジトリ直下（bin\Debug の上）まで探す。
    /// </summary>
    public static IEnumerable<string> SearchRoots(string appDirectory)
    {
        yield return appDirectory;
#if DEBUG
        for (var dir = new DirectoryInfo(appDirectory).Parent; dir is not null; dir = dir.Parent)
        {
            yield return dir.FullName;
        }
#endif
    }

    /// <summary>設定 → アプリのフォルダ → データフォルダ（→ 開発用のビルドでは上の階層）の順に探す。</summary>
    public static string? FindModelDirectory(string? configured, string appDirectory, string dataDirectory)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            candidates.Add(configured);
        }

        candidates.Add(Path.Combine(appDirectory, "models", ModelFolderName));
        candidates.Add(Path.Combine(dataDirectory, "models", ModelFolderName));
        candidates.AddRange(SearchRoots(appDirectory).Skip(1).Select(root => Path.Combine(root, "models", ModelFolderName)));
        return candidates.FirstOrDefault(OnnxNerEngine.Exists);
    }

    public DiagnosticItem Diagnose()
    {
        const string Name = "NER（人名・組織名の推定）";
        if (Mode == "off")
        {
            return new DiagnosticItem(Name, CheckStatus.Warning, "設定で無効にしています（NerEngine = off）");
        }

        if (!_loading.IsCompleted)
        {
            return new DiagnosticItem(Name, CheckStatus.Ok, "読み込み中…");
        }

        return IsAvailable
            ? new DiagnosticItem(Name, CheckStatus.Ok, $"{Status}。{NerLabels.Describe(_loading.Result!.Labels)}")
            : new DiagnosticItem(Name, CheckStatus.Warning, Status + "。人名・社名は辞書・正規表現・文脈ルールで検出します");
    }

    /// <summary>読み込みの途中で終了しても、読み込みが終わり次第エンジン（外部プロセス）を止める。</summary>
    public void Dispose() =>
        _loading.ContinueWith(
            t =>
            {
                if (t.IsCompletedSuccessfully && t.Result is IDisposable d)
                {
                    d.Dispose();
                }
            },
            TaskScheduler.Default).Wait(TimeSpan.FromSeconds(5));
}
