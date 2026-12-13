using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace KawarimiShiryo.App.ViewModels;

public enum StepState
{
    Todo,
    Current,
    Done,
}

/// <summary>画面上部の手順表示の1つ。</summary>
public sealed partial class StepChip(int number, string label) : ObservableObject
{
    public int Number { get; } = number;

    public string Label { get; } = label;

    public string Text => $"{Number}. {Label}";

    [ObservableProperty]
    private StepState _state;
}

/// <summary>
/// 「次にやること」の案内。今の状態（案件・スキャン・書き出し・確定）から次の操作を1つ決め、
/// 説明とボタンを画面上部に出す。
/// </summary>
public sealed partial class MainViewModel
{
    private static readonly HashSet<string> GuideTriggers =
    [
        nameof(CurrentProject), nameof(SelectedTab), nameof(IsBusy), nameof(StatusText),
        nameof(InputFolder), nameof(OutputFolder), nameof(FinalFolder),
    ];

    private Action? _guidePrimary;
    private Action? _guideSecondary;

    public ObservableCollection<StepChip> Steps { get; } =
    [
        new(1, "案件を選ぶ"),
        new(2, "スキャン"),
        new(3, "確認"),
        new(4, "書き出し・確定"),
        new(5, "LLM の回答を復元"),
    ];

    [ObservableProperty]
    private string _guideTitle = string.Empty;

    [ObservableProperty]
    private string _guideDetail = string.Empty;

    [ObservableProperty]
    private string? _guidePrimaryLabel;

    [ObservableProperty]
    private string? _guideSecondaryLabel;

    /// <summary>いま押すべき画面内のボタン（<see cref="GuideTargets"/>）。画面側で強調表示する。</summary>
    [ObservableProperty]
    private string? _guideTarget;

