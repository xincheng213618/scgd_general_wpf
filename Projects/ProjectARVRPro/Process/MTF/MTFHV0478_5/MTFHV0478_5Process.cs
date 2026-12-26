using ColorVision.Engine;
using static ProjectARVRPro.Process.MTF.MtfMeasurementSource;
using ColorVision.Engine.Templates.Jsons.MTF2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process.KeyedResults;
using System.IO;
using System.Text;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.MTF.MTFHV0478_5;

public class MTFHV0478_5TestResult
{
    public List<ObjectiveTestItem> Items { get; set; } = [];
}

public sealed class MTFHV0478_5Process : ProcessBase<MTFHV0478_5ProcessConfig>
{
    private sealed class ViewResult : MTFHV0478_5TestResult
    {
        public string OutputKey { get; init; } = string.Empty;
        public List<MTFItem> Overlays { get; set; } = [];
        public string Error { get; set; } = string.Empty;
    }

    private static readonly string[][] FieldPoints =
    [
        ["Center_0F"],
        ["Left_0.4F", "Up_0.4F", "Right_0.4F", "Down_0.4F"],
        ["Left_0.7F", "Right_0.7F"],
        ["LeftUp_0.85F", "RightUp_0.85F", "RightDown_0.85F", "LeftDown_0.85F"]
    ];

    public override IRecipeConfig GetRecipeConfig() => Config.RecipeConfig;

    public override Task<bool> Execute(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);

        ViewResult saved = CreateResult(out var expected);
        try
        {
            if (ctx.Batch == null) throw new InvalidDataException("MTFHV 0478_5 缺少测量批次。");
            if (saved.Items.Any(item => !double.IsFinite(item.LowLimit) || !double.IsFinite(item.UpLimit) ||
                                       item.LowLimit < 0 || item.LowLimit >= item.UpLimit || item.UpLimit > 1))
                throw new InvalidDataException("MTFHV 0478_5 Recipe 须满足 0 ≤ 下限 < 上限 ≤ 1。");

            ctx.Result.FileName = ctx.GetMeasureResults().FirstOrDefault()?.FileUrl ?? ctx.Result.FileName;
            (AlgResultMasterModel master, JObject payload) = ReadSource(ctx, Config.ResultName?.Trim() ?? string.Empty, expected.ContainsKey, nameof(MTFResult.resultChild), "SZ 图卡");
            if (GetGroups(payload, nameof(MTFResult.resultChild)) is not { } groups)
                throw new InvalidDataException($"MTF 结果 {master.Id} 缺少 resultChild 测量分组。");

            var measured = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in groups)
            {
                if (entry is not JObject group)
                    throw new InvalidDataException($"MTF 结果 {master.Id} 包含无效分组。");
                string? name = GetGroupName(group);
                if (name != null && expected.ContainsKey(name) && !measured.TryAdd(name, group))
                    throw new InvalidDataException($"MTF 结果 {master.Id} 的测量点 [{name}] 重复。");
            }

            var conversion = new MtfRecipeCorrection(master, ctx.Log);
            var errors = new List<string>();
            foreach (var (name, axes) in expected)
            {
                if (!measured.TryGetValue(name, out var group))
                {
                    errors.Add($"{name} 缺少测量点");
                    continue;
                }
                SetMeasurement(axes.Horizontal, group, nameof(ResultChildItem.horizontalAverage));
                SetMeasurement(axes.Vertical, group, nameof(ResultChildItem.verticalAverage));
            }
            saved.Overlays = ReadOverlays(payload, ctx);
            if (errors.Count > 0)
                saved.Error = $"MTFHV 0478_5 缺测：{string.Join("、", errors)}。";

