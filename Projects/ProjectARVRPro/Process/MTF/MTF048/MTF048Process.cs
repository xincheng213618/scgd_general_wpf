using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.MTF.MTF048;

public sealed class MTFH048Process() : MTF048Process("MTFH");
public sealed class MTFV048Process() : MTF048Process("MTFV");

public abstract class MTF048Process(string axis) : ProcessWithRecipeBase<MTF048ProcessConfig, MTF048RecipeConfig>
{
    private sealed record Point(MTFItem Source, double Module, double? Reference);
    private sealed record Snapshot(string OutputKey, Point[] Points, ObservableCollection<ObjectiveTestItem> Items)
    {
        public Mtf048Result? Summary { get; set; }

        public Mtf048AxisResult MeasureAxis()
        {
            double[] module = Points.Select(p => p.Module).ToArray();
            double?[] waveguide = Points.Select((p, i) => p.Reference.HasValue ? (double?)Items[i].Value : null).ToArray();
            int lowest = Array.IndexOf(module, module.Min());
            var moduleMin = new Mtf048Minimum(Items[lowest].Name, module[lowest]);
            Mtf048Minimum? waveguideMin = null;
            if (waveguide.All(v => v.HasValue))
            {
                var lowestPoint = Items.MinBy(item => item.Value)!;
                waveguideMin = new(lowestPoint.Name, lowestPoint.Value);
            }
            return new(OutputKey, module, waveguide, moduleMin, waveguideMin);
        }
    }

    private string OutputKey => KeyedTestResultDictionary.NormalizeKey(Config.OutputKey, axis);
    private bool Horizontal => axis == "MTFH";

    public override Task<bool> Execute(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);
        try
        {
            if (ctx.Batch == null) throw new InvalidDataException("缺少测量批次。");
            var sources = ctx.ReadMasterResults().Where(m => m.ImgFileType == ViewResultAlgType.MTF && m.version == "2.0" &&
                (string.IsNullOrWhiteSpace(Config.ResultName) || KeyedTestResultDictionary.IsKey(m.TName, Config.ResultName.Trim()))).ToList();
            if (sources.Count != 1)
                throw new InvalidDataException($"匹配到 {sources.Count} 条 MTF 2.0 结果，请核对本方向的结果名称。");
            var master = sources[0];
            if (master.ResultCode is int status && status != 0)
                throw new InvalidDataException($"MTF 结果 {master.Id} 执行失败，ResultCode={status}。");
            var details = ctx.ReadDetails(DeatilCommonDao.Instance, master.Id);
            if (details.Count != 1 || new MTFDetailViewReslut(details[0]).MTFResult?.result is not { Count: > 0 } rows)
                throw new InvalidDataException("缺少单方向条纹测量明细，请检查 MTF 2.0 的 result 和结果文件。");

            var byName = rows.Where(row => !string.IsNullOrWhiteSpace(row?.name))
                .ToLookup(row => row.name.Trim(), StringComparer.OrdinalIgnoreCase);
            // Use the same ratio/percentage conversion as the flat MTF parser, before dividing by the optical engine.
            var input = new MTFProcessConfig { InputScale = Config.InputScale, RecipeScale = MtfScale.Ratio };
            var correction = new MtfRecipeCorrection(master, ctx.Log, input);
            var points = Config.GetPoints();
            var calibration = ctx.ObjectiveTestResult.OpticalCalibration;
            if (calibration?.GetError() is { } errorMessage)
                throw new InvalidDataException(errorMessage);
            var saved = new Snapshot(OutputKey, new Point[points.Length], []);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < points.Length; i++)
            {
                var (key, reference, recipe) = points[i];
                if (calibration?.Points is { Count: 9 } shared)
                    reference = Horizontal ? shared[i].H : shared[i].V;
                string name = $"{axis}{i + 1}";
                if (string.IsNullOrWhiteSpace(key) || !keys.Add(key.Trim()))
                    throw new InvalidDataException($"{name} 解析点名为空或重复。");
                if (recipe == null || !double.IsFinite(recipe.Min) || !double.IsFinite(recipe.Max) ||
                    recipe.Min < 0 || recipe.Max < 0 || (recipe.Max > 0 && recipe.Max <= recipe.Min))
                    throw new InvalidDataException($"{name} 上下限须为非负比例，上限须大于下限或填 0 表示不限。");
                if (reference is double baseline && (!double.IsFinite(baseline) || baseline <= 0 || baseline > 1))
                    throw new InvalidDataException($"{name} 光机基准须大于 0 且不超过 1，不扣除光机时请留空。");

                var matches = byName[key.Trim()].ToArray();
                if (matches.Length != 1 || matches[0].mtfValue is not double measured)
                    throw new InvalidDataException($"{name} 测量点 [{key}] 缺失、重复或无实测值。");
                double module = correction.Apply(measured, recipe, key);
                double value = reference.HasValue ? module / reference.Value : module;
                if (!double.IsFinite(value))
                    throw new InvalidDataException($"{name} 光机基准导致计算结果无效。");
                saved.Points[i] = new Point(matches[0], module, reference);
                saved.Items.Add(new ObjectiveTestItem
                {
                    Name = name, Value = value, TestValue = value.ToString("G", CultureInfo.InvariantCulture),
                    Unit = string.Empty, LowLimit = recipe.Min, UpLimit = recipe.Max, ExclusiveLowerLimit = true
                });
            }

