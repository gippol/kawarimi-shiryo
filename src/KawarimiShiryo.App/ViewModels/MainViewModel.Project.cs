using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KawarimiShiryo.Core.Projects;

namespace KawarimiShiryo.App.ViewModels;

/// <summary>1. 案件（辞書・除外リスト・マッピングが切り替わる）。</summary>
public sealed partial class MainViewModel
{
    public ObservableCollection<string> Projects { get; } = [];

    public ObservableCollection<DictionaryRowViewModel> DictionaryRows { get; } = [];

    public ObservableCollection<string> ExclusionRows { get; } = [];

    [ObservableProperty]
    private string? _selectedProjectName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(HasProject), nameof(IsProjectMissing), nameof(MappingSummary))]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(SaveDictionaryCommand), nameof(AddDictionaryRowCommand), nameof(RemoveExclusionCommand), nameof(RestoreTextCommand), nameof(RestoreFolderCommand))]
    private Project? _currentProject;

    [ObservableProperty]
    private string _newProjectName = string.Empty;

    [ObservableProperty]
    private string _dictionaryWarnings = string.Empty;

    [ObservableProperty]
    private string? _selectedExclusion;

    public bool HasProject => CurrentProject is not null;

    public bool IsProjectMissing => CurrentProject is null;

    public string MappingSummary => CurrentProject is null
        ? string.Empty
        : $"マッピング: {CurrentProject.Mapping.Entries.Count} 件（DPAPI で暗号化して {CurrentProject.Directory} に保存）";

    private void RefreshProjects()
    {
        Projects.Clear();
        foreach (var name in _services.Projects.List())
        {
            Projects.Add(name);
        }
    }

    partial void OnSelectedProjectNameChanged(string? value)
    {
        if (value is null)
        {
            return;
        }

        try
        {
            var project = _services.Projects.Open(value);
            ProjectStore.PurgeOldLogs(project, TimeSpan.FromDays(_services.Settings.DecisionLogRetentionDays));
            CurrentProject = project;
            _services.Settings.LastProject = value;
            _services.SaveSettings();
            LoadProjectLists();
            ResetScan();
            StatusText = $"案件「{value}」を開きました。入力フォルダを選んでスキャンしてください。";
        }
        catch (Exception ex)
        {
            CurrentProject = null;
            ShowError("案件を開けませんでした", ex);
        }
    }

    private void LoadProjectLists()
    {
        DictionaryRows.Clear();
        ExclusionRows.Clear();
        if (CurrentProject is null)
        {
            return;
        }

        foreach (var t in CurrentProject.Dictionary)
        {
            DictionaryRows.Add(new DictionaryRowViewModel { Value = t.Value, Category = t.Category, Dummy = t.Dummy });
        }

        foreach (var key in CurrentProject.Exclusions.Order(StringComparer.Ordinal))
        {
            ExclusionRows.Add(key);
        }

        DictionaryWarnings = string.Join(Environment.NewLine, CurrentProject.ValidateDictionary());
        OnPropertyChanged(nameof(MappingSummary));
    }

    [RelayCommand]
    private void CreateProject()
    {
        try
        {
            var project = _services.Projects.Create(NewProjectName);
            RefreshProjects();
            NewProjectName = string.Empty;
            SelectedProjectName = project.Name;
        }
        catch (Exception ex)
        {
            ShowError("案件を作れませんでした", ex);
        }
    }

    [RelayCommand(CanExecute = nameof(HasProject))]
    private void AddDictionaryRow() => DictionaryRows.Add(new DictionaryRowViewModel());

    [RelayCommand]
    private void RemoveDictionaryRow(DictionaryRowViewModel? row)
    {
        if (row is not null)
        {
            DictionaryRows.Remove(row);
        }
    }

    [RelayCommand(CanExecute = nameof(HasProject))]
    private void SaveDictionary()
    {
        var project = RequireProject();
        var terms = DictionaryRows.Where(r => !string.IsNullOrWhiteSpace(r.Value)).Select(r => r.ToTerm()).ToList();
        var warnings = Project.ValidateTerms(terms);
        DictionaryWarnings = string.Join(Environment.NewLine, warnings);
        if (warnings.Any(w => w.Contains("1つのダミーには1つの値")))
        {
            StatusText = "辞書を保存できません（同じダミーが複数の値に割り当てられています）。";
            return;
        }

        project.Dictionary = terms;
        _services.Projects.SaveDictionary(project);
        StatusText = $"辞書を保存しました（{terms.Count} 語）。反映するにはもう一度スキャンしてください。";
    }

    [RelayCommand(CanExecute = nameof(HasProject))]
    private void RemoveExclusion(string? key)
    {
        if (key is null || CurrentProject is null)
        {
            return;
        }

        CurrentProject.Exclusions.Remove(key);
        _services.Projects.SaveExclusions(CurrentProject);
        ExclusionRows.Remove(key);
        var row = EntryRows.FirstOrDefault(r => r.Entry.Key == key);
        if (row is not null)
        {
            row.IsAccepted = true;
        }
    }
}
