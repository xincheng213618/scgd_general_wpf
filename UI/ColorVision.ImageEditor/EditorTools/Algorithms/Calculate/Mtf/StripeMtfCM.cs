using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using ColorVision.UI.Menus;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ColorConversionCodes = OpenCvSharp.ColorConversionCodes;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;

internal static class StripeMtfImageViewRunner
{
    internal const string OverlayName = "ImageView.StripeMtf.Result";
    private sealed class State
    {
        public IDisposable? Overlay { get; set; }
    }
    private static readonly ConditionalWeakTable<ImageProcessingContext, State> States = new();

    internal static MtfRoi[] Capture(IEnumerable<IRectangle> rectangles, double dpiX, double dpiY)
    {
        double sx = LuminousAreaDetector.GetDipToPixelScale(dpiX), sy = LuminousAreaDetector.GetDipToPixelScale(dpiY);
        return rectangles.Select((rectangle, index) =>
        {
            if (rectangle is DrawingVisualBase drawing && drawing.BaseAttribute is RegionProperties region && region.Rotation != 0)
                throw new ArgumentException("MTF 测量框不支持旋转，请使用与图像坐标轴平行的矩形。");
            Rect r = rectangle.Rect;
            if (r.IsEmpty || !new[] { r.Left, r.Top, r.Right, r.Bottom }.All(double.IsFinite)) throw new ArgumentException("MTF 测量框无效。");
            string name = rectangle is DVRectangleText text && !string.IsNullOrWhiteSpace(text.Attribute.Text) ? text.Attribute.Text : $"P_{index}";
            int x = checked((int)Math.Floor(r.Left * sx)), y = checked((int)Math.Floor(r.Top * sy));
            return new MtfRoi(name, x, y, checked((int)Math.Ceiling(r.Right * sx) - x), checked((int)Math.Ceiling(r.Bottom * sy) - y));
        }).ToArray();
    }

    public static void ShowOptions(EditorContext editor, IEnumerable<IRectangle> rectangles) => _ = StartAsync(editor, rectangles, null, null);

    internal static Task RunCurrentAsync(EditorContext editor, StripeMtfParameters draft, AnalysisWorkbenchReport report, RoiRect? roi = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(report);
        return StartAsync(editor, editor.DrawEditorContext.DrawingVisualLists.OfType<IRectangle>(), draft, report, roi);
    }

