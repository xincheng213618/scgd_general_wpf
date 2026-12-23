#pragma warning disable CA1863
using ColorVision.Themes;
using System.Windows;
using Strings = ColorVision.UI.Desktop.Properties.Resources;

namespace ColorVision.UI.Desktop.Feedback;

internal partial class FeedbackPackageWindow : Window
{
    internal FeedbackPackageWindow(FeedbackPackage package, bool confirmSend)
    {
        InitializeComponent();
        this.ApplyCaption();
        SummaryText.Text = Summary(package);
        ReviewHint.Text = package.ZipPath == null ? Strings.FeedbackPackageEmpty : Strings.FeedbackReviewHint;
        SourceList.ItemsSource = package.Sources.OrderByDescending(source => source.HasWarning).Select(source => new
        {
            source.Name,
            source.HasWarning,
            Status = DescribeSource(source),
            Files = source.Files.OrderByDescending(file => file.HasWarning).Select(file => new
            {
                file.EntryPath,
                file.HasWarning,
                Status = FeedbackWindow.FormatFileSize(file.Length) + (file.HasWarning ? $" · {DescribeWarning(file.Warning)}" : string.Empty)
            })
        }).ToList();
        SourceList.SelectedIndex = 0;
        if (confirmSend)
        {
            DoneButton.Content = Strings.FeedbackReturnToEdit;
            ConfirmButton.Visibility = Visibility.Visible;
            if (package.ZipPath == null)
                ConfirmButton.Content = Strings.FeedbackSendWithoutPackage;
            ActionHint.Text = Strings.FeedbackReviewSendHint;
        }
        else
        {
            DoneButton.IsDefault = true;
        }
    }

    internal static string Summary(FeedbackPackage package) => string.Format(Strings.FeedbackReviewSummary,
        package.TotalFiles, package.WarningCount, package.EmptyCount);

    private static string DescribeSource(FeedbackPackageSource source)
    {
        var labels = new List<string>();
        if (source.Interrupted)
            labels.Add(Strings.FeedbackCollectorInterrupted);
        if (source.Skipped > 0)
            labels.Add(string.Format(Strings.FeedbackSkippedFiles, source.Skipped));
        foreach (var warning in source.Files.Where(file => file.HasWarning).Select(file => file.Warning).Distinct())
            labels.Add(DescribeWarning(warning));
        labels.Add(source.Files.Count == 0 ? Strings.FeedbackReviewNoFiles
            : string.Format(Strings.FeedbackSourceFiles, source.Files.Count, FeedbackWindow.FormatFileSize(source.Files.Sum(file => file.Length))));
        return string.Join(" · ", labels);
    }

    private static string DescribeWarning(FeedbackCollectionWarning warning) => warning switch
    {
        FeedbackCollectionWarning.Error => Strings.FeedbackCollectorError,
        FeedbackCollectionWarning.Partial => Strings.FeedbackCollectorPartial,
        _ => Strings.FeedbackCheckReport
    };

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Done_Click(object sender, RoutedEventArgs e) => Close();
}
