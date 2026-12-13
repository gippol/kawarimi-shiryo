using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KawarimiShiryo.Core.Export;
using KawarimiShiryo.Core.Text;

namespace KawarimiShiryo.App.ViewModels;

/// <summary>置換前と置換後の比較。書き出した出力を読み直して、入力と同じ位置どうしを並べる。</summary>
public sealed partial class MainViewModel
{
    private ICollectionView? _compareView;

    public ObservableCollection<FileComparison> CompareFiles { get; } = [];

    public ObservableCollection<CompareRow> CompareRows { get; } = [];

    public ICollectionView CompareView => _compareView ??= CreateCompareView();

    [ObservableProperty]
    private FileComparison? _selectedCompareFile;

    [ObservableProperty]
    private bool _showUnchangedRows;

    [ObservableProperty]
    private string _compareFilterText = string.Empty;

    [ObservableProperty]
    private string _compareSummary = "書き出すと、ここで置換前と置換後を見比べられます。";

    public bool HasComparison => CompareFiles.Count > 0;

    partial void OnSelectedCompareFileChanged(FileComparison? value)
    {
        CompareRows.Clear();
        foreach (var row in value?.Rows ?? [])
        {
            CompareRows.Add(row);
        }

        CompareView.Refresh();
    }

    partial void OnShowUnchangedRowsChanged(bool value) => CompareView.Refresh();

    partial void OnCompareFilterTextChanged(string value) => CompareView.Refresh();

    private ICollectionView CreateCompareView()
    {
        var view = CollectionViewSource.GetDefaultView(CompareRows);
        view.Filter = o =>
        {
            if (o is not CompareRow row || (!ShowUnchangedRows && !row.IsChanged))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(CompareFilterText))
            {
                return true;
            }

            var key = TextNormalizer.ToKey(CompareFilterText.Trim());
            return TextNormalizer.ToKey(row.Before).Contains(key, StringComparison.Ordinal) ||
                   TextNormalizer.ToKey(row.After).Contains(key, StringComparison.Ordinal) ||
                   row.Location.Contains(CompareFilterText.Trim(), StringComparison.OrdinalIgnoreCase);
        };
        return view;
    }

    private void ShowComparison(IReadOnlyList<FileComparison>? files)
    {
        var previous = SelectedCompareFile?.SourcePath;
        CompareFiles.Clear();
        foreach (var f in files ?? [])
        {
            CompareFiles.Add(f);
        }

        SelectedCompareFile = CompareFiles.FirstOrDefault(f => f.SourcePath == previous) ?? CompareFiles.FirstOrDefault();
        var changed = CompareFiles.Sum(f => f.ChangedCount);
        CompareSummary = CompareFiles.Count == 0
            ? "書き出すと、ここで置換前と置換後を見比べられます。"
            : $"{CompareFiles.Count} ファイル、{changed} か所が置き換わっています。書き出した出力を読み直して並べています。";
        OnPropertyChanged(nameof(HasComparison));
        ShowCompareCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasComparison))]
    private void ShowCompare() => SelectedTab = TabCompare;
}
