namespace ColorVision.UI.Desktop.Feedback;

public sealed class FeedbackConfig : IConfig
{
    internal const int DefaultLogRangeDays = 7;
    internal static IReadOnlyList<int> LogRangeOptions { get; } = [1, 3, 7, 14, 30];

    public int LogRangeDays
    {
        get => _logRangeDays;
        set => _logRangeDays = LogRangeOptions.Contains(value) ? value : DefaultLogRangeDays;
    }
    private int _logRangeDays = DefaultLogRangeDays;
}
