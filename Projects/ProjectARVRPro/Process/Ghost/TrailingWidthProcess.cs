using ColorVision.Common.MVVM;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.TrailingWidth;
using ColorVision.ImageEditor.Algorithms;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.Ghost;

public sealed class TrailingWidthRecipeConfig : ViewModelBase, IRecipeConfig
{
    [DisplayName("拖尾宽度上限 (px)"), Description("每点取左右较大值，仅整体 Max 参与判定。上限为 0 时仅测量，填写正数后 Max 须严格小于上限。")]
    public double UpperLimitPx { get => upperLimitPx; set { upperLimitPx = value; OnPropertyChanged(); } }
    private double upperLimitPx;
}

public sealed class TrailingWidthProcessConfig : ProcessConfigBase<TrailingWidthRecipeConfig>
{
    [Category("导出配置"), DisplayName("输出 Key")]
    public string OutputKey { get => outputKey; set { outputKey = value; OnPropertyChanged(); } }
    private string outputKey = "TrailingWidth";
}

public sealed class TrailingWidthProcess : ProcessWithRecipeBase<TrailingWidthProcessConfig, TrailingWidthRecipeConfig>
{
    private sealed record Snapshot(string OutputKey, int? SourceMasterId, TrailingWidthMeasurement? Measurement,
        ObservableCollection<ObjectiveTestItem> Items, string? Error);

    private string OutputKey => KeyedTestResultDictionary.NormalizeKey(Config.OutputKey, "TrailingWidth");

