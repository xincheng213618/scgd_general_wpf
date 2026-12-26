using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;
using ColorVision.ImageEditor.Tooling;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal static class WorkbenchP2Editor
{
    internal static WorkbenchToolEditor? Create(EditorContext editor, AnalysisAction action) => action.Provider switch
    {
        CMRotatedTemplateLocalAnalysis when action.Id == CMRotatedTemplateLocalAnalysis.ActionId => new Matching(editor),
        CMStereoBinocularLocalAnalysis when action.Id == CMStereoBinocularLocalAnalysis.ActionId => new Stereo(editor),
        _ => null
    };

    private static IDisposable? Overlay(EditorContext editor, ImageSelectionScope scope, JObject json, P2OverlayKind kind)
    {
        var canvas = editor.DrawCanvas;
        var visual = new P2ResultOverlayVisual(json, kind, editor.Config);
        visual.ApplyLayoutScale(new DrawingVisualScaleContext(canvas.IsLayoutUpdated, canvas.Scale, canvas.TextFontSizeOverride));
        var artifact = new AlgorithmOverlayArtifact($"ImageView.P2.{kind}", AlgorithmOverlayLifetime.Transient, []);
        editor.ProcessingContext.TryRegisterAlgorithmOverlay(artifact, visual, scope.DocumentInstanceId, scope.SourceRevision, out var registration);
        return registration;
    }

    private sealed class Matching : WorkbenchToolEditor
    {
        private readonly EditorContext _editor;
        private readonly RotatedTemplateSession _session;
        private readonly TemplateMatchingEditor _form;
        private TransientRoiSelectionSession? _capture;
        private IDisposable? _overlay;
        private int _referenceVersion;
        private bool _disposed;

        internal Matching(EditorContext editor)
        {
            _editor = editor;
            _session = RotatedTemplateSessionStore.Get(editor.DrawEditorContext);
            _form = new TemplateMatchingEditor(new() { Image = _session.Template ?? new() });
            _form.CaptureButton.Visibility = Visibility.Visible;
            _form.ResetButton.Visibility = Visibility.Collapsed;
            _form.CaptureButton.Click += CaptureTemplate;
            _form.ReferenceChanged += (_, _) =>
            {
                _referenceVersion++;
                _overlay?.Dispose();
                _overlay = null;
            };
            _session.TemplateChanged += TemplateChanged;
            Children.Add(_form);
        }

        internal override bool SupportsRectangle => true;

        internal override bool TryResetParameters()
        {
            _form.ResetParameters();
            return true;
        }

        private void TemplateChanged(object? sender, EventArgs e)
        {
            if (_session.Template != null) _form.SetReference(_session.Template);
        }

        private async void CaptureTemplate(object sender, RoutedEventArgs e)
        {
            if (_disposed || _capture != null) return;
            var workbench = Window.GetWindow(this) as AnalysisWorkbenchWindow;
            _capture = new TransientRoiSelectionSession(_editor.DrawEditorContext, SelectShapeType.Rectangle);
            try
            {
                workbench?.SetSelecting(true);
                _editor.DrawCanvas.Focus();
                var selection = await _capture.Start();
                if (_disposed || selection?.SourceScope is not { } scope ||
                    !TransientRoiSelectionSession.IsSourceScopeCurrent(_editor.ProcessingContext, scope)) return;
                var roi = WorkbenchRun.PixelRectangle(selection);
                using var source = _editor.ProcessingContext.AcquireImageFrame();
                if (source == null || source.Revision != scope.SourceRevision) return;
                _session.SetTemplate(TemplateMatchingImage.Capture(source.Image, roi), roi);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!_disposed) _form.ShowError(error);
            }
            finally
            {
                _capture = null;
                workbench?.SetSelecting(false);
            }
        }

        internal override void ValidateInput() => _form.Snapshot();

        internal override async Task RunAsync(WorkbenchRun run)
        {
            var image = _editor.ProcessingContext;
            if (_disposed || TransientRoiSelectionSession.CaptureSourceScope(image) is not { } scope ||
                run.Selection?.SourceScope is { } selected && !TransientRoiSelectionSession.IsSourceScopeCurrent(image, selected)) return;
            var snapshot = _form.Snapshot();
            int reference = _referenceVersion;
            _overlay?.Dispose();
            _overlay = null;
            var result = await RotatedTemplateLocalAnalysis.MatchAsync(image, scope.SourceRevision, snapshot, run.Rectangle ?? default);
            if (_disposed || reference != _referenceVersion || !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
            if (result.Success) _overlay = Overlay(_editor, scope, JObject.Parse(result.RawJson), P2OverlayKind.TemplateMatching);

            var metrics = new List<AnalysisWorkbenchMetric> { new("MatchCount", result.Matches.Length) };
            for (int i = 0; i < result.Matches.Length; i++)
            {
                var match = result.Matches[i];
                string key = $"Match{i + 1}";
                metrics.Add(new(key + "_CenterX", match.Center.X, "px"));
                metrics.Add(new(key + "_CenterY", match.Center.Y, "px"));
                metrics.Add(new(key + "_Angle", match.AngleDegrees, "°"));
                metrics.Add(new(key + "_Scale", match.Scale));
                metrics.Add(new(key + "_Score", match.Score));
            }
            var rows = result.Matches.Take(8).Select(m =>
                $"({m.Center.X:F2}, {m.Center.Y:F2}) px   {m.AngleDegrees:F2}°   ×{m.Scale:F3}   {Get("分数")} {m.Score:F4}");
            string summary = result.Success
                ? $"{Get("匹配结果")}   {result.Matches.Length}\n" + string.Join(Environment.NewLine, rows)
                : $"{Get("未匹配")} · {result.StatusCode} · {result.Message}";
            if (result.Warnings.Length > 0) summary += "\n" + string.Join(" · ", result.Warnings);
            run.Report(summary, !result.Success || result.Warnings.Length > 0,
                Details(_editor, scope, () => TemplateMatchingWindow.ForResult(result)), metrics);
        }

        public override void Dispose()
        {
            _disposed = true;
            _capture?.Cancel();
            _session.TemplateChanged -= TemplateChanged;
            _overlay?.Dispose();
            base.Dispose();
        }
    }

    private sealed class Stereo : WorkbenchToolEditor
    {
        private readonly EditorContext _editor;
        private readonly StereoFusionEditor _form;
        private IDisposable? _overlay;
        private bool _disposed;

        internal Stereo(EditorContext editor)
        {
            _editor = editor;
            var bitmap = editor.ViewBitmapSource as BitmapSource;
            _form = new StereoFusionEditor(bitmap?.PixelWidth ?? 0, bitmap?.PixelHeight ?? 0);
            _form.RightChanged += (_, _) =>
            {
                _overlay?.Dispose();
                _overlay = null;
            };
            Children.Add(_form);
        }

        internal override string Scope => _editor.ViewBitmapSource is BitmapSource left
            ? Format($"左图：当前编辑器图像 ({left.PixelWidth} x {left.PixelHeight})") : Get("左图：当前编辑器图像");

        internal override bool SupportsRectangle => true;

        internal override bool TryResetParameters()
        {
            _form.ResetParameters();
            return true;
        }

        internal override void ValidateInput() => _form.Snapshot();

        internal override async Task RunAsync(WorkbenchRun run)
        {
            var image = _editor.ProcessingContext;
            if (_disposed || TransientRoiSelectionSession.CaptureSourceScope(image) is not { } scope ||
                image.ViewBitmapSource is not BitmapSource left ||
                run.Selection?.SourceScope is { } selected && !TransientRoiSelectionSession.IsSourceScopeCurrent(image, selected)) return;
            var input = _form.Snapshot();
            _overlay?.Dispose();
            _overlay = null;
            var result = await input.RunAsync(image, run.Rectangle);
            if (_disposed || !ReferenceEquals(input.RightImage, _form.RightImage) || input.Configuration != _form.Configuration ||
                !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
            var json = result.Json;
            if (json["points"] is JArray { Count: > 0 }) _overlay = Overlay(_editor, scope, json, P2OverlayKind.StereoLeft);
            int count = json.Value<int?>("validPointCount") ?? 0;
            var metrics = new AnalysisWorkbenchMetric[]
            {
                new("ValidPointCount", count),
                new("MeanDepth", count > 0 ? json.Value<double?>("meanDepthMm") : null, "mm"),
                new("MeanReprojectionError", count > 0 ? json.Value<double?>("meanReprojectionErrorPixels") : null, "px"),
                new("Confidence", json.Value<double?>("confidence"))
            };
            run.Report(StereoFusionDebugWindow.Summary(json) + Environment.NewLine + StereoFusionDebugWindow.Status(json),
                json.Value<bool?>("success") != true || json["warnings"] is JArray { Count: > 0 },
                Details(_editor, scope, () => new StereoFusionDebugWindow(left, input, result)), metrics);
        }

        public override void Dispose()
        {
            _disposed = true;
            _overlay?.Dispose();
            base.Dispose();
        }
    }
}
