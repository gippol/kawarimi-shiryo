using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using KawarimiShiryo.Core;
using KawarimiShiryo.Core.Projects;

namespace KawarimiShiryo.App.ViewModels;

/// <summary>
/// 画面の流れ: 1 案件 → 2 入力フォルダとスキャン → 3 機密の一覧の確認 → 4 書き出しと検証（比較） → (外部の LLM) → 5 復元。
/// 画面ごとの処理は partial クラスの別ファイルに分けている。
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    public const int TabProject = 0;
    public const int TabScan = 1;
    public const int TabReview = 2;
    public const int TabExport = 3;
    public const int TabCompare = 4;
    public const int TabRestore = 5;
    public const int TabDiagnostics = 6;

    private readonly AppServices _services;

    public MainViewModel(AppServices services)
    {
        _services = services;
        InputFolder = services.Settings.LastInputFolder ?? string.Empty;
        OutputFolder = services.Settings.LastOutputFolder ?? string.Empty;
        KeepDecisionLog = services.Settings.KeepDecisionLog;
        UseNer = services.Settings.UseNer;
        _ = RefreshNerStatusAsync();

        RefreshProjects();
        if (services.Settings.LastProject is { } last && Projects.Contains(last))
        {
            SelectedProjectName = last;
        }

        if (services.MigrationNote is { } note)
        {
            StatusText = note;
        }

        RunDiagnostics();
        if (DiagnosticItems.Any(d => d.Status == Core.Diagnostics.CheckStatus.Error))
        {
            StatusText = "自己診断でエラーがあります。「診断」を確認してください。";
        }
    }

    [ObservableProperty]
    private int _selectedTab;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(ExportCommand), nameof(CommitCommand), nameof(RestoreFolderCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private string _statusText = "案件を選んでください。";

    public string Title => CurrentProject is null ? AppIdentity.Name : $"{AppIdentity.Name} － {CurrentProject.Name}";

    public string? PickFolder(string title, string? initial)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial))
        {
            dialog.InitialDirectory = initial;
        }

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    [RelayCommand]
    private static void OpenFolder(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            info.ArgumentList.Add(path);
            Process.Start(info);
        }
    }

    private static void ShowError(string title, Exception ex) =>
        MessageBox.Show(ErrorText.Describe(ex), title, MessageBoxButton.OK, MessageBoxImage.Warning);

    private static bool Confirm(string message, string title) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private async Task RunBusy(string status, Func<Task> action)
    {
        IsBusy = true;
        StatusText = status;
        ProgressValue = 0;
        try
        {
            await action();
        }
        finally
        {
            IsBusy = false;
            ProgressValue = 0;
        }
    }

    /// <summary>NER の読み込みが終わったら、診断とスキャン画面の表示を更新する。</summary>
    private async Task RefreshNerStatusAsync()
    {
        await _services.Ner.GetEngineAsync();
        OnPropertyChanged(nameof(NerStatus));
        RunDiagnostics();
    }

    private Project RequireProject() =>
        CurrentProject ?? throw new InvalidOperationException("先に案件を選んでください。");
}
