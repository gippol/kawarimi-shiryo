using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Export;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Reporting;

namespace KawarimiShiryo.App.ViewModels;

/// <summary>4. 書き出しと検証。検出がゼロになるか全件が確認済みになったときだけ出力を確定する。</summary>
public sealed partial class MainViewModel
{
    private ExportSession? _session;

    private IReadOnlyList<FileComparison>? _comparison;

    public ObservableCollection<FindingRowViewModel> FindingRows { get; } = [];

    public ObservableCollection<ExportedFile> ExportedFiles { get; } = [];

    public ObservableCollection<SkippedFile> ExportSkipped { get; } = [];

    [ObservableProperty]
    private string _outputFolder = string.Empty;

    [ObservableProperty]
    private string _exportSummary = "確認が終わったら「書き出して検証」を押してください。";

    [ObservableProperty]
    private string? _finalFolder;

    [ObservableProperty]
    private FindingRowViewModel? _selectedFinding;

    [ObservableProperty]
    private bool _keepDecisionLog;

    public bool HasFindings => FindingRows.Count > 0;

    partial void OnKeepDecisionLogChanged(bool value)
    {
        _services.Settings.KeepDecisionLog = value;
        _services.SaveSettings();
    }

    [RelayCommand]
    private void BrowseOutput()
    {
        if (PickFolder("出力先の親フォルダを選択", OutputFolder) is { } path)
        {
            OutputFolder = path;
        }
    }

    private bool CanExport() => !IsBusy && _catalog is not null;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync()
    {
        if (_scan is null || _catalog is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(OutputFolder))
        {
            StatusText = "出力先の親フォルダを選んでください。";
            return;
        }

        _services.Settings.LastOutputFolder = OutputFolder;
        _services.SaveSettings();
        DiscardSession();
        FinalFolder = null;

        var project = RequireProject();
        var scan = _scan;
        var catalog = _catalog;
        var output = OutputFolder;

        await RunBusy("書き出しています…", async () =>
        {
            try
            {
                var builder = CreateBuilder(project);
                var exporter = new Exporter(new Verifier(_services.Scanner, builder.CreateDetectors(), _services.Rules), _services.StagingDirectory);
                var progress = new Progress<ExportProgress>(p =>
                {
                    ProgressValue = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
                    StatusText = $"{p.Stage} {p.Done}/{p.Total}";
                });
                (_session, _comparison) = await Task.Run(() =>
                {
                    var session = exporter.Export(scan, catalog, output, progress);
                    try
                    {
                        return (session, new ComparisonBuilder(_services.Scanner).Build(scan, session, catalog));
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or System.Xml.XmlException)
                    {
                        // 比較は表示のためだけなので、作れなくても書き出しは続ける
                        return (session, (IReadOnlyList<FileComparison>?)null);
                    }
                });
                ShowSession();
                SelectedTab = TabExport;
            }
            catch (Exception ex)
            {
                ShowError("書き出せませんでした", ex);
                StatusText = "書き出せませんでした。";
            }
        });
    }

    private void ShowSession()
    {
        FindingRows.Clear();
        ExportedFiles.Clear();
        ExportSkipped.Clear();
        if (_session is not null)
        {
            foreach (var f in _session.Findings)
            {
                FindingRows.Add(new FindingRowViewModel(f, this));
            }

            foreach (var f in _session.Files)
            {
                ExportedFiles.Add(f);
            }

            ShowComparison(_comparison?.Where(c => _session.Files.Any(f => f.OutputPath == c.OutputPath)).ToList());

            foreach (var s in (_scan?.Skipped ?? []).Concat(_session.Skipped))
            {
                ExportSkipped.Add(s);
            }

            ExportSummary = _session.Findings.Count == 0
                ? $"{_session.Files.Count} ファイルを書き出し、検証で問題は見つかりませんでした。「確定」で出力フォルダへ移します。"
                : $"{_session.Files.Count} ファイルを書き出しましたが、検証で {_session.Findings.Count} 件見つかりました。" +
                  "新たな検出は「一覧に追加して確認へ戻る」、問題ないものは「確認済み」にチェック、直せないファイルは「出力から外す」を選んでください。";
            if (_session.Mismatches > 0)
            {
                ExportSummary += $"（位置がずれて探し直した箇所: {_session.Mismatches} 件）";
            }

            StatusText = _session.CanCommit ? "検証を通りました。確定できます。" : "検証で見つかったものを確認してください。";
        }

        OnPropertyChanged(nameof(HasFindings));
        CommitCommand.NotifyCanExecuteChanged();
    }

