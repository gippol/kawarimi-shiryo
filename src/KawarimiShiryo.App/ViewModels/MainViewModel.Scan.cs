using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Detection.Ner;
using KawarimiShiryo.Core.Extraction;

namespace KawarimiShiryo.App.ViewModels;

/// <summary>2. 入力フォルダとスキャン（抽出と検出）、3. 機密の一覧の確認。</summary>
public sealed partial class MainViewModel
{
    private ScanResult? _scan;
    private SecretCatalog? _catalog;

    /// <summary>検証で新たに見つかり「一覧に追加」した値（この作業の間だけ辞書と同じ扱いにする）。</summary>
    private readonly List<DictionaryTerm> _sessionTerms = [];

    public ObservableCollection<SkippedFile> SkippedFiles { get; } = [];

    public ObservableCollection<EntryRowViewModel> EntryRows { get; } = [];

    public ObservableCollection<Occurrence> SelectedOccurrences { get; } = [];

    public IReadOnlyList<CategoryChoice> CategoryFilterChoices { get; } =
        new[] { new CategoryChoice(string.Empty, "すべての種類") }
            .Concat(SecretCategory.All.Select(c => new CategoryChoice(c, SecretCategory.DisplayName(c))).OrderBy(c => c.Name))
            .ToList();

    public IReadOnlyList<string> StatusFilterChoices { get; } = ["すべて", "採用のみ", "除外のみ", "新規のみ", "NER の推定のみ"];

    /// <summary>スキャンで使った NER の検出器（書き出し時の検証でも同じものを使う）。</summary>
    private NerDetector? _nerDetector;

    [ObservableProperty]
    private bool _useNer;

    public string NerStatus => _services.Ner.Status;

    partial void OnUseNerChanged(bool value)
    {
        _services.Settings.UseNer = value;
        _services.SaveSettings();
    }

    [ObservableProperty]
    private string _inputFolder = string.Empty;

    [ObservableProperty]
    private string _scanSummary = "まだスキャンしていません。";

    [ObservableProperty]
    private string _reviewSummary = string.Empty;

    [ObservableProperty]
    private string _filterText = string.Empty;

    [ObservableProperty]
    private string _filterCategory = string.Empty;

    [ObservableProperty]
    private string _filterStatus = "すべて";

    [ObservableProperty]
    private EntryRowViewModel? _selectedEntry;

    [ObservableProperty]
    private string _dummyError = string.Empty;

    public ICollectionView EntriesView => CollectionViewSource.GetDefaultView(EntryRows);

    public bool HasCatalog => _catalog is not null;

    partial void OnFilterTextChanged(string value) => EntriesView.Refresh();

    partial void OnFilterCategoryChanged(string value) => EntriesView.Refresh();

    partial void OnFilterStatusChanged(string value) => EntriesView.Refresh();

    partial void OnSelectedEntryChanged(EntryRowViewModel? value)
    {
        SelectedOccurrences.Clear();
        foreach (var o in value?.Entry.Occurrences ?? [])
        {
            SelectedOccurrences.Add(o);
        }
    }

