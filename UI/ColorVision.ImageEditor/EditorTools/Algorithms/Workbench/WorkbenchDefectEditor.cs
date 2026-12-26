using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SurfaceDefect;
using ColorVision.ImageEditor.Tooling;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal sealed class WorkbenchDefectEditor : WorkbenchToolEditor
{
    private readonly EditorContext _editor;
    private readonly DefectTool _tool;
    private readonly DefectConfigurationEditor _configuration;
    private readonly CheckBox _draw = new() { Content = Get("绘制 Overlay"), Margin = new Thickness(4, 8, 0, 0), IsChecked = true };
    private IAlgorithmOverlayRegistration? _overlay;
    private bool _disposed;

    internal static WorkbenchDefectEditor? Create(EditorContext editor, AnalysisAction action) => action.Provider switch
    {
        CMGhostLocalAnalysis when action.Id == CMGhostLocalAnalysis.ActionId => new(editor, DefectTool.Ghost),
        CMSurfaceDefect when action.Id == CMSurfaceDefect.ActionId => new(editor, DefectTool.Surface),
        _ => null
    };

    internal static IEnumerable<MenuItem> RectangleMenu(ImageProcessingContext image, object target, string actionId, string title)
    {
        if (!WorkbenchRegion.TryRectangle(image, target, out var bounds, out var scope)) return [];
        return [WorkbenchRegion.RectangleItem(image, actionId, title + "…", bounds, scope)];
    }

    private WorkbenchDefectEditor(EditorContext editor, DefectTool tool)
    {
        _editor = editor;
        _tool = tool;
        _configuration = new DefectConfigurationEditor(tool);
        Children.Add(_configuration);
        Children.Add(_draw);
    }

    internal override bool SupportsRectangle => true;

    internal override void ValidateInput()
    {
        if (!_configuration.TryApply()) throw new InvalidOperationException(_configuration.ValidationMessage);
    }

    internal override async Task RunAsync(WorkbenchRun run)
    {
        var editor = _editor;
        var image = editor.ProcessingContext;
        if (_disposed || image.IsDisposed) return;
        var scope = run.Selection?.SourceScope ?? TransientRoiSelectionSession.CaptureSourceScope(image);
        if (scope == null || !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
        using var lease = image.AcquireImageFrame() ?? throw new InvalidOperationException(Get("请先打开待分析图像。"));
        if (lease.Revision != scope.SourceRevision) return;
        var roi = run.Rectangle ?? P2RoiHelper.WholeImage(lease.Image);
        // Native surface detection treats an out-of-bounds rectangle as full-image input.
        if (roi.X < 0 || roi.Y < 0 || roi.Width <= 0 || roi.Height <= 0 ||
            roi.X > lease.Width - roi.Width || roi.Y > lease.Height - roi.Height)
            throw new InvalidOperationException(Get("请在图像内选择有效的区域。"));

        string config = _configuration.ConfigurationJson;
        string tag = _tool == DefectTool.Ghost ? "ImageView.GhostLocal.Result" : "ImageView.SurfaceDefect.Result";
        var draw = editor.DrawEditorContext;
        long request = AlgorithmResultOverlay.BeginRequest(draw, tag);
        _overlay?.Dispose();
        _overlay = null;
        bool Current() => !_disposed && TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)
            && AlgorithmResultOverlay.IsCurrentRequest(draw, tag, request);

        if (_tool == DefectTool.Ghost)
        {
            var result = await Task.Run(() => GhostLocalAnalysis.RunNative(lease.Image, roi, config));
            if (!Current()) return;
            var json = result.Json;
            var summary = json["summary"] as JObject;
            bool success = json.Value<bool?>("success") == true;
            if (_draw.IsChecked == true && success)
                Register(tag, scope, new P2ResultOverlayVisual(json, P2OverlayKind.Ghost, editor.Config));
            var overlay = _overlay;
            var details = Details(editor, scope, () => new P2JsonAnalysisWindow(scope, roi, config, result, overlay));

            string text = GhostLocalAnalysis.BuildSummary(json);
            if (!success) text += Environment.NewLine + (json.Value<string>("message") ?? json.Value<string>("statusCode"));
            bool warning = json["warnings"] is JArray { Count: > 0 };
            if (warning) text += Environment.NewLine + string.Join(Environment.NewLine, json["warnings"]!.Values<string>());
            run.Report(text, !success || warning, details, success && summary != null ?
            [
                new("BrightSourceCount", summary.Value<double?>("brightSourceCount")),
                new("CandidateCount", summary.Value<double?>("candidateCount")),
                new("MaxSeverity", summary.Value<double?>("maxSeverity")),
                new("MeanConfidence", summary.Value<double?>("meanConfidence"))
            ] : null);
        }
        else
        {
            var result = await Task.Run(() => SurfaceDefectAnalysis.RunNative(lease.Image, roi, config));
            if (!Current()) return;
            if (_draw.IsChecked == true && result.Success && result.Defects.Count > 0)
                Register(tag, scope, new SurfaceDefectOverlayVisual(result.Defects, image.ViewBitmapSource as BitmapSource));
            var overlay = _overlay;
            var details = Details(editor, scope, () => new P2JsonAnalysisWindow(scope, roi, config, result, overlay));

            string text = SurfaceDefectAnalysis.BuildHeaderSummary(result);
            if (!result.Success) text += Environment.NewLine + (result.Message ?? result.StatusCode);
            run.Report(text, !result.Success, details, result.Success && result.Summary is { } summary ?
            [
                new("DefectCount", summary.DefectCount), new("DarkCount", summary.DarkCount),
                new("BrightCount", summary.BrightCount), new("MaxSeverity", summary.MaxSeverity),
                new("MeanSeverity", summary.MeanSeverity)
            ] : null);
        }
    }

    private void Register(string tag, ImageSelectionScope scope, DrawingVisual visual)
    {
        var canvas = _editor.DrawCanvas;
        if (visual is ILayoutScaleDrawingVisual scaled)
            scaled.ApplyLayoutScale(new DrawingVisualScaleContext(canvas.IsLayoutUpdated, canvas.Scale, canvas.TextFontSizeOverride));
        if (_editor.ProcessingContext.TryRegisterAlgorithmOverlay(new(tag, AlgorithmOverlayLifetime.Transient, []), visual,
            scope.DocumentInstanceId, scope.SourceRevision, out var registration))
            _overlay = registration;
    }

    public override void Dispose()
    {
        _disposed = true;
        _overlay?.Dispose();
        _overlay = null;
        base.Dispose();
    }
}
