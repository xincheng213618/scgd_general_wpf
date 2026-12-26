using ColorVision.Common.MVVM;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.WhiteFrameChromaticAberration;
using ColorVision.ImageEditor.Algorithms;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.OpticCenter;

public enum WhiteFrameJudgmentSide
{
    [Description("左右取较大值")]
    Maximum,
    [Description("仅左侧")]
    Left,
    [Description("仅右侧")]
    Right
}

public sealed class WhiteFrameChromaticAberrationRecipeConfig : ViewModelBase, IRecipeConfig
{
    [DisplayName("色差上限 (°)"), Description("判定使用严格小于，默认 0.18°。")]
    public double UpperLimitDegrees { get => upperLimitDegrees; set { upperLimitDegrees = value; OnPropertyChanged(); } }
    private double upperLimitDegrees = 0.18;

    [DisplayName("判定侧"), Description("默认左右分别计算后取较大值，规格只指定一侧时选择对应侧。")]
    public WhiteFrameJudgmentSide Side { get => side; set { side = value; OnPropertyChanged(); } }
    private WhiteFrameJudgmentSide side;

    [DisplayName("修正系数 K"), Description("修正值 = 实测角差 × K + B。K 必须为正数，默认 1。")]
    public double Fix { get => fix; set { fix = value; OnPropertyChanged(); } }
    private double fix = 1;

    [DisplayName("修正偏置 B (°)"), Description("线性修正偏置（°），默认 0。")]
    public double B { get => offsetB; set { offsetB = value; OnPropertyChanged(); } }
    private double offsetB;
}

public sealed class WhiteFrameChromaticAberrationProcessConfig : ProcessConfigBase<WhiteFrameChromaticAberrationRecipeConfig>
{
    [Category("导出配置"), DisplayName("输出 Key"), Description("结果与 CSV 的测试画面名称，默认为 LCA。")]
    public string OutputKey { get => outputKey; set { outputKey = value; OnPropertyChanged(); } }
    private string outputKey = "LCA";

    [Category("显示配置"), DisplayName("绘制测量线"), Description("在结果图上绘制采样带内的 R/G/B 左右实测线位。")]
    public bool DrawLines { get => drawLines; set { drawLines = value; OnPropertyChanged(); } }
    private bool drawLines = true;
}

public sealed class WhiteFrameChromaticAberrationViewResult
{
    public ObjectiveTestItem? DeltaA { get; set; }
    public WhiteFrameChromaticAberrationResult? Measurement { get; set; }
    public string? Error { get; set; }
}

public sealed class WhiteFrameChromaticAberrationProcess : ProcessWithRecipeBase<WhiteFrameChromaticAberrationProcessConfig, WhiteFrameChromaticAberrationRecipeConfig>
{
    internal string OutputKey => KeyedTestResultDictionary.NormalizeKey(Config.OutputKey, "LCA");