    private static async Task StartAsync(EditorContext editor, IEnumerable<IRectangle> rectangles, StripeMtfParameters? inlineDraft,
        AnalysisWorkbenchReport? report, RoiRect? roi = null)
    {
        ImageProcessingContext image = editor.ProcessingContext;
        DrawEditorContext draw = editor.DrawEditorContext;
        State state = States.GetValue(image, static _ => new());
        long request = AlgorithmResultOverlay.BeginRequest(draw, OverlayName);
        state.Overlay?.Dispose(); state.Overlay = null;
        long revision = image.ImageRevision; Guid document = image.DocumentInstanceId;
        try
        {
            MtfRoi[] selected = roi is { } area
                ? [new("ROI", area.X, area.Y, area.Width, area.Height)]
                : Capture(rectangles, image.Config.GetProperties<double>(ImageViewPropertyKeys.DpiX), image.Config.GetProperties<double>(ImageViewPropertyKeys.DpiY));
            if (inlineDraft != null)
            {
                await SubmitAsync(inlineDraft);
                return;
            }

            var dialogDraft = LocalAlgorithmPreferences.Current.Create<StripeMtfParameters>();
            PropertyEditorWindow dialog = new(dialogDraft, PropertyEditorEditMode.Transactional)
            { Title = LocalizedText.Get("条纹 MTF（H / V / 四部）"), Owner = editor.OwnerWindow, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            dialog.Submitted += (_, _) => _ = SubmitAsync(dialogDraft);
            dialog.ShowDialog();

            async Task SubmitAsync(StripeMtfParameters draft)
            {
                if (!IsCurrent(image, draw, document, revision, request)) return;
                try
                {
                    StripeMtfParameters options = StripeMtfParameters.FromJson(draft.ToJson().ToString());
                    var scope = TransientRoiSelectionSession.CaptureSourceScope(image) ?? throw new InvalidOperationException("请先打开原始图像。");
                    var provider = image.LuminanceSource;
                    var luminance = await ImageAlgorithmInputFactory.TryAcquireLuminanceAsync(image, scope, default);
                    using var plane = luminance?.Image;
                    if (!IsCurrent(image, draw, document, revision, request)) return;
                    using var lease = luminance == null ? image.AcquireImageFrame() ?? throw new InvalidOperationException("请先打开原始图像。") : null;
                    int width = plane?.Width ?? lease!.Image.cols, height = plane?.Height ?? lease!.Image.rows;
                    MtfRoi[] regions = selected.Length > 0 ? selected : [new("Center", 0, 0, width, height)];
                    StripeMtfAnalyzer.ValidateRegions(regions, width, height);
                    LocalAlgorithmPreferences.Current.Commit(options);

                    // WPF stores RGB pixels in their original order. Preserve the historical histogram conversions.
                    bool rgb = options.Method == StripeMtfMethod.PeriodProfile && lease?.Image.channels == 3
                        && image.CaptureSourceState()?.Source is BitmapSource bitmap
                        && (bitmap.Format == PixelFormats.Rgb48 || bitmap.Format == PixelFormats.Rgb24);
                    var signal = new StripeMtfSignal(luminance != null, lease?.Image.channels == 1,
                        rgb ? ColorConversionCodes.RGB2GRAY : ColorConversionCodes.BGR2GRAY);
                    Stopwatch watch = Stopwatch.StartNew();
                    JObject result = await Task.Run(() => luminance != null
                        ? StripeMtfAnalyzer.CalculateLuminance(luminance, options, regions)
                        : StripeMtfAnalyzer.Calculate(lease!.Image, options, regions, signal.Conversion));
                    watch.Stop();
                    if (!IsCurrent(image, draw, document, revision, request) || !ReferenceEquals(provider, image.LuminanceSource)) return;
                    using AlgorithmResult overlay = CreateOverlay(result, options.PercentageDisplay);
                    state.Overlay = AlgorithmOverlayRenderer.Apply(image, draw, overlay);
                    Present(editor, new(image, scope), signal, result, options, watch.Elapsed.TotalMilliseconds, report);
                }
                catch (Exception error)
                {
                    if (IsCurrent(image, draw, document, revision, request)) ShowFailure(error.Message, LocalizedText.Get("条纹 MTF"));
                }
            }
        }
        catch (Exception error) { ShowFailure(error.Message, LocalizedText.Get("条纹 MTF")); }

        void ShowFailure(string message, string title)
        {
            if (report != null) report(message, true, null);
            else MessageBox.Show(editor.OwnerWindow, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal static bool IsCurrent(ImageProcessingContext image, DrawEditorContext draw, Guid document, long revision, long request) =>
        image.DocumentInstanceId == document && image.IsCurrentImageRevision(revision) && AlgorithmResultOverlay.IsCurrentRequest(draw, OverlayName, request);

    private static void Present(EditorContext editor, CurveSource source, StripeMtfSignal signal, JObject result,
        StripeMtfParameters options, double elapsedMs, AnalysisWorkbenchReport? report)
    {
        void ShowDetails()
        {
            var window = new StripeMtfResultWindow(result, options, elapsedMs) { Owner = editor.OwnerWindow };
            window.EnableReview(source, options, signal);
            window.Show();
        }
        if (report == null) ShowDetails();
        else report(signal.Label + " · " + BuildSummary(result, options, elapsedMs), false, ShowDetails, CollectMetrics(result, options));
    }

    private static List<AnalysisWorkbenchMetric> CollectMetrics(JObject result, StripeMtfParameters options)
    {
        string unit = options.PercentageDisplay ? "%" : "";
        var rows = (JArray)result[options.IsFourPart ? "resultChild" : "result"]!;
        List<AnalysisWorkbenchMetric> metrics = [];
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            string prefix = $"ROI{i + 1}";
            if (options.IsFourPart)
            {
                metrics.Add(new(prefix + "_H", row.Value<double?>("horizontalAverage"), unit));
                metrics.Add(new(prefix + "_V", row.Value<double?>("verticalAverage"), unit));
                metrics.Add(new(prefix + "_AVG", row.Value<double?>("Average"), unit));
            }
            else metrics.Add(new(prefix + "_MTF", row.Value<double?>("mtfValue"), unit));
        }
        return metrics;
    }

    internal static string BuildSummary(JObject result, StripeMtfParameters options, double elapsedMs)
    {
        string unit = options.PercentageDisplay ? "%" : string.Empty;
        string Format(JToken row, string key) => $"{row.Value<double>(key):F4}{unit}";
        JArray rows = (JArray)result[options.IsFourPart ? "resultChild" : "result"]!;
        string heading = StripeMtfResultWindow.BuildHeading(result, options, elapsedMs);
        var values = rows.Take(4).Select(row => options.IsFourPart
            ? $"{row["name"]}   H {Format(row, "horizontalAverage")}   V {Format(row, "verticalAverage")}   AVG {Format(row, "Average")}"
            : $"{row["name"]}   {Format(row, "mtfValue")}");
        return heading + Environment.NewLine + string.Join(Environment.NewLine, values) + (rows.Count > 4 ? "\n…" : "");
    }

    internal static AlgorithmResult CreateOverlay(JObject result, bool percentage)
    {
        List<AlgorithmGeometry> geometry = new(); List<AlgorithmOverlayItem> items = new();
        int index = 0;
        foreach (JToken item in result["result"]!)
        {
            string id = $"mtf-{index++}";
            double x = item.Value<double>("x"), y = item.Value<double>("y");
            geometry.Add(new(id, AlgorithmGeometryKind.Rectangle, [new(x, y), new(x + item.Value<double>("w"), y + item.Value<double>("h"))]));
            items.Add(new(id, new(Stroke: "#FFFF5050", Label: $"{item.Value<string>("name")}  {item.Value<double>("mtfValue"):F4}{(percentage ? "%" : "")}")));
        }
        return new AlgorithmResult { Status = AlgorithmResultStatus.Succeeded, Artifacts =
            [new AlgorithmGeometryArtifact("MTF rectangles", AlgorithmCoordinateSpace.Pixel, geometry), new AlgorithmOverlayArtifact(OverlayName, AlgorithmOverlayLifetime.Transient, items)] };
    }
}

public sealed class CMStripeMtf(EditorContext editor) : IIEditorToolContextMenu
{
    private const string ActionId = "StripeMtf.Local";

    public List<MenuItemMetadata> GetContextMenuItems() => [new()
    {
        OwnerGuid = AlgorithmMenuGroups.ImageQuality.Id, GuidId = ActionId, Order = 12,
        Header = LocalizedText.Get("条纹 MTF（H / V / 四部）…"),
        Command = new RelayCommand(_ => AnalysisWorkbenchTool.Open(editor.ProcessingContext, WorkbenchMode.Analysis, ActionId))
    }];
}

public sealed class DVCMStripeMtf(EditorContext editor) : IDVContextMenu
{
    public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.ImageQuality;

    public Type ContextType => typeof(IRectangle);
    public IEnumerable<MenuItem> GetContextMenuItems(object obj)
    {
        if (obj is not IRectangle rectangle) return [];
        MenuItem item = new() { Header = LocalizedText.Get("条纹 MTF（H / V / 四部）…") };
        item.Click += (_, _) => StripeMtfImageViewRunner.ShowOptions(editor, [rectangle]);
        return [item];
    }
}
