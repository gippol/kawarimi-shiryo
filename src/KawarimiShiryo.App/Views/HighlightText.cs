using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using KawarimiShiryo.Core.Detection;
using KawarimiShiryo.Core.Export;

namespace KawarimiShiryo.App.Views;

/// <summary>TextBlock に比較の片を並べ、変わった部分に背景色を付ける添付プロパティ。</summary>
public static class HighlightText
{
    // 半透明にして、ライト・ダークのどちらのテーマでも文字が読めるようにする
    private static readonly Brush RemovedBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0xE8, 0x48, 0x48)));
    private static readonly Brush AddedBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0x3C, 0xB3, 0x71)));

    public static readonly DependencyProperty PiecesProperty = DependencyProperty.RegisterAttached(
        "Pieces", typeof(IReadOnlyList<ComparePiece>), typeof(HighlightText), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty IsAfterProperty = DependencyProperty.RegisterAttached(
        "IsAfter", typeof(bool), typeof(HighlightText), new PropertyMetadata(false, OnChanged));

    public static IReadOnlyList<ComparePiece>? GetPieces(DependencyObject o) => (IReadOnlyList<ComparePiece>?)o.GetValue(PiecesProperty);

    public static void SetPieces(DependencyObject o, IReadOnlyList<ComparePiece>? value) => o.SetValue(PiecesProperty, value);

    public static bool GetIsAfter(DependencyObject o) => (bool)o.GetValue(IsAfterProperty);

    public static void SetIsAfter(DependencyObject o, bool value) => o.SetValue(IsAfterProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block)
        {
            return;
        }

        block.Inlines.Clear();
        var brush = GetIsAfter(block) ? AddedBrush : RemovedBrush;
        foreach (var piece in GetPieces(block) ?? [])
        {
            var run = new Run(piece.Text);
            if (piece.IsChanged)
            {
                run.Background = brush;
                run.FontWeight = FontWeights.SemiBold;
                if (piece.Category is { } category)
                {
                    run.ToolTip = SecretCategory.DisplayName(category);
                }
            }

            block.Inlines.Add(run);
        }
    }

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
