using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.FlowProcessing.Diagnostics;

/// <summary>Keep both panes mounted when switching between columns and a single tabbed workspace.</summary>
internal sealed class FlowAnalysisPanes : Control
{
    public const double DividerWidth = 21;

    public static readonly DependencyProperty PrimaryProperty = DependencyProperty.Register(
        nameof(Primary), typeof(UIElement), typeof(FlowAnalysisPanes));
    public static readonly DependencyProperty SecondaryProperty = DependencyProperty.Register(
        nameof(Secondary), typeof(UIElement), typeof(FlowAnalysisPanes));
    public static readonly DependencyProperty PrimaryTitleProperty = DependencyProperty.Register(
        nameof(PrimaryTitle), typeof(string), typeof(FlowAnalysisPanes));
    public static readonly DependencyProperty SecondaryTitleProperty = DependencyProperty.Register(
        nameof(SecondaryTitle), typeof(string), typeof(FlowAnalysisPanes));
    public static readonly DependencyProperty PrimaryMinWidthProperty = DependencyProperty.Register(
        nameof(PrimaryMinWidth), typeof(double), typeof(FlowAnalysisPanes),
        new FrameworkPropertyMetadata(300d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty SecondaryMinWidthProperty = DependencyProperty.Register(
        nameof(SecondaryMinWidth), typeof(double), typeof(FlowAnalysisPanes),
        new FrameworkPropertyMetadata(300d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty SecondaryWidthProperty = DependencyProperty.Register(
        nameof(SecondaryWidth), typeof(GridLength), typeof(FlowAnalysisPanes), new PropertyMetadata(new GridLength(1, GridUnitType.Star)));
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(FlowAnalysisPanes));

    public UIElement Primary { get => (UIElement)GetValue(PrimaryProperty); set => SetValue(PrimaryProperty, value); }
    public UIElement Secondary { get => (UIElement)GetValue(SecondaryProperty); set => SetValue(SecondaryProperty, value); }
    public string PrimaryTitle { get => (string)GetValue(PrimaryTitleProperty); set => SetValue(PrimaryTitleProperty, value); }
    public string SecondaryTitle { get => (string)GetValue(SecondaryTitleProperty); set => SetValue(SecondaryTitleProperty, value); }
    public double PrimaryMinWidth { get => (double)GetValue(PrimaryMinWidthProperty); set => SetValue(PrimaryMinWidthProperty, value); }
    public double SecondaryMinWidth { get => (double)GetValue(SecondaryMinWidthProperty); set => SetValue(SecondaryMinWidthProperty, value); }
    public GridLength SecondaryWidth { get => (GridLength)GetValue(SecondaryWidthProperty); set => SetValue(SecondaryWidthProperty, value); }
    public bool IsCompact { get => (bool)GetValue(IsCompactProperty); private set => SetValue(IsCompactProperty, value); }

    internal bool StartWithSecondary { get; set; }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (StartWithSecondary && GetTemplateChild("SecondaryTab") is RadioButton tab)
            tab.IsChecked = true;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        bool compact = constraint.Width < PrimaryMinWidth + SecondaryMinWidth + DividerWidth;
        if (compact != IsCompact)
        {
            if (compact && IsKeyboardFocusWithin)
            {
                string name = Secondary?.IsKeyboardFocusWithin == true ? "SecondaryTab" : "PrimaryTab";
                if (GetTemplateChild(name) is RadioButton tab) tab.IsChecked = true;
            }
            IsCompact = compact;
        }
        return base.MeasureOverride(constraint);
    }
}
