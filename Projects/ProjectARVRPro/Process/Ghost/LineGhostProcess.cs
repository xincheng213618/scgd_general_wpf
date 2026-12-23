using ColorVision.Common.MVVM;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.LineGhost;
using ColorVision.ImageEditor.Algorithms;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.Ghost;

public sealed class LineGhostRecipeConfig : ViewModelBase, IRecipeConfig
{
    [DisplayName("中心间距上限 (px)"), Description("P3 须严格小于该值。0 表示只测量。")]
    public double CenterLimitPx { get => centerLimit; set { centerLimit = value; OnPropertyChanged(); } }
    private double centerLimit;

    [DisplayName("四角间距上限 (px)"), Description("P1、P2、P4、P5 各自须严格小于该值。0 表示只测量。")]
    public double CornerLimitPx { get => cornerLimit; set { cornerLimit = value; OnPropertyChanged(); } }
    private double cornerLimit;
}

public sealed class LineGhostProcessConfig : ProcessConfigBase<LineGhostRecipeConfig>
{
    [Category("图案"), DisplayName("图卡方向"), Description("单图单步骤。竖线测 X，横线测 Y。方向与实测不符时解析失败。")]
    public LineGhostDirection Direction { get => direction; set { direction = value; OnPropertyChanged(); } }
    private LineGhostDirection direction = LineGhostDirection.Vertical;

    [Category("输出配置"), DisplayName("输出 Key"), Description("留空时竖线图用 LineGhostV，横线图用 LineGhostH。自定义时请为两个方向使用不同的 Key，同名重测覆盖该组。")]
    public string Key { get => field; set { field = value; OnPropertyChanged(); } } = string.Empty;

    public string GetOutputKey() => KeyedTestResultDictionary.NormalizeKey(Key,
        Direction == LineGhostDirection.Vertical ? "LineGhostV" : "LineGhostH");
}

public sealed record LineGhostTestResult(ObjectiveTestItem P1, ObjectiveTestItem P2, ObjectiveTestItem P3,
    ObjectiveTestItem P4, ObjectiveTestItem P5);

public sealed class LineGhostProcess : ProcessWithRecipeBase<LineGhostProcessConfig, LineGhostRecipeConfig>
{
    private sealed record Snapshot(string OutputKey, int? SourceMasterId, LineGhostMeasurement? Measurement,
        ObjectiveTestItem[] Items, string? Error);

    public override Task<bool> Execute(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);
        try
        {
            var recipe = Config.RecipeConfig;
            if (!double.IsFinite(recipe.CenterLimitPx) || !double.IsFinite(recipe.CornerLimitPx)
                || recipe.CenterLimitPx < 0 || recipe.CornerLimitPx < 0)
                throw new InvalidDataException("五点重影上限必须是非负有限值。");
            if (ctx.Batch == null || ctx.Batch.Id <= 0) throw new InvalidDataException("缺少当前流程批次。");
            var masters = ctx.ReadMasterResults().Where(m => m.BatchId == ctx.Batch.Id && m.ImgFileType == ViewResultAlgType.Ghost
                && m.version == LineGhostHistory.Version).ToArray();
            if (masters.Length != 1 || masters[0].Id <= 0 || masters[0].ResultCode != 0)
                throw new InvalidDataException("当前批次须有唯一的有效五点重影结果，请检查流程节点和保存设置。");
            var master = masters[0];
            var measurement = LineGhostHistory.Read(ctx.ReadDetails(DeatilCommonDao.Instance, master.Id), master.Id);
            if (measurement.Direction != Config.Direction)
                throw new InvalidDataException("五点重影实测方向与配置不符，请核对横线图和竖线图的流程映射。");
            var items = measurement.Points.Select(p => Item(p.Point, p.DistancePx)).ToArray();
            ctx.Result.FileName = master.ImgFile;
            ctx.Result.ImageWidth = measurement.ImageWidth;
            ctx.Result.ImageHeight = measurement.ImageHeight;
            bool pass = items.All(item => item.TestResult);
            ctx.Result.Result &= pass;
            ctx.ObjectiveTestResult.TotalResult &= pass;
            Save(ctx, new(Config.GetOutputKey(), master.Id, measurement, items, null));
            return Task.FromResult(true);
        }
        catch (Exception error)
        {
            ctx.Log.Error("五点重影检测（线图）解析失败", error);
            return Fail(ctx, error.Message);
        }
    }

    private ObjectiveTestItem Item(int point, double? value)
    {
        double limit = point == 3 ? Config.RecipeConfig.CenterLimitPx : Config.RecipeConfig.CornerLimitPx;
        return new ObjectiveTestItem
        {
            Name = $"P{point}", Unit = "px", Value = value ?? 0, MeasurementUnavailable = !value.HasValue,
            TestValue = value?.ToString("G8", CultureInfo.InvariantCulture) ?? "",
            UpLimit = double.IsFinite(limit) && limit > 0 ? limit : 0, ExclusiveUpperLimit = limit > 0
        };
    }

    private static void Save(IProcessExecutionContext ctx, Snapshot snapshot)
    {
        ctx.Result.ViewResultJson = JsonConvert.SerializeObject(snapshot);
        var items = snapshot.Items;
        var result = new LineGhostTestResult(items[0], items[1], items[2], items[3], items[4]);
        KeyedTestResultDictionary.Set(ctx.ObjectiveTestResult.LineGhostTestResults ??= new(), snapshot.OutputKey, result);
    }

    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx) => ctx?.Result == null || ctx.ObjectiveTestResult == null
        ? Task.FromResult(false) : Fail(ctx, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "五点重影流程未成功完成。" : ctx.Result.Msg);

    private Task<bool> Fail(IProcessExecutionContext ctx, string error)
    {
        ctx.Result.Result = ctx.ObjectiveTestResult.TotalResult = false;
        ctx.Result.Msg = error;
        ctx.Result.FileName = null;
        ctx.Result.ImageWidth = ctx.Result.ImageHeight = null;
        var missing = Enumerable.Range(1, 5).Select(i => Item(i, null)).ToArray();
        Save(ctx, new(Config.GetOutputKey(), null, null, missing, error));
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
            LineGhostOverlayRenderer.Render(ctx.ImageView, ReadSaved(ctx.Result)?.Measurement);
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        if (ReadSaved(ctx.Result) is not { } saved) return;
        if (saved.Error != null || saved.Measurement is not { } measurement)
        {
            AppendPlainText(paragraph, $"五点重影检测（线图）  {saved.Error ?? "数据不完整"}", foreground, fontSize);
            return;
        }
        string direction = measurement.Direction == LineGhostDirection.Vertical ? "竖线图 · 水平间距 X" : "横线图 · 垂直间距 Y";
        var lines = new List<string> { $"{saved.OutputKey}  {direction}" };
        foreach (var item in saved.Items)
        {
            string status = item.UpLimit > 0 ? $"要求 < {item.UpLimit:G} px  {(item.TestResult ? "PASS" : "FAIL")}" : "仅测量";
            lines.Add($"{item.Name}   {item.TestValue} px   {status}");
        }
        AppendPlainText(paragraph, string.Join(Environment.NewLine, lines), foreground, fontSize);
    }
}
