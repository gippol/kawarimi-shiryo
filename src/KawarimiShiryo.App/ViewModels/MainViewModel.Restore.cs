using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KawarimiShiryo.Core.Extraction;
using KawarimiShiryo.Core.Restore;

namespace KawarimiShiryo.App.ViewModels;

/// <summary>5. LLM の回答（貼り付け・ファイル）を元の値に戻す。</summary>
public sealed partial class MainViewModel
{
    public ObservableCollection<UnresolvedDummy> UnresolvedRows { get; } = [];

    public ObservableCollection<SkippedFile> RestoreSkipped { get; } = [];

    [ObservableProperty]
    private string _restoreInputText = string.Empty;

    [ObservableProperty]
    private string _restoreOutputText = string.Empty;

    [ObservableProperty]
    private string _restoreInputFolder = string.Empty;

    [ObservableProperty]
    private string _restoreOutputFolder = string.Empty;

    [ObservableProperty]
    private string _restoreSummary = "LLM の回答を貼り付けるか、戻ってきたファイルのフォルダを指定してください。";

    [ObservableProperty]
    private string? _restoredFolder;

    private Restorer CreateRestorer()
    {
        var project = RequireProject();
        if (project.Mapping.Entries.Count == 0)
        {
            throw new InvalidOperationException("この案件にはまだマッピングがありません（書き出しを確定すると作られます）。");
        }

        return new Restorer(project.Mapping);
    }

    [RelayCommand(CanExecute = nameof(HasProject))]
    private void RestoreText()
    {
        try
        {
            var result = CreateRestorer().RestoreText(RestoreInputText);
            RestoreOutputText = result.Text;
            ShowUnresolved(result.Unresolved, []);
            RestoreSummary = $"{result.Replaced} か所を元に戻しました。" +
                             (result.Unresolved.Count > 0 ? $" 元に戻せなかったダミー: {result.Unresolved.Count} 件（下の一覧）。" : string.Empty);
        }
        catch (Exception ex)
        {
            ShowError("復元できませんでした", ex);
        }
    }

    [RelayCommand]
    private void CopyRestored()
    {
        if (RestoreOutputText.Length > 0)
        {
            Clipboard.SetText(RestoreOutputText);
            StatusText = "復元した文章をコピーしました。";
        }
    }

    [RelayCommand]
    private void BrowseRestoreInput()
    {
        if (PickFolder("LLM から戻ってきたファイルのフォルダ", RestoreInputFolder) is { } path)
        {
            RestoreInputFolder = path;
        }
    }

    [RelayCommand]
    private void BrowseRestoreOutput()
    {
        if (PickFolder("復元したファイルの出力先", RestoreOutputFolder) is { } path)
        {
            RestoreOutputFolder = path;
        }
    }

    private bool CanRestoreFolder() => !IsBusy && HasProject;

    [RelayCommand(CanExecute = nameof(CanRestoreFolder))]
    private async Task RestoreFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(RestoreInputFolder) || string.IsNullOrWhiteSpace(RestoreOutputFolder))
        {
            StatusText = "復元する入力フォルダと出力先を選んでください。";
            return;
        }

        await RunBusy("復元しています…", async () =>
        {
            try
            {
                var restorer = CreateRestorer();
                var (input, output) = (RestoreInputFolder, RestoreOutputFolder);
                var result = await Task.Run(() => restorer.RestoreFolder(input, output, _services.Scanner));
                RestoredFolder = result.OutputDirectory;
                ShowUnresolved(result.Unresolved, result.Skipped);
                RestoreSummary = $"{result.FileCount} ファイル・{result.Replaced} か所を元に戻しました: {result.OutputDirectory}" +
                                 (result.Unresolved.Count > 0 ? $"。元に戻せなかったダミー: {result.Unresolved.Count} 件" : string.Empty);
                StatusText = "復元しました。";
            }
            catch (Exception ex)
            {
                ShowError("復元できませんでした", ex);
            }
        });
    }

    private void ShowUnresolved(IEnumerable<UnresolvedDummy> unresolved, IEnumerable<SkippedFile> skipped)
    {
        UnresolvedRows.Clear();
        foreach (var u in unresolved)
        {
            UnresolvedRows.Add(u);
        }

        RestoreSkipped.Clear();
        foreach (var s in skipped)
        {
            RestoreSkipped.Add(s);
        }
    }
}