    [RelayCommand]
    private void GoToExport() => SelectedTab = TabExport;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && GuideTriggers.Contains(name))
        {
            UpdateGuide();
        }
    }

    [RelayCommand]
    private void GuidePrimary() => _guidePrimary?.Invoke();

    [RelayCommand]
    private void GuideSecondary() => _guideSecondary?.Invoke();

    private void UpdateGuide()
    {
        // 生成されたプロパティの初期化中にも呼ばれるので、未初期化の間は何もしない
        if (Steps is null || _services is null)
        {
            return;
        }

        int step;
        string title, detail;
        string? target = null;
        (string Label, Action Action)? primary = null, secondary = null;

        // ガイドは「どの画面へ行くか」だけを案内する。操作そのものは各画面のボタンで行い、
        // その画面にいるときは押すべきボタンを強調表示する（同じ意味のボタンを二重に置かない）
        if (CurrentProject is null)
        {
            step = 1;
            title = "まず案件を選ぶか、新しく作ってください";
            detail = "案件は取引先やプロジェクトごとの「置き換え設定のまとまり」です。辞書・除外リスト・元の値とダミーの対応表を案件ごとに保存します。";
            if (SelectedTab != TabProject)
            {
                primary = ("案件の画面へ", () => SelectedTab = TabProject);
            }
            else
            {
                detail += " 上のリストから選ぶか、「新しい案件名」に名前を入れて「案件を作る」を押します。";
            }
        }
        else if (_scan is null || _catalog is null)
        {
            step = 2;
            detail = "フォルダの中の Word・Excel・PowerPoint・テキスト・CSV から機密らしい値を探します。元のファイルは書き換えません。";
            if (SelectedTab != TabScan)
            {
                title = "置き換えたいファイルが入ったフォルダをスキャンしてください";
                primary = ("スキャンの画面へ", () => SelectedTab = TabScan);
            }
            else if (string.IsNullOrWhiteSpace(InputFolder))
            {
                title = "「参照…」で置き換えたいファイルが入ったフォルダを選んでください";
                target = GuideTargets.BrowseInput;
            }
            else
            {
                title = "「スキャン」を押してください";
                target = GuideTargets.Scan;
            }
        }
        else if (_session is null)
        {
            step = 3;
            detail = "「採用」にチェックがある値がダミーに置き換わります。置き換えたくない値はチェックを外します（次回からも除外されます）。足りない語は辞書に登録して再スキャンしてください。";
            if (SelectedTab == TabExport)
            {
                if (string.IsNullOrWhiteSpace(OutputFolder))
                {
                    title = "「参照…」で出力先のフォルダを選んでください";
                    target = GuideTargets.BrowseOutput;
                }
                else
                {
                    title = "「書き出して検証」を押してください";
                    target = GuideTargets.Export;
                }
                detail = "出力先の下に masked_日時 フォルダを作って書き出し、置き換え漏れがないかを確かめます。";
            }
            else if (SelectedTab != TabReview)
            {
                title = "見つかった値を確認して、書き出してください";
                primary = ("確認の画面へ", () => SelectedTab = TabReview);
            }
            else
            {
                title = "見つかった値を確認したら「書き出しの画面へ」を押してください";
                target = GuideTargets.GoExport;
            }
        }
        else if (!_session.IsCommitted && !_session.CanCommit)
        {
            step = 4;
            title = "検証で見つかったものを確認してください";
            detail = "置き換え漏れの可能性があります。機密なら「一覧に追加して確認へ戻る」、問題なければ「確認済み」にチェックします。すべて片付くと確定できます。";
            if (SelectedTab != TabExport)
            {
                primary = ("書き出しの画面へ", () => SelectedTab = TabExport);
            }
        }
        else if (!_session.IsCommitted)
        {
            step = 4;
            detail = "検証は通っています。確定すると出力フォルダ（masked_日時）に移り、元の値とダミーの対応を案件に保存します。";
            if (SelectedTab == TabExport)
            {
                title = "置換前後を見比べて、良ければ「確定」を押してください";
                target = GuideTargets.Commit;
            }
            else
            {
                title = "置換前後を見比べて、良ければ書き出しの画面で確定してください";
                primary = ("書き出しの画面へ", () => SelectedTab = TabExport);
                if (SelectedTab != TabCompare)
                {
                    secondary = ("置換前後の比較へ", () => SelectedTab = TabCompare);
                }
            }
        }
        else
        {
            step = 5;
            title = "出力フォルダのファイルを LLM に渡してください";
            detail = "書き出しの画面の「出力フォルダを開く」で出力先を開けます。LLM の回答にダミー（Person_001 など）が含まれていたら、「復元」の画面に貼り付けると元の値に戻せます。";
            primary = SelectedTab == TabRestore ? null : ("復元の画面へ", () => SelectedTab = TabRestore);
        }

        // 案件の画面を見ている間は、ガイドも「案件」の段にいる。進み具合（✓）はそのまま残し、
        // 次の画面へ進むボタンだけを出す
        var viewStep = step;
        if (CurrentProject is { } project && SelectedTab == TabProject)
        {
            viewStep = 1;
            target = null;
            if (step == 2)
            {
                title = $"案件「{project.Name}」を開きました。準備ができたらスキャンへ進んでください";
                detail = "必ず置き換えたい語（社名・製品名など）があれば、下の辞書に登録しておくと確実です。";
            }
            else
            {
                title = $"案件「{project.Name}」を開いています";
                detail = "辞書や除外リストを変えたときは、スキャンからやり直すと反映されます。";
            }
        }

        if (IsBusy)
        {
            primary = null;
            secondary = null;
        }

        GuideTarget = IsBusy ? null : target;
        GuideTitle = title;
        GuideDetail = detail;
        GuidePrimaryLabel = primary?.Label;
        GuideSecondaryLabel = secondary?.Label;
        _guidePrimary = primary?.Action;
        _guideSecondary = secondary?.Action;

        foreach (var chip in Steps)
        {
            chip.State = chip.Number == viewStep ? StepState.Current : chip.Number < step ? StepState.Done : StepState.Todo;
        }
    }
}

/// <summary>ガイドが強調表示する画面内のボタンの名前。XAML の views:GuideHighlight.Key と合わせる。</summary>
public static class GuideTargets
{
    public const string BrowseInput = "BrowseInput";
    public const string Scan = "Scan";
    public const string GoExport = "GoExport";
    public const string BrowseOutput = "BrowseOutput";
    public const string Export = "Export";
    public const string Commit = "Commit";
}
