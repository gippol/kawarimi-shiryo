using CommunityToolkit.Mvvm.ComponentModel;
using KawarimiShiryo.Core.Catalog;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Export;

namespace KawarimiShiryo.App.ViewModels;

/// <summary>確認画面の1行（機密の一覧の1つの値）。</summary>
public sealed class EntryRowViewModel(SecretEntry entry, MainViewModel owner) : ObservableObject
{
    public SecretEntry Entry { get; } = entry;

    public bool IsAccepted
    {
        get => Entry.Status == EntryStatus.Accepted;
        set
        {
            if (value == IsAccepted)
            {
                return;
            }

            owner.SetEntryStatus(this, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(Dummy));
        }
    }

    public string Display => Entry.Display;

    public string CategoryName => Entry.CategoryName;

    public int Count => Entry.Occurrences.Count;

    public int FileCount => Entry.FileCount;

    public string Summary => Entry.Summary;

    public string Detectors => Entry.DetectorNames;

    public string Reason => Entry.ReasonText;

    public string NewMark => Entry.IsNew ? "新規" : string.Empty;

    public string Spread => Entry.Propagate ? "全体" : "見つかった場所のみ";

    public string Dummy
    {
        get => Entry.Dummy ?? string.Empty;
        set
        {
            if (value == Entry.Dummy)
            {
                return;
            }

            owner.TrySetDummy(this, value);
            OnPropertyChanged();
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsAccepted));
        OnPropertyChanged(nameof(Dummy));
    }
}

public sealed class FindingRowViewModel(VerificationFinding finding, MainViewModel owner) : ObservableObject
{
    public VerificationFinding Finding { get; } = finding;

    public bool Acknowledged
    {
        get => Finding.Acknowledged;
        set
        {
            if (value == Finding.Acknowledged)
            {
                return;
            }

            Finding.Acknowledged = value;
            OnPropertyChanged();
            owner.OnFindingAcknowledgedChanged();
        }
    }

    public string KindText => Finding.KindText;

    public string OutputPath => Finding.OutputPath;

    public string Location => Finding.Location;

    public string Value => Finding.Value;

    public string CategoryName => Finding.CategoryName;

    public string Detail => Finding.Detail;
}

public sealed partial class DictionaryRowViewModel : ObservableObject
{
    [ObservableProperty]
    private string _value = string.Empty;

    [ObservableProperty]
    private string _category = SecretCategory.Company;

    [ObservableProperty]
    private string? _dummy;

    public static IReadOnlyList<CategoryChoice> Categories { get; } =
        SecretCategory.DictionaryChoices.Select(c => new CategoryChoice(c, SecretCategory.DisplayName(c))).ToList();

    public DictionaryTerm ToTerm() => new(Value.Trim(), Category, string.IsNullOrWhiteSpace(Dummy) ? null : Dummy.Trim());
}

public sealed record CategoryChoice(string Id, string Name);
