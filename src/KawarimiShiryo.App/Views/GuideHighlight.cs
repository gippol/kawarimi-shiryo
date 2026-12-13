using System.Windows;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace KawarimiShiryo.App.Views;

/// <summary>
/// ガイド（次にやること）が指しているボタンを枠で強調する添付プロパティ。
/// <c>views:GuideHighlight.Key="Scan"</c> のように付け、DataContext の GuideTarget と一致したときに枠を出す。
/// </summary>
public static class GuideHighlight
{
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key", typeof(string), typeof(GuideHighlight), new PropertyMetadata(null, OnKeyChanged));

    private static readonly DependencyProperty CurrentProperty = DependencyProperty.RegisterAttached(
        "Current", typeof(string), typeof(GuideHighlight), new PropertyMetadata(null, (d, _) => Update(d)));

    private static readonly DependencyProperty AdornerProperty = DependencyProperty.RegisterAttached(
        "Adorner", typeof(HighlightAdorner), typeof(GuideHighlight), new PropertyMetadata(null));

    public static string? GetKey(DependencyObject element) => (string?)element.GetValue(KeyProperty);

    public static void SetKey(DependencyObject element, string? value) => element.SetValue(KeyProperty, value);

    private static void OnKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        if (e.OldValue is null)
        {
            BindingOperations.SetBinding(element, CurrentProperty, new Binding("GuideTarget"));
            // タブを切り替えると要素が外れて付き直すので、そのたびに枠を付け直す
            element.Loaded += (_, _) => Update(element);
            element.Unloaded += (_, _) => Remove(element);
            element.IsVisibleChanged += (_, _) => Update(element);
        }

        Update(element);
    }

    private static void Update(DependencyObject d)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        var key = GetKey(element);
        var on = key is not null && key == (string?)element.GetValue(CurrentProperty) && element.IsLoaded && element.IsVisible;
        var current = (HighlightAdorner?)element.GetValue(AdornerProperty);
        if (on == (current is not null))
        {
            return;
        }

        if (!on)
        {
            Remove(element);
            return;
        }

        if (AdornerLayer.GetAdornerLayer(element) is not { } layer)
        {
            return;
        }

        var adorner = new HighlightAdorner(element);
        layer.Add(adorner);
        element.SetValue(AdornerProperty, adorner);
        // 気付きやすいように数回だけ点滅させ、その後は枠を残す
        adorner.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(450))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(3),
        });
    }

    private static void Remove(FrameworkElement element)
    {
        if (element.GetValue(AdornerProperty) is HighlightAdorner adorner)
        {
            AdornerLayer.GetAdornerLayer(element)?.Remove(adorner);
            element.ClearValue(AdornerProperty);
        }
    }

    private sealed class HighlightAdorner : Adorner
    {
        public HighlightAdorner(UIElement adornedElement)
            : base(adornedElement)
        {
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var brush = (AdornedElement as FrameworkElement)?.TryFindResource("AccentFillColorDefaultBrush") as Brush
                        ?? SystemColors.HighlightBrush;
            var rect = new Rect(AdornedElement.RenderSize);
            rect.Inflate(4, 4);
            drawingContext.DrawRoundedRectangle(null, new Pen(brush, 2.5), rect, 7, 7);
        }
    }
}
