using ColorVision.Engine;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using System.IO;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.BlackLuminance;

public sealed class BlackLuminanceProcess : ProcessWithRecipeBase<BlackLuminanceProcessConfig, BlackLuminanceRecipeConfig>
{
    private const string OutputKey = "BlackLuminance";
    private sealed record ResultSnapshot(ObjectiveTestItem MaximumLuminance, ObjectiveTestItem MinimumLuminance, ObjectiveTestItem? Ldark);

    internal LuminanceChromaticityBatchResults BatchResults { get; init; } = new();

    public override Task<bool> Execute(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
            return Task.FromResult(false);

        try
        {
            if (ctx.Batch == null)
                throw new InvalidDataException("黑态亮度缺少测量批次。");

            ctx.Result.FileName = ctx.GetMeasureResults().FirstOrDefault()?.FileUrl ?? ctx.Result.FileName;
            var luminances = new List<double>();
            var masters = BatchResults.ReadMasters?.Invoke(ctx.Batch.Id) ?? ctx.ReadMasterResults();
            foreach (var master in masters.Where(master => master.ImgFileType is ViewResultAlgType.POI_XYZ or ViewResultAlgType.POI_Y))
            {
                var points = BatchResults.ReadPoiRecord(ctx, master);
                if (points.Count == 0)
                    throw new InvalidDataException($"黑态亮度 POI 记录 {master.Id} 缺少实测点位。");

                luminances.AddRange(points.Select(LuminanceChromaticityBatchResults.ReadRawLuminance));
                if (string.IsNullOrWhiteSpace(ctx.Result.FileName))
                    ctx.Result.FileName = master.ImgFile;
            }

            if (luminances.Count == 0)
                throw new InvalidDataException("黑态亮度缺少 POI 实测结果。");

            var recipe = Config.RecipeConfig;
            var maximum = LuminanceChromaticityBatchResults.CreateLuminanceItem(nameof(ResultSnapshot.MaximumLuminance), luminances.Max(), recipe.MaximumLuminance);
            var minimum = LuminanceChromaticityBatchResults.CreateLuminanceItem(nameof(ResultSnapshot.MinimumLuminance), luminances.Min(), recipe.MinimumLuminance);
            var average = LuminanceChromaticityBatchResults.CreateLuminanceItem(nameof(ResultSnapshot.Ldark), luminances.Average(), recipe.Ldark);
            ctx.Result.ViewResultJson = JsonConvert.SerializeObject(new ResultSnapshot(maximum, minimum, average));
            KeyedTestResultDictionary.Set(ctx.ObjectiveTestResult.DynamicTestResults ??= new(), OutputKey, [maximum, minimum, average]);

            bool passed = maximum.TestResult && minimum.TestResult && average.TestResult;
            ctx.Result.Result &= passed;
            ctx.ObjectiveTestResult.TotalResult &= passed;
            return Task.FromResult(true);
        }
        catch (Exception error)
        {
            string message = $"黑态亮度解析失败：{error.Message}";
            ctx.Log.Error(message, error);
            Reject(ctx, message);
            return Task.FromResult(false);
        }
    }

    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
    {
        if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
            Reject(ctx, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "黑态亮度流程未成功完成。" : ctx.Result.Msg);
        return Task.FromResult(false);
    }

    private static void Reject(IProcessExecutionContext ctx, string message)
    {
        LuminanceChromaticityBatchResults.Reject(ctx, message);
        if (ctx.ObjectiveTestResult.DynamicTestResults is { } results)
        {
            foreach (string key in results.Keys.Where(key => KeyedTestResultDictionary.IsKey(key, OutputKey)).ToArray())
                results.Remove(key);
        }
    }

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
        GetObjectiveCsvRows<ResultSnapshot>(result, OutputKey);

    public override void Render(IProcessExecutionContext ctx)
    {
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson) ||
            JsonConvert.DeserializeObject<ResultSnapshot>(ctx.Result.ViewResultJson) is not { } result)
            return;

        var lines = new List<string> { "黑态亮度" };
        foreach (var item in new[] { result.MaximumLuminance, result.MinimumLuminance, result.Ldark })
        {
            if (item != null)
                lines.Add($"{item.Name}:{item.TestValue} {item.Unit} LowLimit:{item.LowLimit} UpLimit:{item.UpLimit},Result:{(item.TestResult ? "PASS" : "FAIL")}");
        }
        AppendPlainText(paragraph, string.Join(Environment.NewLine, lines), foreground, fontSize);
    }
}