    private bool FilterEntry(object item)
    {
        if (item is not EntryRowViewModel row)
        {
            return false;
        }

        if (FilterText.Length > 0 &&
            !row.Display.Contains(FilterText, StringComparison.OrdinalIgnoreCase) &&
            !row.Dummy.Contains(FilterText, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (FilterCategory.Length > 0 && row.Entry.Category != FilterCategory)
        {
            return false;
        }

        return FilterStatus switch
        {
            "採用のみ" => row.IsAccepted,
            "除外のみ" => !row.IsAccepted,
            "新規のみ" => row.Entry.IsNew,
            "NER の推定のみ" => row.Entry.Detectors.All(d => d is DetectorIds.Ner or DetectorIds.Propagation),
            _ => true,
        };
    }

    [RelayCommand]
    private void BrowseInput()
    {
        if (PickFolder("入力フォルダを選択", InputFolder) is { } path)
        {
            InputFolder = path;
        }
    }

    private bool CanScan() => !IsBusy && HasProject;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        var project = RequireProject();
        if (string.IsNullOrWhiteSpace(InputFolder))
        {
            StatusText = "入力フォルダを選んでください。";
            return;
        }

        _services.Settings.LastInputFolder = InputFolder;
        _services.SaveSettings();
        DiscardSession();
        _sessionTerms.Clear();

        await RunBusy("スキャンしています…", async () =>
        {
            try
            {
                var progress = new Progress<ScanProgress>(p =>
                {
                    ProgressValue = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
                    StatusText = $"スキャン中 {p.Done}/{p.Total}: {p.CurrentFile}";
                });
                var input = InputFolder;
                _nerDetector = null;
                if (UseNer)
                {
                    StatusText = "NER のモデルを読み込んでいます…";
                    if (await _services.Ner.GetEngineAsync() is { } engine)
                    {
                        _nerDetector = new NerDetector(engine, _services.Rules.HeaderWords);
                    }

                    OnPropertyChanged(nameof(NerStatus));
                }

                _scan = await Task.Run(() => _services.Scanner.Scan(input, progress));
                StatusText = _nerDetector is null ? "検出しています…" : "検出しています（NER の推定を含むため少し時間がかかります）…";
                _catalog = await Task.Run(() => CreateBuilder(project).Build(_scan));
                ShowCatalog();

                SkippedFiles.Clear();
                foreach (var s in _scan.Skipped)
                {
                    SkippedFiles.Add(s);
                }

                ScanSummary = $"{_scan.Files.Count} ファイルを読み込み、テキスト片 {_scan.AllSegments.Count()} 件から {_catalog.Entries.Count} 種類の値を見つけました。" +
                              (_scan.Skipped.Count > 0 ? $" 出力しないファイル: {_scan.Skipped.Count} 件（下の一覧）。" : string.Empty) +
                              (_nerDetector is { Failures: > 0 } ner ? $" NER が失敗したテキスト片: {ner.Failures} 件（人名・社名の推定が抜けている可能性があります）。" : string.Empty);
                StatusText = "スキャンが終わりました。「確認」で機密の一覧を確認してください。";
                SelectedTab = TabReview;
            }
            catch (Exception ex)
            {
                ShowError("スキャンできませんでした", ex);
                StatusText = "スキャンできませんでした。";
            }
        });
    }

    private CatalogBuilder CreateBuilder(Core.Projects.Project project) => new()
    {
        Rules = _services.Rules,
        Dictionary = project.Dictionary.Concat(_sessionTerms).ToList(),
        Exclusions = project.Exclusions,
        Mapping = project.Mapping,
        ExtraDetectors = _nerDetector is null ? [] : [_nerDetector],
    };

    private void ShowCatalog()
    {
        EntryRows.Clear();
        foreach (var e in _catalog?.Entries ?? [])
        {
            EntryRows.Add(new EntryRowViewModel(e, this));
        }

        EntriesView.Filter = FilterEntry;
        EntriesView.Refresh();
        UpdateReviewSummary();
        OnPropertyChanged(nameof(HasCatalog));
        ExportCommand.NotifyCanExecuteChanged();
    }

    private void ResetScan()
    {
        DiscardSession();
        _scan = null;
        _catalog = null;
        _sessionTerms.Clear();
        EntryRows.Clear();
        SkippedFiles.Clear();
        ScanSummary = "まだスキャンしていません。";
        ReviewSummary = string.Empty;
        OnPropertyChanged(nameof(HasCatalog));
    }

    private void UpdateReviewSummary()
    {
        if (_catalog is null)
        {
            ReviewSummary = string.Empty;
            return;
        }

        var accepted = _catalog.Entries.Count(e => e.Status == EntryStatus.Accepted);
        ReviewSummary = $"{_catalog.Entries.Count} 種類（採用 {accepted}・除外 {_catalog.Entries.Count - accepted}・新規 {_catalog.Entries.Count(e => e.IsNew)}）。" +
                        "チェックを外した値は置換せず、案件の除外リストに残して次回も使います。";
    }

    internal void SetEntryStatus(EntryRowViewModel row, bool accepted)
    {
        var project = RequireProject();
        row.Entry.Status = accepted ? EntryStatus.Accepted : EntryStatus.Excluded;
        if (accepted)
        {
            project.Exclusions.Remove(row.Entry.Key);
            ExclusionRows.Remove(row.Entry.Key);
            _catalog?.EnsureDummies();
        }
        else if (project.Exclusions.Add(row.Entry.Key))
        {
            ExclusionRows.Add(row.Entry.Key);
        }

        _services.Projects.SaveExclusions(project);
        DiscardSession();
        UpdateReviewSummary();
    }

    internal void TrySetDummy(EntryRowViewModel row, string dummy)
    {
        if (_catalog is null)
        {
            return;
        }

        if (_catalog.TrySetDummy(row.Entry, dummy, out var error))
        {
            DummyError = string.Empty;
            DiscardSession();
        }
        else
        {
            DummyError = error ?? string.Empty;
        }
    }

    [RelayCommand]
    private void AcceptFiltered() => SetFiltered(true);

    [RelayCommand]
    private void ExcludeFiltered() => SetFiltered(false);

    private void SetFiltered(bool accepted)
    {
        foreach (var row in EntriesView.OfType<EntryRowViewModel>().ToList())
        {
            row.IsAccepted = accepted;
        }

        EntriesView.Refresh();
    }

    /// <summary>選んだ値を案件の辞書に登録する（表記ゆれも含めて次回から必ず拾う）。</summary>
    [RelayCommand]
    private void AddSelectedToDictionary()
    {
        if (SelectedEntry is null || CurrentProject is null)
        {
            return;
        }

        var value = SelectedEntry.Display;
        if (DictionaryRows.Any(r => Core.Text.TextNormalizer.ToKey(r.Value) == SelectedEntry.Entry.Key))
        {
            StatusText = $"「{value}」は辞書に登録済みです。";
            return;
        }

        var category = SecretCategory.DictionaryChoices.Contains(SelectedEntry.Entry.Category) ? SelectedEntry.Entry.Category : SecretCategory.Term;
        DictionaryRows.Add(new DictionaryRowViewModel { Value = value, Category = category });
        SaveDictionary();
    }
}