    public override Task<bool> Execute(IProcessExecutionContext ctx)
    {
        if (ctx?.Batch == null || ctx.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);
        var saved = new WhiteFrameChromaticAberrationViewResult();
        try
        {
            var matches = ctx.ReadMasterResults().Where(result => result.BatchId == ctx.Batch.Id
                && result.ImgFileType == ViewResultAlgType.WhiteFrameChromaticAberration
                && WhiteFrameChromaticAberrationHistory.IsSupportedVersion(result.version)).ToArray();
            if (matches.Length != 1 || matches[0].Id <= 0 || matches[0].ResultCode != 0)
                throw new InvalidDataException("当前批次必须有且仅有一条成功的白框色差结果。");
            var master = matches[0];
            var measurement = WhiteFrameChromaticAberrationHistory.Read(ctx.ReadDetails(DeatilCommonDao.Instance, master.Id), master.Id);
            saved.Measurement = measurement;
            ctx.Result.FileName = master.ImgFile;
            ctx.Result.ImageWidth = measurement.ImageWidth;
            ctx.Result.ImageHeight = measurement.ImageHeight;
            saved.DeltaA = CreateDeltaA(measurement.LeftSeparationDegrees, measurement.RightSeparationDegrees, Config.RecipeConfig);
            ctx.Result.Result &= saved.DeltaA.TestResult;
            ctx.ObjectiveTestResult.TotalResult &= saved.DeltaA.TestResult;
            ctx.Result.ViewResultJson = JsonConvert.SerializeObject(saved);
            ctx.ObjectiveTestResult.DynamicTestResults ??= new();
            KeyedTestResultWriter.Write(ctx.ObjectiveTestResult.DynamicTestResults, OutputKey, new() { saved.DeltaA }, "LCA");
            return Task.FromResult(true);
        }
        catch (Exception error)
        {
            ctx.Log?.Error("白框色差解析失败", error);
            return Fail(ctx, saved, error.Message);
        }
    }

    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx) => ctx?.Result == null || ctx.ObjectiveTestResult == null
        ? Task.FromResult(false) : Fail(ctx, new(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "白框色差流程未成功完成。" : ctx.Result.Msg);

    internal static ObjectiveTestItem CreateDeltaA(double? left, double? right, WhiteFrameChromaticAberrationRecipeConfig recipe)
    {
        if (left is not double leftDegrees || right is not double rightDegrees || !double.IsFinite(leftDegrees)
            || !double.IsFinite(rightDegrees) || leftDegrees < 0 || rightDegrees < 0)
            throw new InvalidDataException("缺少有效的角度结果，请先设置当前相机的角度标定。");
        double upperLimit = recipe.UpperLimitDegrees;
        if (!double.IsFinite(upperLimit) || upperLimit <= 0) throw new InvalidDataException("白框色差上限必须是正数。");
        if (!double.IsFinite(recipe.Fix) || recipe.Fix <= 0 || !double.IsFinite(recipe.B))
            throw new InvalidDataException("白框色差修正系数 K 必须是有限正数，偏置 B 必须是有限数。");
        double rawValue = recipe.Side switch
        {
            WhiteFrameJudgmentSide.Left => leftDegrees,
            WhiteFrameJudgmentSide.Right => rightDegrees,
            WhiteFrameJudgmentSide.Maximum => Math.Max(leftDegrees, rightDegrees),
            _ => throw new InvalidDataException("未知的白框色差判定侧。")
        };
        double value = rawValue * recipe.Fix + recipe.B;
        if (!double.IsFinite(value) || value < 0)
            throw new InvalidDataException("白框色差修正后数值无效，请检查修正系数 K 和偏置 B。");
        return new() { Name = "DeltaA", Unit = "degree", Value = value, TestValue = value.ToString("R", CultureInfo.InvariantCulture),
            UpLimit = upperLimit, ExclusiveUpperLimit = true };
    }

    internal ObjectiveTestItem RecordUnavailable(ObjectiveTestResult result)
    {
        double limit = Config.RecipeConfig.UpperLimitDegrees;
        var item = new ObjectiveTestItem { Name = "DeltaA", Unit = "degree", MeasurementUnavailable = true,
            UpLimit = double.IsFinite(limit) && limit > 0 ? limit : 0, ExclusiveUpperLimit = true };
        result.TotalResult = false;
        result.DynamicTestResults ??= new();
        KeyedTestResultWriter.Write(result.DynamicTestResults, OutputKey, new() { item }, "LCA");
        return item;
    }

    private Task<bool> Fail(IProcessExecutionContext ctx, WhiteFrameChromaticAberrationViewResult saved, string message)
    {
        saved.DeltaA = RecordUnavailable(ctx.ObjectiveTestResult);
        saved.Error = message;
        if (saved.Measurement == null)
        {
            ctx.Result.FileName = null;
            ctx.Result.ImageWidth = null;
            ctx.Result.ImageHeight = null;
        }
        ctx.Result.Result = false;
        ctx.Result.Msg = message;
        ctx.Result.ViewResultJson = JsonConvert.SerializeObject(saved);
        return Task.FromResult(false);
    }

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result)
        => GetObjectiveCsvRows<WhiteFrameChromaticAberrationViewResult>(result, OutputKey);

    public override void Render(IProcessExecutionContext ctx)
    {
        if (ctx.ImageView == null) return;
        var saved = string.IsNullOrWhiteSpace(ctx.Result?.ViewResultJson)
            ? null : JsonConvert.DeserializeObject<WhiteFrameChromaticAberrationViewResult>(ctx.Result.ViewResultJson);
        WhiteFrameChromaticAberrationOverlayRenderer.Render(ctx.ImageView, Config.DrawLines ? saved?.Measurement : null);
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
        if (JsonConvert.DeserializeObject<WhiteFrameChromaticAberrationViewResult>(ctx.Result.ViewResultJson) is not { } result) return;
        var lines = new List<string> { "白框横向色差" };
        if (result.Measurement is { } measurement)
        {
            lines.Add($"红蓝分离 左 {measurement.LeftSeparationPx:F4} px，右 {measurement.RightSeparationPx:F4} px");
            lines.AddRange(measurement.QualityWarnings);
            if (measurement.LeftSeparationDegrees.HasValue)
            {
                lines.Add($"色差 左 {measurement.LeftSeparationDegrees:F5}°，右 {measurement.RightSeparationDegrees:F5}°");
                lines.Add($"水平 FOV  R {measurement.Red.HorizontalFovDegrees:F5}°，G {measurement.Green.HorizontalFovDegrees:F5}°，B {measurement.Blue.HorizontalFovDegrees:F5}°");
            }
        }
        if (result.DeltaA is { MeasurementUnavailable: false } delta)
            lines.Add($"Δa {delta.Value:F5}°，要求 < {delta.UpLimit:G}°，{(delta.TestResult ? "PASS" : "FAIL")}");
        if (result.Error != null) lines.Add(result.Error);
        AppendPlainText(paragraph, string.Join("\n", lines), foreground, fontSize);
    }
}
