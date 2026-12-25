using ColorVision.Engine.Templates.Jsons.MTF2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process.KeyedResults;
using System.IO;
using System.Text;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.MTF;

public sealed class CustomMTFProcess : ProcessBase<CustomMTFConfig>
{
    private sealed class ViewResult
    {
        public string OutputKey { get; init; } = string.Empty;
        public Dictionary<string, ObjectiveTestItem> Values { get; init; } = new();
        public List<MTFItem> Overlays { get; set; } = [];
        public string Error { get; set; } = string.Empty;
    }

    public override Task<bool> Execute(IProcessExecutionContext ctx) => Run(ctx, false);
    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx) => Run(ctx, true);

    private Task<bool> Run(IProcessExecutionContext ctx, bool failed)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);
        var saved = new ViewResult { OutputKey = Config.OutputKey };
        try
        {
            Config.Validate();
            var points = Config.Points().ToDictionary(point => point.Source, StringComparer.OrdinalIgnoreCase);
            foreach (var point in points.Values)
            {
                foreach (char axis in Config.Direction)
                {
                    string key = point.Key(axis);
                    saved.Values.Add(key, new ObjectiveTestItem
                    {
                        Name = key, LowLimit = point.Field.Min, UpLimit = point.Field.Max,
                        ExclusiveLowerLimit = true, ExclusiveUpperLimit = true,
                        Unit = string.Empty, MeasurementUnavailable = true
                    });
                }
            }

            if (failed)
                saved.Error = string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "自定义 MTF 流程未完成。" : ctx.Result.Msg;
            else
                ReadMeasurements(ctx, points, saved);
        }
        catch (Exception error)
        {
            saved.Error = error.Message;
            ctx.Log.Error("自定义 MTF 解析失败", error);
        }

        if (!string.IsNullOrWhiteSpace(saved.OutputKey))
            KeyedTestResultDictionary.Set(ctx.ObjectiveTestResult.CustomMTFTestResults ??= new(StringComparer.OrdinalIgnoreCase),
                saved.OutputKey, saved.Values);
        bool complete = saved.Error.Length == 0;
        bool passed = complete && saved.Values.Values.All(item => item.TestResult);
        ctx.Result.ViewResultJson = JsonConvert.SerializeObject(saved);
        ctx.Result.Result &= passed;
        ctx.ObjectiveTestResult.TotalResult &= passed;
        if (!passed)
            ctx.Result.Msg = complete ? $"MTF [{saved.OutputKey}] 存在超出限值的测量项。" : saved.Error;
        return Task.FromResult(complete);
    }

    private void ReadMeasurements(IProcessExecutionContext ctx, Dictionary<string, CustomMTFPoint> points, ViewResult saved)
    {
        if (ctx.Batch == null) throw new InvalidDataException("自定义 MTF 缺少测量批次。");
        ctx.Result.FileName = ctx.GetMeasureResults().FirstOrDefault()?.FileUrl ?? ctx.Result.FileName;
        bool grouped = Config.Direction == "HV";
        string collection = grouped ? nameof(MTFResult.resultChild) : nameof(MTFResult.result);
        var (master, payload) = MtfMeasurementSource.ReadSource(ctx, Config.ResultName?.Trim() ?? string.Empty,
            points.ContainsKey, collection, Config.OutputKey);
        var rows = MtfMeasurementSource.GetGroups(payload, collection)
            ?? throw new InvalidDataException($"MTF 结果 {master.Id} 缺少 {collection}。");
        var measured = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in rows)
        {
            if (entry is not JObject row)
                throw new InvalidDataException($"MTF 结果 {master.Id} 包含无效测量点。");
            string? source = MtfMeasurementSource.GetGroupName(row);
            if (source != null && points.ContainsKey(source) && !measured.TryAdd(source, row))
                throw new InvalidDataException($"MTF 结果 {master.Id} 的测量点 [{source}] 重复。");
        }

        var conversion = new MtfRecipeCorrection(master, ctx.Log);
        var missing = new List<string>();
        foreach (var (source, point) in points)
        {
            if (!measured.TryGetValue(source, out var row))
            {
                missing.Add(source);
                continue;
            }
            foreach (char axis in Config.Direction)
            {
                string field = !grouped ? nameof(MTFItem.mtfValue)
                    : axis == 'H' ? nameof(ResultChildItem.horizontalAverage) : nameof(ResultChildItem.verticalAverage);
                if (!FixedMtfMeasurements.TryReadValue(row, field, out var raw))
                {
                    missing.Add($"{source}.{field}");
                    continue;
                }
                double value = conversion.ToRatio(raw) * point.K + point.B;
                if (!double.IsFinite(value))
                {
                    missing.Add($"{source}.{field} 修正值无效");
                    continue;
                }
                var item = saved.Values[point.Key(axis)];
                item.Value = value;
                item.MeasurementUnavailable = false;
            }
        }
        saved.Overlays = MtfMeasurementSource.ReadOverlays(payload, ctx);
        if (missing.Count > 0)
            saved.Error = $"MTF [{saved.OutputKey}] 缺测：{string.Join("、", missing)}。";
    }

    private static ViewResult? ReadSaved(ProjectARVRReuslt result) => result.CsvJsonReader is { } reader
        ? ObjectiveTestCsvRowCollector.ReadResult<ViewResult>(reader)
        : ObjectiveTestCsvRowCollector.ReadResult<ViewResult>(result.ViewResultJson);

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) => ReadSaved(result) is { } saved
        ? ObjectiveTestCsvRowCollector.FromObject(saved.Values.Values, saved.OutputKey)
        : [];

    public override void Render(IProcessExecutionContext ctx)
    {
        if (ctx.ImageView == null || ReadSaved(ctx.Result) is not { } saved) return;
        for (int i = 0; i < saved.Overlays.Count; i++)
            if (saved.Overlays[i] is { } item && ProcessExtensions.TryCreateMtfOverlay(item, i + 1, "F4", out var rectangle))
                ctx.ImageView.AddVisual(rectangle);
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        if (ReadSaved(ctx.Result) is not { } saved) return;
        var text = new StringBuilder($"MTF · {saved.OutputKey}").AppendLine();
        if (saved.Error.Length > 0) text.AppendLine(saved.Error);
        foreach (var item in saved.Values.Values)
        {
            string value = item.MeasurementUnavailable ? "缺测" : $"{item.Value:G}";
            text.AppendLine($"{item.Name}  {value}  ({item.LowLimit:G}, {item.UpLimit:G})  {(item.TestResult ? "PASS" : "FAIL")}");
        }
        AppendPlainText(paragraph, text.ToString(), foreground, fontSize);
    }
}
