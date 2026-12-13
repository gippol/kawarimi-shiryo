using System.IO;
using KawarimiShiryo.Core;
using KawarimiShiryo.Core.Detection.Ner;
using KawarimiShiryo.Core.Diagnostics;
using KawarimiShiryo.Ner.Onnx;

namespace KawarimiShiryo.App;

/// <summary>
/// NER エンジンの読み込み。起動を遅らせないよう裏で読み込み、スキャンのときに待つ。
/// 設定の NerEngine で切り替える: auto（BERT のモデルがあれば使う）/ onnx / process（GiNZA など）/ off。
/// </summary>
public sealed class NerService : IDisposable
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

                var engine = ProcessNerEngine.Start(settings.NerCommand, settings.NerArguments ?? string.Empty, dataDirectory);
                Status = $"{engine.Name} を使います";
                return engine;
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

    /// <summary>設定 → アプリのフォルダ → データフォルダ → 開発時のリポジトリ（上の階層の models）の順に探す。</summary>
    public static string? FindModelDirectory(string? configured, string appDirectory, string dataDirectory)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            candidates.Add(configured);
        }

        candidates.Add(Path.Combine(appDirectory, "models", ModelFolderName));
        candidates.Add(Path.Combine(dataDirectory, "models", ModelFolderName));
        for (var dir = new DirectoryInfo(appDirectory); dir is not null; dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "models", ModelFolderName));
        }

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
            ? new DiagnosticItem(Name, CheckStatus.Ok, $"{Status}。ラベル: {string.Join("・", _loading.Result!.Labels)}")
            : new DiagnosticItem(Name, CheckStatus.Warning, Status + "。人名・社名は辞書・正規表現・文脈ルールで検出します");
    }

    public void Dispose()
    {
        if (_loading.IsCompletedSuccessfully && _loading.Result is IDisposable d)
        {
            d.Dispose();
        }
    }
}
