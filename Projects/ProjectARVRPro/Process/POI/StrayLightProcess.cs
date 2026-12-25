using ColorVision.Engine;
using ColorVision.Engine.Media;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.POI;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process;

public sealed class StrayLightProcess : ProcessWithRecipeBase<StrayLightProcessConfig, StrayLightRecipeConfig>
{
    internal const string MetricName = "Lstray light";
    private static readonly PoiOverlayStyle BackgroundStyle = new() { Stroke = Brushes.DeepSkyBlue };
    private static readonly PoiOverlayStyle StrayLightStyle = new() { Stroke = Brushes.Gold };

    private sealed record GroupSelection(string Label, string OutputKey, string TemplateName, HashSet<string> PointNames, bool Optional)
    {
        public bool IsConfigured => TemplateName.Length != 0 || PointNames.Count != 0;
        public bool MatchesTemplate(string? name) => TemplateName.Length == 0 || KeyedTestResultDictionary.IsKey(name, TemplateName);
    }

    private sealed record GroupResult(string Label, string OutputKey, List<PoiResultCIExyuvData> Points);
    private sealed record ResultSnapshot(string OutputKey, GroupResult[] Groups, ObjectiveTestItem? Ratio);

    public override Task<bool> Execute(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
            return Task.FromResult(false);

        string outputKey = GetOutputKey();
        double upperLimit = Config.RecipeConfig.UpperLimitPercent;
        GroupSelection[] selections = GetSelections(outputKey);
        try
        {
            if (!double.IsFinite(upperLimit) || upperLimit <= 0)
                throw new InvalidDataException("杂散光 Recipe 上限必须是正的有限百分数。");
            if (ctx.Batch == null)
                throw new InvalidDataException("杂散光解析缺少测量批次。");
            ctx.Result.FileName = ctx.GetMeasureResults().FirstOrDefault()?.FileUrl ?? ctx.Result.FileName;

            foreach (var selection in selections)
            {
                if (!selection.Optional && !selection.IsConfigured)
                    throw new InvalidDataException($"请为{selection.Label}配置 POI 模板或点位名称。");
            }

            var groups = selections.Select(selection => new GroupResult(selection.Label, selection.OutputKey, [])).ToArray();
            foreach (var master in ctx.ReadMasterResults().Where(master => master.ImgFileType == ViewResultAlgType.POI_XYZ && master.ResultCode is null or 0))
            {
                var matchingGroups = Enumerable.Range(0, selections.Length)
                    .Where(index => selections[index].IsConfigured && selections[index].MatchesTemplate(master.TName)).ToArray();
                if (matchingGroups.Length == 0)
                    continue;

                foreach (var point in ctx.ReadDetails(PoiPointResultDao.Instance, master.Id))
                {
                    string pointName = point.PoiName?.Trim() ?? string.Empty;
                    int assignedGroup = -1;
                    foreach (int index in matchingGroups)
                    {
                        var selection = selections[index];
                        if (selection.PointNames.Count > 0 && !selection.PointNames.Contains(pointName))
                            continue;
                        if (assignedGroup >= 0)
                            throw new InvalidDataException($"模板“{master.TName}”的点位“{pointName}”同时匹配{selections[assignedGroup].Label}和{selection.Label}。");
                        assignedGroup = index;
                    }

                    if (assignedGroup >= 0)
                    {
                        var group = groups[assignedGroup];
                        group.Points.Add(ReadMeasuredPoint(point, group.Label, group.Points.Count));
                    }
                }
            }

            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                var selection = selections[i];
                if (!selection.IsConfigured) continue;
                string scope = selection.TemplateName.Length == 0 ? "当前批次" : $"模板“{selection.TemplateName}”";
                var missingNames = selection.PointNames.Except(group.Points.Select(point => point.Name?.Trim()), StringComparer.OrdinalIgnoreCase).ToArray();
                if (missingNames.Length > 0)
                    throw new InvalidDataException($"{scope}缺少{group.Label}的实测 POI 点位 {string.Join("、", missingNames)}。");
                if (group.Points.Count == 0)
                    throw new InvalidDataException($"{scope}没有{group.Label}的 POI_XYZ 实测结果。");
            }

            // Decimal arithmetic keeps a measured value at the inclusive limit from drifting above it after subtraction.
            decimal mainY = groups[0].Points.Average(point => (decimal)point.Y);
            if (mainY <= 0)
                throw new InvalidDataException("主像平均亮度 Y 必须大于 0，无法计算杂散光比值。");
            decimal backgroundY = selections[1].IsConfigured ? groups[1].Points.Average(point => (decimal)point.Y) : 0m;
            decimal strayY = groups[2].Points.Average(point => (decimal)point.Y);
            double percent = (double)((strayY - backgroundY) / mainY * 100m);
            var ratio = new ObjectiveTestItem { Name = MetricName, Value = percent, Unit = "%", UpLimit = upperLimit };

            var measuredGroups = groups.Where(group => group.Points.Count > 0).ToArray();
            ctx.Result.ViewResultJson = JsonConvert.SerializeObject(new ResultSnapshot(outputKey, measuredGroups, ratio));
            var output = ctx.ObjectiveTestResult.DynamicPoixyuvDatas ??= new Dictionary<string, ObservableCollection<PoixyuvData>>();
            if (!selections[1].IsConfigured)
            {
                foreach (string key in output.Keys.Where(key => KeyedTestResultDictionary.IsKey(key, selections[1].OutputKey)).ToArray())
                    output.Remove(key);
            }

            foreach (var group in measuredGroups)
            {
                KeyedTestResultDictionary.Set(output, group.OutputKey, new ObservableCollection<PoixyuvData>(group.Points.Select(PoiDynamicProcess.ToPoixyuvData)));
                if (Config.SaveCsv)
                    PoiDynamicProcess.SavePoixyuvDatas(group.Points, ctx, group.OutputKey);
            }
            WriteRatio(ctx.ObjectiveTestResult, outputKey, ratio);
            ctx.Result.Result &= ratio.TestResult;
            ctx.ObjectiveTestResult.TotalResult &= ratio.TestResult;
            if (!ratio.TestResult)
                ctx.Result.Msg = FormattableString.Invariant($"杂散光比值 {percent:R}% 超过上限 {upperLimit:R}%。");
            return Task.FromResult(true);
        }
        catch (Exception error)
        {
            ctx.Log.Error("杂散光解析失败", error);
            Reject(ctx, outputKey, selections, upperLimit, error.Message);
            return Task.FromResult(false);
        }
    }

    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
    {
        if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
        {
            string outputKey = GetOutputKey();
            Reject(ctx, outputKey, GetSelections(outputKey), Config.RecipeConfig.UpperLimitPercent,
                string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "杂散光流程未完成。" : ctx.Result.Msg);
        }
        return Task.FromResult(false);
    }

    internal string GetOutputKey() => KeyedTestResultDictionary.NormalizeKey(Config.Name, "StrayLight");

    internal IEnumerable<string> GetPoiOutputKeys(string prefix) => GetSelections(prefix)
        .Where(group => !group.Optional || group.IsConfigured)
        .Select(group => group.OutputKey);

    private GroupSelection[] GetSelections(string prefix)
    {
        return
        [
            Select("主像", "MainImage", Config.MainImageTemplateName, Config.MainImagePoiNames),
            Select("背景光", "BackgroundLight", Config.BackgroundLightTemplateName, Config.BackgroundLightPoiNames, optional: true),
            Select("杂散光", "Signal", Config.StrayLightTemplateName, Config.StrayLightPoiNames)
        ];

        GroupSelection Select(string label, string suffix, string? template, string? names, bool optional = false) => new(label, $"{prefix}_{suffix}",
            template?.Trim() ?? string.Empty, StrayLightProcessConfig.ParsePoiNames(names).ToHashSet(StringComparer.OrdinalIgnoreCase), optional);
    }

    private static PoiResultCIExyuvData ReadMeasuredPoint(PoiPointResultModel point, string label, int id)
    {
        JObject? values;
        try
        {
            values = string.IsNullOrWhiteSpace(point.Value) ? null : JObject.Parse(point.Value);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"{label}点位“{point.PoiName}”的 POI 测量数据无法读取。", error);
        }
        JToken? luminance = values?["Y"];
        if (luminance?.Type is not (JTokenType.Integer or JTokenType.Float) || !double.IsFinite(luminance.Value<double>()))
            throw new InvalidDataException($"{label}点位“{point.PoiName}”缺少有效的实测亮度 Y。");

        // Use measured values so the display minimum cannot turn a dark ROI into a nonzero reading.
        var geometry = new PoiResultData(point);
        return new PoiResultCIExyuvData
        {
            Id = id,
            Point = geometry.Point,
            POIPointResultModel = point,
            X = values!.Value<double>("X"),
            Y = luminance.Value<double>(),
            Z = values.Value<double>("Z"),
            x = values.Value<double>("x"),
            y = values.Value<double>("y"),
            u = values.Value<double>("u"),
            v = values.Value<double>("v"),
            CCT = values.Value<double>("CCT"),
            Wave = values.Value<double>("Wave")
        };
    }

    private static void WriteRatio(ObjectiveTestResult result, string outputKey, ObjectiveTestItem item) =>
        KeyedTestResultDictionary.Set(result.StrayLightTestResults ??= new(StringComparer.OrdinalIgnoreCase), outputKey, item);

    private static void Reject(IProcessExecutionContext ctx, string outputKey, GroupSelection[] selections, double upperLimit, string message)
    {
        if (ctx.ObjectiveTestResult.DynamicPoixyuvDatas is { } output)
        {
            foreach (string key in output.Keys.Where(key => selections.Any(group => KeyedTestResultDictionary.IsKey(key, group.OutputKey))).ToArray())
                output.Remove(key);
        }
        WriteRatio(ctx.ObjectiveTestResult, outputKey, new ObjectiveTestItem
        {
            Name = MetricName, Unit = "%", MeasurementUnavailable = true,
            UpLimit = double.IsFinite(upperLimit) && upperLimit > 0 ? upperLimit : 0
        });
        ctx.ObjectiveTestResult.TotalResult = false;
        ctx.Result.ViewResultJson = null;
        ctx.Result.Result = false;
        ctx.Result.Msg = message;
    }

    private static ResultSnapshot? ReadSaved(ProjectARVRReuslt? result)
    {
        JToken? saved = result?.CsvJsonReader is { } reader
            ? ObjectiveTestCsvRowCollector.ReadResult<JToken>(reader)
            : ObjectiveTestCsvRowCollector.ReadResult<JToken>(result?.ViewResultJson);
        try
        {
            return saved switch
            {
                JObject snapshot => snapshot.ToObject<ResultSnapshot>(),
                JArray groups => new ResultSnapshot(string.Empty, groups.ToObject<GroupResult[]>() ?? [], null),
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result)
    {
        if (ReadSaved(result) is not { Groups: { } groups } saved) return [];

        var rows = groups.SelectMany(group => ObjectiveTestCsvRowCollector.FromObject(group.Points.Select(PoiDynamicProcess.ToPoixyuvData), group.OutputKey)).ToList();
        if (saved.Ratio is { } ratio)
            rows.AddRange(ObjectiveTestCsvRowCollector.FromObject(new[] { ratio }, saved.OutputKey));
        return rows;
    }

    public override void Render(IProcessExecutionContext ctx)
    {
        if (ctx.ImageView == null) return;

        foreach (var group in ReadSaved(ctx.Result)?.Groups ?? [])
        {
            PoiOverlayStyle? style = group.Label switch
            {
                "背景光" => BackgroundStyle,
                "杂散光" => StrayLightStyle,
                _ => null
            };
            foreach (var point in group.Points)
            {
                string details = CVRawOpen.FormatMessage(Config.DisplayTemplate, point);
                string message = string.IsNullOrEmpty(details) ? group.Label : $"{group.Label}\n{details}";
                PoiOverlayRenderer.Add(ctx.ImageView, point.Point, message, style);
            }
        }
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        var output = new StringBuilder("杂散光关注点结果").AppendLine();
        var saved = ReadSaved(ctx.Result);
        var groups = saved?.Groups ?? [];
        if (saved?.Ratio is { } ratio)
        {
            output.AppendLine($"{MetricName} {ratio.Value.ToString("G", CultureInfo.CurrentCulture)}%（上限 {ratio.UpLimit:G}%）{(ratio.TestResult ? "PASS" : "FAIL")}");
            if (!groups.Any(group => group.Label == "背景光"))
                output.AppendLine("背景光（未配置，按 0 cd/m² 计算）");
        }
        foreach (var group in groups)
        {
            string mean = group.Points.Count > 0 ? $"，平均亮度 {Format(group.Points.Average(point => point.Y))} cd/m²" : string.Empty;
            output.AppendLine($"{group.Label}（{group.Points.Count} 个点{mean}）");
            foreach (var point in group.Points)
            {
                output.AppendLine($"{point.Name} X:{Format(point.X)} Y:{Format(point.Y)} Z:{Format(point.Z)} x:{Format(point.x)} y:{Format(point.y)} u:{Format(point.u)} v:{Format(point.v)} cct:{Format(point.CCT)} wave:{Format(point.Wave)}");
            }
        }
        AppendPlainText(paragraph, output.ToString(), foreground, fontSize);

        string Format(double value) => value.ToString(Config.ShowConfig);
    }
}
