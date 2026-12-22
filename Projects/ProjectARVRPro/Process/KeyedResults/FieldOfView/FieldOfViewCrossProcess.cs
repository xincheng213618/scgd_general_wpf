using ColorVision.Engine;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using Newtonsoft.Json;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.W51;
using ProjectARVRPro.Recipe;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.KeyedResults.FieldOfView;

public sealed class FieldOfViewCrossRecipeConfig : W51RecipeConfig
{
    // Share only the three optCenter angles with the standalone recipe.
    internal OpticCenterRecipeConfig Center { get; } = new();

    [Category("光学中心"), DisplayName("十字水平倾角 (°)")]
    public RecipeBase OptCenterXTilt { get => Center.OptCenterXTilt; set { Center.OptCenterXTilt = value; OnPropertyChanged(); } }

    [Category("光学中心"), DisplayName("十字垂直倾角 (°)")]
    public RecipeBase OptCenterYTilt { get => Center.OptCenterYTilt; set { Center.OptCenterYTilt = value; OnPropertyChanged(); } }

    [Category("光学中心"), DisplayName("十字旋转角 (°)")]
    public RecipeBase OptCenterRotation { get => Center.OptCenterRotation; set { Center.OptCenterRotation = value; OnPropertyChanged(); } }

    [Category("光学中心"), DisplayName("十字中心 X (px)")]
    [Description("全图横坐标，按 X × K + B 判定。上下限均为 0 时不启用，单边为 0 时忽略该边。")]
    public RecipeBase OptCenterX { get => field; set { field = value; OnPropertyChanged(); } } = new();

    [Category("光学中心"), DisplayName("十字中心 Y (px)")]
    [Description("全图纵坐标，按 Y × K + B 判定。上下限均为 0 时不启用，单边为 0 时忽略该边。")]
    public RecipeBase OptCenterY { get => field; set { field = value; OnPropertyChanged(); } } = new();
}

public sealed class FieldOfViewCrossProcessConfig : ProcessConfigBase<FieldOfViewCrossRecipeConfig>
{
    [Category("输出配置"), DisplayName("FOV 输出 Key")]
    [Description("留空使用 W51。W51 和 White 同步写入旧版视场角字段。")]
    public string Key { get => field; set { field = value; OnPropertyChanged(); } } = W51ProcessConfig.DefaultKey;

    [Category("输出配置"), DisplayName("十字输出 Key")]
    [Description("留空使用 Optical_Center，同时写入旧版光学中心字段。")]
    public string CenterKey { get => field; set { field = value; OnPropertyChanged(); } } = OpticCenterProcessConfig.DefaultKey;

    [Category("显示配置"), DisplayName("绘制 FOV")]
    public bool DrawFovOverlay { get => field; set { field = value; OnPropertyChanged(); } } = true;

    [Category("显示配置"), DisplayName("标记十字中心")]
    public bool DrawCrossOverlay { get => field; set { field = value; OnPropertyChanged(); } } = true;
}

public sealed class FieldOfViewCrossProcess : ProcessWithRecipeBase<FieldOfViewCrossProcessConfig, FieldOfViewCrossRecipeConfig>
{
    private sealed record Snapshot(string FovKey, W51ViewTestResult Fov, OpticCenterTestResult Center, Point? CrossPosition)
    {
        // Keep recipe-adjusted values separate from the image position and the public three-angle result.
        public List<ObjectiveTestItem> Coordinates { get; init; } = [];
    }

    private string FovKey => KeyedTestResultDictionary.NormalizeKey(Config.Key, W51ProcessConfig.DefaultKey);
    private string CenterKey => OpticCenterProcessConfig.NormalizeKey(Config.CenterKey);

    public override Task<bool> Execute(IProcessExecutionContext ctx)
    {
        if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
            return Task.FromResult(false);

        string stage = "FOV + 十字";
        try
        {
            if (ctx.Batch == null)
                throw new InvalidDataException("缺少测量批次。");

            var masters = ctx.ReadMasterResults();
            var fov = RequireSingle(masters.Where(m => m.ImgFileType == ViewResultAlgType.FOV), "FOV");
            var cross = RequireSingle(masters.Where(m => OpticCenterBatchResults.IsRelevantCross(m) && m.TName != "ImageCenter"), "十字 FindCross（optCenter）");
            string? image = ResolveSource(ctx, fov, cross);
            if (!string.IsNullOrWhiteSpace(image))
                ctx.Result.FileName = image;

            stage = "FOV";
            var recipe = Config.RecipeConfig;
            var (view, fovPassed) = White51Process.Measure(ctx, masters.Where(m =>
                m.ImgFileType != ViewResultAlgType.FindLightArea || SameImage(m.ImgFile, image)), recipe);
            stage = "十字";
            var center = new OpticCenterTestResult { Key = CenterKey };
            bool centerPassed = OpticCenterBatchResults.Apply(ctx, [cross], center, recipe.Center, "F4", "degree", out var position);
            var snapshot = new Snapshot(FovKey, view, center, position);
            AddCoordinate(snapshot, nameof(recipe.OptCenterX), position?.X, recipe.OptCenterX);
            AddCoordinate(snapshot, nameof(recipe.OptCenterY), position?.Y, recipe.OptCenterY);

            // Publish only after both branches and the complete replay snapshot are available.
            stage = "FOV + 十字";
            ctx.Result.ViewResultJson = JsonConvert.SerializeObject(snapshot);
            White51Process.Publish(ctx.ObjectiveTestResult, snapshot.FovKey, view);
            OpticCenterProcess.Publish(ctx.ObjectiveTestResult, center);
            ctx.Result.Result &= fovPassed && centerPassed && snapshot.Coordinates.All(item => item.TestResult);
            return Task.FromResult(true);
        }
        catch (Exception error)
        {
            string message = $"{stage} 解析失败：{error.Message}";
            ctx.Log.Error(message, error);
            Reject(ctx, message);
            return Task.FromResult(false);
        }
    }

