using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SFR;

public sealed class SFREditorTool(ImageProcessingContext image, DrawEditorContext? draw = null)
{
    internal const string ActionId = "SFR";

    public void Execute()
    {
        try
        {
            if (draw == null) SfrAnalysisRunner.Run(image, new RoiRect());
            else AnalysisWorkbenchTool.Open(image, WorkbenchMode.Analysis, ActionId);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, LocalizedText.Get("斜边清晰度"), MessageBoxButton.OK, MessageBoxImage.Error); }
    }
}

internal sealed record SfrMeasurement(ImageSelectionScope Scope, DateTimeOffset CapturedAt, SfrAnalysisOptions Options, SfrAnalysisResult Result);

internal static class SfrAnalysisRunner
{
    private const string OverlayName = "ImageView.Sfr.Result";
    private static readonly ConditionalWeakTable<ImageProcessingContext, object> Requests = new();

    public static RoiRect PixelRoi(Rect rect, ImageSelectionScope scope)
    {
        var bounds = scope.PixelBounds(Rect.Intersect(rect, new Rect(0, 0, scope.CanvasWidth, scope.CanvasHeight)));
        return new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    internal static async Task RunAsync(ImageProcessingContext context, RoiRect requested, AnalysisWorkbenchReport report,
        SfrAnalysisOptions? options = null)
    {
        if (TransientRoiSelectionSession.CaptureSourceScope(context) is not { HasPixels: true } scope)
        {
            report(LocalizedText.Get("请先打开待分析图像。"), true, null);
            return;
        }
        object request = new();
        Requests.AddOrUpdate(context, request);
        bool IsCurrent() => Requests.TryGetValue(context, out object? active) && ReferenceEquals(active, request)
            && TransientRoiSelectionSession.IsSourceScopeCurrent(context, scope);
        context.AlgorithmOverlays.Remove(OverlayName);
        try
        {
            SfrAnalysisOptions snapshot = options == null ? LocalAlgorithmPreferences.Current.Create<SfrAnalysisOptions>() : options with { };
            DateTimeOffset capturedAt = DateTimeOffset.Now;
            SfrAnalysisResult result;
            using (ImageFrameLease lease = context.AcquireImageFrame() ?? throw new InvalidOperationException(LocalizedText.Get("请先打开待分析图像。")))
            {
                if (lease.Revision != scope.SourceRevision) return;
                ValidateRoi(lease.Image, requested);
                snapshot.Validate();
                LocalAlgorithmPreferences.Current.Commit(snapshot);
                result = await Task.Run(() => SfrAnalyzer.Analyze(lease.Image, requested, snapshot));
            }
            if (!IsCurrent()) return;
            var measurement = new SfrMeasurement(scope, capturedAt, snapshot, result);
            RenderOverlay(context, requested, measurement);
            string text = $"ROI ({requested.X}, {requested.Y})  {requested.Width} × {requested.Height} px\nMTF50 / MTF10  ({result.Unit})";
            foreach (var channel in result.Channels)
                text += $"\n{channel.Channel}   " + (channel.Valid
                    ? $"{channel.Mtf50?.ToString("F4") ?? "—"} / {channel.Mtf10?.ToString("F4") ?? "—"}"
                    : SfrSimplePlotWindow.Explain(channel.Reason));
            var warnings = result.Channels.SelectMany(c => c.Warnings).Distinct().Select(SfrSimplePlotWindow.Explain).ToArray();
            if (warnings.Length > 0) text += "\n" + string.Join("、", warnings);
            var metrics = result.Channels.SelectMany(c => new AnalysisWorkbenchMetric[]
            {
                new($"{c.Channel}_MTF50", c.Valid ? c.Mtf50 : null, result.Unit.ToString()),
                new($"{c.Channel}_MTF10", c.Valid ? c.Mtf10 : null, result.Unit.ToString())
            }).ToArray();
            report(text, result.Channels.Any(c => !c.Valid) || warnings.Length > 0, () => Run(context, requested, measurement), metrics);
        }
        catch (Exception ex)
        {
            if (IsCurrent()) report(ex.Message, true, null);
        }
    }

    private static void RenderOverlay(ImageProcessingContext context, RoiRect roi, SfrMeasurement measurement)
    {
        Point Position(double x, double y) => new((roi.X + x) * 96 / measurement.Scope.DpiX, (roi.Y + y) * 96 / measurement.Scope.DpiY);
        DrawingVisual visual = new();
        using (var dc = visual.RenderOpen())
        {
            double stroke = 1.5 * context.ImageShow.Scale;
            dc.DrawRectangle(null, new Pen(Brushes.DeepSkyBlue, stroke), new Rect(Position(0, 0), Position(roi.Width, roi.Height)));
            if (measurement.Result.Channels.FirstOrDefault(c => c.Channel == "L" && c.Valid) is { } luminance)
            {
                var (start, end) = FitEndpoints(luminance, roi);
                dc.DrawLine(new Pen(Brushes.Orange, stroke), Position(start.X, start.Y), Position(end.X, end.Y));
            }
        }
        _ = AlgorithmOverlayRenderer.RegisterVisual(context, new(OverlayName, AlgorithmOverlayLifetime.Transient, []), visual);
    }

    internal static (Point Start, Point End) FitEndpoints(SfrChannelAnalysis c, RoiRect roi)
    {
        double span = (c.Rotated ? roi.Width : roi.Height) - 1;
        double x0 = c.EdgeIntercept, x1 = c.EdgeIntercept + c.EdgeSlope * span;
        return c.Rotated ? (new Point(span, x0), new Point(0, x1)) : (new Point(x0, 0), new Point(x1, span));
    }

    private static void ValidateRoi(HImage image, RoiRect roi)
    {
        if (roi.Width <= 0 || roi.Height <= 0 || roi.X < 0 || roi.Y < 0 || roi.Width > image.cols || roi.Height > image.rows
            || roi.X > image.cols - roi.Width || roi.Y > image.rows - roi.Height)
            throw new ArgumentException("请选择图像内的一条完整斜边。");
    }

    public static void Run(ImageProcessingContext context, RoiRect requested, SfrMeasurement? measurement = null)
    {
        if (measurement != null && !TransientRoiSelectionSession.IsSourceScopeCurrent(context, measurement.Scope)) return;
        ImageFrameLease? lease = context.AcquireImageFrame();
        if (lease == null) return;
        if (measurement != null && lease.Revision != measurement.Scope.SourceRevision) { lease.Dispose(); return; }
        try
        {
            HImage image = lease.Image;
            bool full = requested.X == 0 && requested.Y == 0 && requested.Width == 0 && requested.Height == 0;
            RoiRect roi = full ? new(0, 0, image.cols, image.rows) : requested;
            ValidateRoi(image, roi);
            var owner = AlgorithmAnalysisWindowOwner.Capture().Current;
            var window = new SfrSimplePlotWindow(lease, roi, context.DocumentInstanceId, measurement) { Owner = owner };
            window.Show();
        }
        catch (Exception ex)
        {
            lease.Dispose();
            MessageBox.Show(ex.Message, LocalizedText.Get("斜边清晰度"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}

public sealed class SFRIDVContextMenu : IDVContextMenu
{
    public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.ImageQuality;

    private readonly ImageProcessingContext _image;
    public SFRIDVContextMenu(ImageProcessingContext imageContext, ImageViewConfig config) => _image = imageContext;
    public Type ContextType => typeof(IRectangle);

    public IEnumerable<MenuItem> GetContextMenuItems(object obj)
    {
        if (!WorkbenchRegion.TryRectangle(_image, obj, out var bounds, out var scope)) return [];
        return [WorkbenchRegion.RectangleItem(_image, SFREditorTool.ActionId, Properties.Resources.Algorithm_SfrMtfAnalysis + "…", bounds, scope)];
    }
}

