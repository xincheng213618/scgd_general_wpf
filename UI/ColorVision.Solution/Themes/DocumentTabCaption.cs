using ColorVision.Themes.Controls;
using System.Windows;

namespace ColorVision.Solution.Themes;

public sealed class DocumentTabCaption : MiddleEllipsisText
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(DocumentTabCaption),
        new FrameworkPropertyMetadata(string.Empty, (target, args) => ((DocumentTabCaption)target).Text = (string?)args.NewValue));

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }
}