    internal void OnFindingAcknowledgedChanged()
    {
        CommitCommand.NotifyCanExecuteChanged();
        UpdateGuide();
    }

    private bool CanCommit() => !IsBusy && _session?.CanCommit == true;

    [RelayCommand(CanExecute = nameof(CanCommit))]
    private void Commit()
    {
        if (_session is null || _catalog is null)
        {
            return;
        }

        var project = RequireProject();
        try
        {
            // 対応表を先に保存する（保存に失敗したら確定しない。確定した出力を元に戻せなくなるため）
            _catalog.RecordAcceptedToMapping();
            project.Mapping = _catalog.Mapping;
            _services.Projects.SaveMapping(project);
            FinalFolder = _session.Commit();
            WriteReports(project);
            OnPropertyChanged(nameof(MappingSummary));
            ExportSummary = $"出力を確定しました: {FinalFolder}";
            StatusText = "確定しました。外部の LLM に渡し、回答は「復元」で元に戻せます。";
            CommitCommand.NotifyCanExecuteChanged();
        }
        catch (Exception ex)
        {
            ShowError("確定できませんでした", ex);
        }
    }

    private void WriteReports(Core.Projects.Project project)
    {
        Directory.CreateDirectory(project.LogDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        // レポートには元の値を書かない
        File.WriteAllText(Path.Combine(project.LogDirectory, $"report-{stamp}.txt"), ReportWriter.Summary(_session!, _catalog!, _scan?.Skipped));
        // 検証ツール（DocVerifier）が「出力しなかったファイル」を読むための記録
        File.WriteAllText(Path.Combine(project.LogDirectory, $"report-{stamp}.json"), ReportWriter.Manifest(_session!, _scan?.Skipped, _scan?.InputRoot));
        if (KeepDecisionLog)
        {
            File.WriteAllText(Path.Combine(project.LogDirectory, $"decisions-{stamp}.txt"), ReportWriter.Decisions(_catalog!, _session!));
        }
    }

    [RelayCommand]
    private void Discard()
    {
        DiscardSession();
        ExportSummary = "書き出しを破棄しました。";
    }

    /// <summary>アプリの終了時に、確定していない書き出しを消す。</summary>
    public void DiscardUncommitted()
    {
        if (_session is { IsCommitted: false })
        {
            _session.Discard();
        }
    }

    private void DiscardSession()
    {
        if (_session is { IsCommitted: false })
        {
            _session.Discard();
        }

        _session = null;
        _comparison = null;
        ShowComparison(null);
        FindingRows.Clear();
        ExportedFiles.Clear();
        ExportSkipped.Clear();
        OnPropertyChanged(nameof(HasFindings));
        CommitCommand.NotifyCanExecuteChanged();
    }

    /// <summary>新たな検出を機密の一覧に加えて確認画面へ戻る（これまでの採用・除外・ダミーの変更は引き継ぐ）。</summary>
    [RelayCommand]
    private async Task AddFindingsToCatalogAsync()
    {
        if (_scan is null || _catalog is null || _session is null)
        {
            return;
        }

        var added = _session.Findings
            .Where(f => f.Kind == FindingKind.NewDetection && !f.Acknowledged)
            .Select(f => new DictionaryTerm(f.Value, f.Category))
            .ToList();
        if (added.Count == 0)
        {
            StatusText = "一覧に加える新たな検出はありません（確認済みのものは加えません）。";
            return;
        }

        _sessionTerms.AddRange(added);
        var previous = _catalog.Entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        var project = RequireProject();
        var scan = _scan;
        DiscardSession();

        await RunBusy("機密の一覧を作り直しています…", async () =>
        {
            var rebuilt = await Task.Run(() => CreateBuilder(project).Build(scan));
            foreach (var entry in rebuilt.Entries)
            {
                if (previous.TryGetValue(entry.Key, out var old))
                {
                    entry.Status = old.Status;
                    if (old.Dummy is not null)
                    {
                        rebuilt.TrySetDummy(entry, old.Dummy, out _);
                    }
                }
            }

            _catalog = rebuilt;
            ShowCatalog();
            FilterStatus = "新規のみ";
            StatusText = $"{added.Count} 件を機密の一覧に加えました。確認してからもう一度書き出してください。";
            SelectedTab = TabReview;
        });
    }

    [RelayCommand]
    private void ExcludeFindingFile(FindingRowViewModel? row)
    {
        row ??= SelectedFinding;
        if (row is null || _session is null)
        {
            return;
        }

        if (!Confirm($"「{row.OutputPath}」を出力から外しますか？", "出力から外す"))
        {
            return;
        }

        _session.ExcludeFile(row.OutputPath);
        ShowSession();
    }
}
