using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Draw;
using Newtonsoft.Json;
using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.Ghost;

public class DragGhostTestResult
{
    public ObjectiveTestItem? CenterLuminance { get; set; }
    public ObjectiveTestItem? UpperLuminance { get; set; }
    public ObjectiveTestItem? LuminanceRatio { get; set; }
}

internal sealed record DragGhostRegion(string Name, double X, double Y, int Width, int Height, bool IsCircle = false);

internal sealed class DragGhostResultSnapshot : DragGhostTestResult
{
    public string OutputKey { get; set; } = "";
    public string Status { get; set; } = "";
    public string Error { get; set; } = "";
    public DragGhostRegion? CenterRegion { get; set; }
    public DragGhostRegion? UpperRegion { get; set; }
}

// The type name is stored in results from 1.1.8.119 and 1.1.8.120.
internal sealed class DragGhostProcess : ProcessBase<ViewModelBase>
{
    private const string CenterLabel = "中央色块亮度";
    private const string UpperLabel = "上方 ROI 亮度";
    private const string RatioLabel = "拖影亮度比";

    public override Task<bool> Execute(IProcessExecutionContext ctx) => Task.FromResult(false);

    private static DragGhostResultSnapshot? ReadSaved(ProjectARVRReuslt result) => string.IsNullOrWhiteSpace(result.ViewResultJson)
        ? null : JsonConvert.DeserializeObject<DragGhostResultSnapshot>(result.ViewResultJson);

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) => ReadCsvSnapshot(result).Rows;

    internal (IReadOnlyList<ObjectiveTestCsvRow> Rows, bool CanReplaceMetrics) ReadCsvSnapshot(ProjectARVRReuslt result)
    {
        var saved = ReadSaved(result);
        if (saved == null || string.IsNullOrWhiteSpace(saved.OutputKey)) return ([], false);
        var rows = new[]
        {
            ToCsvRow(saved.OutputKey, CenterLabel, "nit", saved.CenterLuminance),
            ToCsvRow(saved.OutputKey, UpperLabel, "nit", saved.UpperLuminance),
            ToCsvRow(saved.OutputKey, RatioLabel, "%", saved.LuminanceRatio)
        };
        bool canReplace = saved is { Status: "PASS" or "FAIL", CenterLuminance: not null, UpperLuminance: not null, LuminanceRatio: not null }
            or { Status: "DATA_ERROR", CenterLuminance: null, UpperLuminance: null, LuminanceRatio: null };
        return (rows, canReplace);
    }

    private static ObjectiveTestCsvRow ToCsvRow(string key, string name, string unit, ObjectiveTestItem? item) => item == null
        ? new(key, name, "", "", unit, "", "", "DATA_ERROR")
        : new(key, name, item.TestValue, item.Value.ToString("R", CultureInfo.InvariantCulture), unit,
            "", item.UpLimit == 0 ? "" : item.UpLimit.ToString("R", CultureInfo.InvariantCulture), item.TestResult ? "PASS" : "FAIL");

    public override void Render(IProcessExecutionContext ctx)
    {
        if (ctx.ImageView == null || ReadSaved(ctx.Result) is not { } saved) return;
        if (saved.CenterRegion is { } center) DrawRegion(ctx, center, Brushes.LimeGreen);
        if (saved.UpperRegion is { } upper) DrawRegion(ctx, upper, Brushes.Orange);
    }

    private static void DrawRegion(IProcessExecutionContext ctx, DragGhostRegion region, Brush color)
    {
        if (region.IsCircle)
        {
            ctx.ImageView.AddVisual(new DVCircleText(new CircleTextProperties
            {
                Center = new Point(region.X + region.Width / 2.0, region.Y + region.Height / 2.0),
                Radius = region.Width / 2.0, RadiusY = region.Height / 2.0,
                Brush = Brushes.Transparent, Pen = new Pen(color, 1), Text = region.Name
            }));
            return;
        }
        ctx.ImageView.AddVisual(new DVRectangleText(new RectangleTextProperties
        {
            Rect = new Rect(region.X, region.Y, region.Width, region.Height), Brush = Brushes.Transparent,
            Pen = new Pen(color, 1), Text = region.Name
        }));
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        if (ReadSaved(ctx.Result) is not { } saved) return;
        string text = saved.Error.Length > 0 ? saved.Error :
            DisplayText.Format($"参考亮度  {saved.CenterLuminance?.TestValue} nit\n拖影亮度  {saved.UpperLuminance?.TestValue} nit\n拖影亮度比  {saved.LuminanceRatio?.TestValue}%  {saved.Status}");
        AppendPlainText(paragraph, text, foreground, fontSize);
    }
}