            void SetMeasurement(ObjectiveTestItem item, JObject group, string field)
            {
                if (!FixedMtfMeasurements.TryReadValue(group, field, out double value))
                {
                    errors.Add($"{item.Name} 缺少有效 {field}");
                    return;
                }
                item.Value = conversion.ToRatio(value);
                item.MeasurementUnavailable = false;
            }
        }
        catch (Exception error)
        {
            saved.Error = error.Message;
            ctx.Log.Error("MTFHV 0478_5 解析失败", error);
        }

        return Task.FromResult(Publish(ctx, saved));
    }

    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);

        ViewResult saved = CreateResult(out _);
        saved.Error = string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "MTFHV 0478_5 流程未完成。" : ctx.Result.Msg;
        return Task.FromResult(Publish(ctx, saved));
    }

    private ViewResult CreateResult(out Dictionary<string, (ObjectiveTestItem Horizontal, ObjectiveTestItem Vertical)> expected)
    {
        var recipe = Config.RecipeConfig;
        double[] lowerLimits = [recipe.CenterMin, recipe.Field04Min, recipe.Field07Min, recipe.Field085Min];
        var saved = new ViewResult { OutputKey = Config.GetOutputKey() };
        expected = new Dictionary<string, (ObjectiveTestItem, ObjectiveTestItem)>(StringComparer.OrdinalIgnoreCase);
        for (int field = 0; field < FieldPoints.Length; field++)
        {
            foreach (string point in FieldPoints[field])
            {
                var horizontal = CreateItem($"{point}_H", lowerLimits[field], recipe.UpperLimit);
                var vertical = CreateItem($"{point}_V", lowerLimits[field], recipe.UpperLimit);
                saved.Items.Add(horizontal);
                saved.Items.Add(vertical);
                expected.Add(point, (horizontal, vertical));
            }
        }
        return saved;
    }

    private static ObjectiveTestItem CreateItem(string name, double min, double max) => new()
    {
        Name = name, Unit = string.Empty, LowLimit = min, UpLimit = max,
        ExclusiveLowerLimit = true, ExclusiveUpperLimit = true, MeasurementUnavailable = true
    };

    private static bool Publish(IProcessExecutionContext ctx, ViewResult saved)
    {
        foreach (var item in saved.Items)
        {
            if (!double.IsFinite(item.LowLimit)) item.LowLimit = 0;
            if (!double.IsFinite(item.UpLimit)) item.UpLimit = 0;
        }

        bool complete = saved.Error.Length == 0;
        bool passed = complete && saved.Items.All(item => item.TestResult);
        ctx.Result.ViewResultJson = JsonConvert.SerializeObject(saved);
        KeyedTestResultDictionary.Set(ctx.ObjectiveTestResult.MTFHV0478_5TestResults ??= new(StringComparer.OrdinalIgnoreCase),
            saved.OutputKey, new MTFHV0478_5TestResult { Items = saved.Items });
        ctx.Result.Result &= passed;
        ctx.ObjectiveTestResult.TotalResult &= passed;
        if (!passed)
            ctx.Result.Msg = complete ? "MTFHV 0478_5 存在超出 Recipe 限值的 H/V 项。" : saved.Error;
        return complete;
    }

    private static ViewResult? ReadSaved(ProjectARVRReuslt result) => result.CsvJsonReader is { } reader
        ? ObjectiveTestCsvRowCollector.ReadResult<ViewResult>(reader)
        : ObjectiveTestCsvRowCollector.ReadResult<ViewResult>(result.ViewResultJson);

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) => ReadSaved(result) is { } saved
        ? ObjectiveTestCsvRowCollector.FromObject(saved, saved.OutputKey)
        : [];

    public override void Render(IProcessExecutionContext ctx)
    {
        if (ctx.ImageView == null || ReadSaved(ctx.Result) is not { } saved) return;
        for (int index = 0; index < saved.Overlays.Count; index++)
        {
            if (saved.Overlays[index] is { } item && ProcessExtensions.TryCreateMtfOverlay(item, index + 1, "F4", out var rectangle))
                ctx.ImageView.AddVisual(rectangle);
        }
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        var text = new StringBuilder("MTFHV 0478_5").AppendLine();
        if (ReadSaved(ctx.Result) is { } saved)
        {
            if (saved.Error.Length > 0) text.AppendLine(saved.Error);
            foreach (var item in saved.Items)
            {
                string value = item.MeasurementUnavailable ? "缺测" : $"{item.Value:G}";
                text.AppendLine($"{item.Name}  {value}  ({item.LowLimit:G}, {item.UpLimit:G})  {(item.TestResult ? "PASS" : "FAIL")}");
            }
        }
        AppendPlainText(paragraph, text.ToString(), foreground, fontSize);
    }
}