            var objective = ctx.ObjectiveTestResult;
            var summary = (objective.Mtf048 ?? new Mtf048Result()).WithAxis(Horizontal, saved.OutputKey, saved.MeasureAxis());
            // Each step exports just its own axis; the completing step also stores the pair's minima for replay.
            saved.Summary = Horizontal ? summary with { V = null } : summary with { H = null };
            ctx.Result.FileName = ctx.GetMeasureResults().FirstOrDefault()?.FileUrl ?? master.ImgFile;
            ctx.Result.ViewResultJson = JsonConvert.SerializeObject(saved);
            KeyedTestResultDictionary.Set(objective.DynamicTestResults ??= new(), saved.OutputKey, saved.Items);
            objective.Mtf048 = summary;
            bool passed = saved.Items.All(item => item.TestResult);
            ctx.Result.Result &= passed;
            ctx.ObjectiveTestResult.TotalResult &= passed;
            return Task.FromResult(true);
        }
        catch (Exception error)
        {
            ctx.Log.Error($"{axis} 048 解析失败", error);
            return Reject(ctx, $"{axis} 048 解析失败：{error.Message}");
        }
    }

    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);
        return Reject(ctx, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? $"{axis} 048 流程未完成。" : ctx.Result.Msg);
    }

    private Task<bool> Reject(IProcessExecutionContext ctx, string message)
    {
        FixedMtfMeasurements.MarkFailed(ctx, message);
        var results = ctx.ObjectiveTestResult.DynamicTestResults;
        if (results?.Keys.FirstOrDefault(k => KeyedTestResultDictionary.IsKey(k, OutputKey)) is { } key)
            results.Remove(key);
        if (ctx.ObjectiveTestResult.Mtf048 is { } existing)
        {
            var remaining = existing.WithAxis(Horizontal, OutputKey, null);
            ctx.ObjectiveTestResult.Mtf048 = remaining.H == null && remaining.V == null ? null : remaining;
        }
        return Task.FromResult(false);
    }

    private static Snapshot? ReadSaved(ProjectARVRReuslt result) => result.CsvJsonReader is { } reader
        ? ObjectiveTestCsvRowCollector.ReadResult<Snapshot>(reader)
        : ObjectiveTestCsvRowCollector.ReadResult<Snapshot>(result.ViewResultJson);

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
        GetObjectiveCsvRows(result, includeOverall: true);

    internal static IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result, bool includeOverall)
    {
        if (ReadSaved(result) is not { } saved) return [];
        var judged = ObjectiveTestCsvRowCollector.FromObject(saved.Items, saved.OutputKey);
        return saved.Summary == null ? judged : [.. judged, .. saved.Summary.GetRows(includeOverall)];
    }

    public override void Render(IProcessExecutionContext ctx)
    {
        if (ctx.ImageView == null || ReadSaved(ctx.Result) is not { } saved) return;
        for (int i = 0; i < saved.Points.Length; i++)
        {
            var source = saved.Points[i].Source;
            var overlay = new MTFItem { x = source.x, y = source.y, w = source.w, h = source.h, mtfValue = saved.Items[i].Value };
            if (ProcessExtensions.TryCreateMtfOverlay(overlay, i + 1, "F4", out var rectangle))
                ctx.ImageView.AddVisual(rectangle);
        }
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        if (ReadSaved(ctx.Result) is not { } saved) return;
        var lines = new List<string> { $"{saved.OutputKey}  048   K/B 修正模组值，选填光机基准后再相除" };
        if (saved.Summary is { } summary && (summary.H ?? summary.V) is { } current)
        {
            string direction = summary.H != null ? "水平 H（竖条纹）" : "垂直 V（横条纹）";
            lines.Add($"{direction}  模组最小值 {Minimum(current.ModuleMin)}    波导最小值 {Minimum(current.WaveguideMin)}");
            if (summary.ModuleMin != null)
                lines.Add($"整体 18 点  模组最小值 {Minimum(summary.ModuleMin)}    波导最小值 {Minimum(summary.WaveguideMin)}");
        }
        for (int i = 0; i < saved.Items.Count; i++)
        {
            var item = saved.Items[i];
            var point = saved.Points[i];
            string formula = point.Reference is double baseline ? $"{point.Module:G6} ÷ {baseline:G6} = " : "";
            string range = item.UpLimit > 0 ? $"{item.LowLimit:G} < x ≤ {item.UpLimit:G}" : $"x > {item.LowLimit:G}";
            lines.Add($"{item.Name}  {point.Source.name}  {formula}{item.Value:G6}  ({range})  {(item.TestResult ? "PASS" : "FAIL")}");
        }
        AppendPlainText(paragraph, string.Join(Environment.NewLine, lines), foreground, fontSize);
    }

    private static string Minimum(Mtf048Minimum? min) => min == null ? "—（基准不全）" : $"{min.Value:G6} ({min.Point})";
}