    private static void AddCoordinate(Snapshot snapshot, string name, double? measured, RecipeBase recipe)
    {
        if (recipe.Min == 0 && recipe.Max == 0) return;
        if (measured == null)
            throw new InvalidDataException("已启用十字中心坐标卡控，FindCross 缺少有效的全图中心坐标 center.x / center.y。");
        if (!double.IsFinite(recipe.Min) || !double.IsFinite(recipe.Max)
            || (recipe.Min != 0 && recipe.Max != 0 && recipe.Min > recipe.Max))
            throw new InvalidDataException($"十字中心 {name} 的配方限值无效。");
        snapshot.Coordinates.Add(OpticCenterBatchResults.Build(name, measured.Value, recipe, "0.####", "px"));
    }

    private static AlgResultMasterModel RequireSingle(IEnumerable<AlgResultMasterModel> matches, string name)
    {
        var records = matches.Take(2).ToArray();
        return records.Length switch
        {
            0 => throw new InvalidDataException($"缺少 {name} 记录。"),
            1 => records[0],
            _ => throw new InvalidDataException($"同批存在多条 {name} 记录，无法确定唯一测量。")
        };
    }

    private static string? ResolveSource(IProcessExecutionContext ctx, AlgResultMasterModel fov, AlgResultMasterModel cross)
    {
        if (!SameImage(fov.ImgFile, cross.ImgFile))
            throw new InvalidDataException($"FOV 记录 {fov.Id} 和十字记录 {cross.Id} 的源图不同。");
        if (!string.IsNullOrWhiteSpace(fov.ImgFile) && !string.IsNullOrWhiteSpace(cross.ImgFile))
            return fov.ImgFile;

        // Older records may omit ImgFile. Do not guess which image to use in a multi-capture batch.
        string? source = string.IsNullOrWhiteSpace(fov.ImgFile) ? cross.ImgFile : fov.ImgFile;
        foreach (var image in ctx.GetMeasureResults())
        {
            if (string.IsNullOrWhiteSpace(image.FileUrl)) continue;
            if (!SameImage(source, image.FileUrl))
                throw new InvalidDataException("批次有多张图像，无法确认 FOV 和十字来自同一张图。");
            source = image.FileUrl;
        }
        return source;
    }

    private static bool SameImage(string? left, string? right) =>
        string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)
        || string.Equals(left.Trim().Replace('/', '\\'), right.Trim().Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
    {
        if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
            Reject(ctx, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "FOV + 十字流程未成功完成。" : ctx.Result.Msg);
        return Task.FromResult(false);
    }

    private void Reject(IProcessExecutionContext ctx, string message)
    {
        FovBatchResults.Reject(ctx, FovKey, message, isWhite51: true);
        OpticCenterProcess.ClearOutput(ctx.ObjectiveTestResult, CenterKey);
    }

    public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result)
    {
        var snapshot = result?.CsvJsonReader is { } reader
            ? ObjectiveTestCsvRowCollector.ReadResult<Snapshot>(reader)
            : ObjectiveTestCsvRowCollector.ReadResult<Snapshot>(result?.ViewResultJson);
        if (snapshot is not { Fov: not null, Center: not null }) return [];

        var centerItems = OpticCenterBatchResults.GetItems(snapshot.Center).Concat(snapshot.Coordinates);
        return [.. ObjectiveTestCsvRowCollector.FromObject(snapshot.Fov, snapshot.FovKey),
            .. ObjectiveTestCsvRowCollector.FromObject(centerItems, snapshot.Center.GetOutputKey())];
    }

    public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
    {
        var output = new StringBuilder("FOV + 十字");
        foreach (var row in GetObjectiveCsvRows(ctx.Result))
        {
            string unit = row.Unit == "degree" ? "°" : $" {row.Unit}";
            output.AppendLine().Append($"{row.TestScreen} · {row.TestItem}  {row.MetricValue}{unit}  [{row.LowerLimit}, {row.UpperLimit}]  {row.TestResult}");
        }
        AppendPlainText(paragraph, output.ToString(), foreground, fontSize);
    }

    public override void Render(IProcessExecutionContext ctx)
    {
        var draw = ctx.ImageView.EditorContext.DrawEditorContext;
        AlgorithmResultOverlay.ClearTagged(draw, AlgorithmResultOverlay.FindCrossTag);
        var snapshot = ObjectiveTestCsvRowCollector.ReadResult<Snapshot>(ctx.Result.ViewResultJson);
        if (snapshot?.Fov == null)
        {
            AlgorithmResultOverlay.ClearTagged(draw, AlgorithmResultOverlay.FovTag);
            return;
        }
        White51Process.RenderFov(ctx, snapshot.Fov, Config.DrawFovOverlay);
        if (!Config.DrawCrossOverlay || snapshot.CrossPosition is not Point center) return;

        double zoom = AlgorithmResultOverlay.GetZoom(draw);
        double arm = 12 / zoom;
        var pen = new Pen(Brushes.Orange, 2 / zoom);
        AlgorithmResultOverlay.AddLine(draw, new Point(center.X - arm, center.Y), new Point(center.X + arm, center.Y), pen, AlgorithmResultOverlay.FindCrossTag);
        AlgorithmResultOverlay.AddLine(draw, new Point(center.X, center.Y - arm), new Point(center.X, center.Y + arm), pen, AlgorithmResultOverlay.FindCrossTag);
    }
}
