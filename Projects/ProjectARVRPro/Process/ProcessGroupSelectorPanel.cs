using System.Windows;
using System.Windows.Controls;

namespace ProjectARVRPro.Process;

/// <summary>宽度足够时平铺全部流程组，放不下时只显示下拉选择器。</summary>
internal sealed class ProcessGroupSelectorPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count != 2) return default;

        UIElement cards = InternalChildren[0];
        var picker = (FrameworkElement)InternalChildren[1];
        // Hidden 保留卡片的自然宽度，增删、改名、缩放后仍能判断是否放得下。
        cards.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        bool showCards = cards.DesiredSize.Width <= availableSize.Width;
        cards.Visibility = showCards ? Visibility.Visible : Visibility.Hidden;
        picker.Visibility = showCards ? Visibility.Collapsed : Visibility.Visible;
        if (showCards) return cards.DesiredSize;

        double width = Math.Min(availableSize.Width, picker.MaxWidth);
        picker.Measure(new Size(width, availableSize.Height));
        return new Size(width, picker.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in InternalChildren)
            if (child.Visibility == Visibility.Visible)
                child.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