    public override Task<bool> Execute(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);
        try
        {
            double limit = Config.RecipeConfig.UpperLimitPx;
            if (!double.IsFinite(limit) || limit < 0) throw new InvalidDataException("拖尾宽度上限必须是非负有限值。");
            if (ctx.Batch == null || ctx.Batch.Id <= 0) throw new InvalidDataException("缺少当前流程批次。");
            var masters = ctx.ReadMasterResults().Where(m => m.BatchId == ctx.Batch.Id && m.ImgFileType == ViewResultAlgType.TrailingWidth).ToArray();
            if (masters.Length != 1 || masters[0].Id <= 0 || masters[0].ResultCode != 0 || masters[0].version != TrailingWidthHistory.Version)
                throw new InvalidDataException("当前批次须有唯一的有效拖尾结果，请检查方块拖尾节点和流程入库状态。");
            var master = masters[0];
            var measurement = TrailingWidthHistory.Read(ctx.ReadDetails(DeatilCommonDao.Instance, master.Id), master.Id);
            var items = new ObservableCollection<ObjectiveTestItem>();
            int max = 0;
            foreach (var block in measurement.Blocks)
            {
                int left = block.LeftPx!.Value, right = block.RightPx!.Value;
                max = Math.Max(max, Math.Max(left, right));
                items.Add(Item($"P{block.Point}_L", left));
                items.Add(Item($"P{block.Point}_R", right));
            }
            var maximum = Item("MaxTrailingWidth", max, limit);
            items.Insert(0, maximum);
            ctx.Result.FileName = master.ImgFile;
            ctx.Result.ImageWidth = measurement.ImageWidth;
            ctx.Result.ImageHeight = measurement.ImageHeight;
            ctx.Result.Result &= maximum.TestResult;
            ctx.ObjectiveTestResult.TotalResult &= maximum.TestResult;
            Save(ctx, new(OutputKey, master.Id, measurement, items, null));
            return Task.FromResult(true);
        }
        catch (Exception error)
        {
            ctx.Log.Error("方块拖尾宽度解析失败", error);
            return Fail(ctx, error.Message);
        }
    }

    private static ObjectiveTestItem Item(string name, int value, double limit = 0) => new()
    {
        Name = name, Unit = "px", Value = value, TestValue = value.ToString(CultureInfo.InvariantCulture),
        UpLimit = limit, ExclusiveUpperLimit = limit > 0
    };

    private static void Save(IProcessExecutionContext ctx, Snapshot snapshot)
    {
        ctx.Result.ViewResultJson = JsonConvert.SerializeObject(snapshot);
        KeyedTestResultDictionary.Set(ctx.ObjectiveTestResult.DynamicTestResults ??= new(), snapshot.OutputKey, snapshot.Items);
    }

    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx) => ctx?.Result == null || ctx.ObjectiveTestResult == null
        ? Task.FromResult(false) : Fail(ctx, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "方块拖尾流程未成功完成。" : ctx.Result.Msg);

    private Task<bool> Fail(IProcessExecutionContext ctx, string error)
    {
        ctx.Result.Result = ctx.ObjectiveTestResult.TotalResult = false;
        ctx.Result.Msg = error;
        ctx.Result.FileName = null;
        ctx.Result.ImageWidth = ctx.Result.ImageHeight = null;
        double limit = Config.RecipeConfig.UpperLimitPx;
        var missing = new ObjectiveTestItem { Name = "MaxTrailingWidth", Unit = "px", MeasurementUnavailable = true,
            UpLimit = double.IsFinite(limit) && limit > 0 ? limit : 0, ExclusiveUpperLimit = true };
        Save(ctx, new(OutputKey, null, null, [missing], error));
        return Task.FromResult(false);
    }

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result)
    {
        var saved = result.CsvJsonReader is { } reader ? ObjectiveTestCsvRowCollector.ReadResult<Snapshot>(reader)
            : ObjectiveTestCsvRowCollector.ReadResult<Snapshot>(result.ViewResultJson);
        return saved == null ? [] : ObjectiveTestCsvRowCollector.FromObject(saved.Items, saved.OutputKey);
    }

    private static Snapshot? ReadSaved(ProjectARVRReuslt result) => string.IsNullOrWhiteSpace(result?.ViewResultJson)
        ? null : JsonConvert.DeserializeObject<Snapshot>(result.ViewResultJson);

    public override void Render(IProcessExecutionContext ctx)
    {
        if (ctx.ImageView != null)
            TrailingWidthOverlayRenderer.Render(ctx.ImageView, ReadSaved(ctx.Result)?.Measurement);
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        if (ReadSaved(ctx.Result) is not { } saved) return;
        if (saved.Error != null || saved.Measurement is not { } measurement || saved.Items.FirstOrDefault() is not { } max)
        {
            AppendPlainText(paragraph, $"方块拖尾宽度  {saved.Error ?? "数据不完整"}", foreground, fontSize);
            return;
        }

        string status = max.UpLimit > 0 ? $"要求 < {max.UpLimit:G} px  {(max.TestResult ? "PASS" : "FAIL")}" : "仅测量";
        var lines = new List<string> { $"方块拖尾宽度  Max {max.TestValue} px  {status}" };
        foreach (var row in measurement.Blocks.Chunk(measurement.Columns))
            lines.Add(string.Join("    ", row.Select(b => $"P{b.Point} {Math.Max(b.LeftPx!.Value, b.RightPx!.Value),3} px")));
        AppendPlainText(paragraph, string.Join(Environment.NewLine, lines), foreground, fontSize);

        var caption = new Run("展开左右明细");
        var toggle = new Hyperlink(caption) { Foreground = foreground, FontSize = fontSize };
        var details = new Span { Foreground = foreground, FontSize = fontSize };
        toggle.Click += (_, _) =>
        {
            if (details.Inlines.Count > 0)
            {
                details.Inlines.Clear();
                caption.Text = "展开左右明细";
                return;
            }
            foreach (var block in measurement.Blocks)
            {
                details.Inlines.Add(new LineBreak());
                details.Inlines.Add(new Run($"P{block.Point}  左 {block.LeftPx,3} px  右 {block.RightPx,3} px"));
            }
            caption.Text = "收起左右明细";
        };
        paragraph.Inlines.Add(new LineBreak());
        paragraph.Inlines.Add(toggle);
        paragraph.Inlines.Add(details);
    }
}
