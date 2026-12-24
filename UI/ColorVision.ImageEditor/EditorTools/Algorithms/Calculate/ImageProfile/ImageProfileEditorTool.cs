using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageProfile
{
    public sealed class ImageProfileEditorTool
    {
        private readonly Guid _ownerId = Guid.NewGuid();
        private readonly ImageProcessingContext _image;

        // The workbench resolves the drawing layer from the initiating image.
        public ImageProfileEditorTool(ImageProcessingContext image, DrawEditorContext draw) => _image = image;

        public void ExecuteHorizontal() =>
            AnalysisWorkbenchTool.Open(_image, WorkbenchMode.Analysis, "ImageProfileHorizontal", closePath: false);

        public void ExecuteVertical() =>
            AnalysisWorkbenchTool.Open(_image, WorkbenchMode.Analysis, "ImageProfileVertical", closePath: false);

        public void ExecutePolyline() =>
            AnalysisWorkbenchTool.Open(_image, WorkbenchMode.Analysis, "ImageProfilePolyline", closePath: false);

        public void Execute(IReadOnlyList<Point> points, bool closePath)
        {
            if (points.Count < 2 || TransientRoiSelectionSession.CaptureSourceScope(_image) is not { HasPixels: true } scope) return;
            // The original drawing may move while the editor is open. Preserve order and use the path flag, not a duplicate vertex.
            var selection = new SelectResult { ShapeType = SelectShapeType.Polygon, SourceScope = scope, Points = [.. points] };
            selection.Rect = PointCollectionGeometry.GetBounds(selection.Points);
            AnalysisWorkbenchTool.Open(_image, WorkbenchMode.Analysis, "ImageProfilePolyline", selection, closePath);
        }

        internal async Task ExecuteAsync(
            PolylineAlgorithmRoi roi,
            ImageProfileParameters parameters,
            ImageSelectionScope? expectedScope,
            Action<AlgorithmResult, Func<AlgorithmResult, Window>> workbench,
            AlgorithmAnalysisWindowOwner? windowOwner = null,
            int? selectedSource = null)
        {
            var image = _image;
            windowOwner ??= AlgorithmAnalysisWindowOwner.Capture();
            AlgorithmInvocation invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageProfile, parameters, roi);
            Guid documentId = image.DocumentInstanceId;
            IReadOnlyList<ImageProfileSourceOption>? sourceChoices = image.ProfileMeasurementSources;
            ImageProfileSourceOption[] sources = sourceChoices?.ToArray() ?? [];
            int sourceIndex = selectedSource ?? 0;
            AlgorithmInput? input = null;
            AlgorithmImageBuffer? displaySlice = null;
            ImageProfileAlgorithmProvider.DisplaySampleSnapshot? displaySamples = null;
            Int32Rect? sliceBounds = null;
            ImageSelectionScope scope;
            long sourceRevision;
            ImageProfileSourceOption? measurementSource;
            try
            {
                scope = expectedScope ?? TransientRoiSelectionSession.CaptureSourceScope(image)
                    ?? throw new InvalidOperationException("The image has no source scope.");
                if (!TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope))
                    throw new InvalidOperationException("The image changed. Select the profile again.");
                if (sourceIndex < 0 || sourceIndex > sources.Length)
                    throw new ArgumentOutOfRangeException(nameof(selectedSource));
                measurementSource = sourceIndex < sources.Length ? sources[sourceIndex] : null;
                if (measurementSource == null)
                {
                    if (ReferenceEquals(image.AlgorithmRuntime, ImageAlgorithmPlatform.Runtime))
                    {
                        sliceBounds = ImageProfileAlgorithmProvider.GetDisplaySlice(roi, parameters, scope);
                        if (image.CaptureSourceState() is { } state && state.Source is BitmapSource bitmap
                            && state.Revision == scope.SourceRevision && ReferenceEquals(image.ViewBitmapSource, bitmap))
                        {
                            displaySamples = ImageProfileAlgorithmProvider.TryCaptureDisplaySamples(bitmap, roi, parameters, scope, sliceBounds);
                            if (displaySamples != null && (!ReferenceEquals(image.ViewBitmapSource, bitmap)
                                || !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)))
                                throw new InvalidOperationException("The image changed. Select the profile again.");
                        }
                    }
                    if (displaySamples == null && sliceBounds is { } bounds)
                    {
                        (displaySlice, long revision) = ImageAlgorithmInputFactory.AcquireCurrentFrame(image, bounds);
                        if (revision != scope.SourceRevision || !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope))
                            throw new InvalidOperationException("The image changed. Select the profile again.");
                    }
                    else if (displaySamples == null) input = ImageAlgorithmInputFactory.Acquire(image, scope);
                }
                sourceRevision = scope.SourceRevision;
            }
            catch (Exception exception)
            {
                input?.Image.Dispose();
                displaySlice?.Dispose();
                if (selectedSource == null) throw;
                AlgorithmAnalysisMessageBox.Show(windowOwner, exception.Message, LocalizedText.Get("剖面分析"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            using AlgorithmImageBuffer? sliceLease = displaySlice;
            using CancellationTokenSource cancellation = ImageAlgorithmAnalysisSession.Begin(
                image,
                documentId,
                sourceRevision,
                _ownerId,
                invocation.InvocationId);
            ImageAlgorithmProgressWindow? progressWindow = null;
            try
            {
                progressWindow = new ImageAlgorithmProgressWindow("剖面分析", cancellation);
                if (!windowOwner.TryAssign(progressWindow))
                    throw new InvalidOperationException("发起剖面分析的窗口已关闭，请重试。");
                progressWindow.ShowDelayed();
            }
            catch (Exception exception)
            {
                Exception? ignored = null;
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => progressWindow?.Complete(), ref ignored);
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => input?.Image.Dispose(), ref ignored);
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId), ref ignored);
                if (selectedSource == null) throw;
                AlgorithmAnalysisMessageBox.Show(windowOwner, exception.Message, LocalizedText.Get("剖面分析"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            AlgorithmResult? result = null;
            try
            {
                // Switching the source of an existing result reuses its historical snapshot.
                if (selectedSource == null) LocalAlgorithmPreferences.Current.Commit(parameters);
                Progress<AlgorithmProgress> progress = new(value => progressWindow.Report(value));
                if (measurementSource != null)
                {
                    ImageProfileAlgorithmProvider provider = new();
                    result = await image.AlgorithmRuntime.Scheduler.ScheduleAsync(provider.Metadata, token =>
                    {
                        using IImageProfileMeasurementSource source = measurementSource.Open(token);
                        return ValueTask.FromResult(provider.ExecuteMeasurement(invocation, parameters, source, scope, token, progress));
                    }, cancellation.Token);
                }
                else if (displaySamples != null)
                {
                    ImageProfileAlgorithmProvider provider = new();
                    result = await image.AlgorithmRuntime.Scheduler.ScheduleAsync(provider.Metadata, token =>
                        ValueTask.FromResult(provider.ExecuteDisplaySamples(invocation, parameters, displaySamples, scope, token, progress)),
                        cancellation.Token);
                }
                else if (sliceLease != null && sliceBounds is { } bounds)
                {
                    ImageProfileAlgorithmProvider provider = new();
                    result = await image.AlgorithmRuntime.Scheduler.ScheduleAsync(provider.Metadata, token =>
                        ValueTask.FromResult(provider.ExecuteDisplaySlice(invocation, parameters, sliceLease, bounds, scope, token, progress)),
                        cancellation.Token);
                }
                else result = await image.AlgorithmRuntime.Runner.RunAsync(new AlgorithmRunRequest
                {
                    Invocation = invocation,
                    Inputs = [input!],
                    RequiredCapabilities = AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
                    Progress = progress,
                }, cancellation.Token);
            }
            catch (Exception exception)
            {
                bool cancelled = progressWindow.WasCancelled || cancellation.IsCancellationRequested;
                Exception? ignored = null;
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => input?.Image.Dispose(), ref ignored);
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId), ref ignored);
                if (cancelled) return;
                if (selectedSource == null) throw;
                AlgorithmAnalysisMessageBox.Show(windowOwner, exception.Message, LocalizedText.Get("剖面分析"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            finally
            {
                Exception? ignored = null;
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(progressWindow.Complete, ref ignored);
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => ImageAlgorithmAnalysisSession.CompleteRun(image, invocation.InvocationId, cancellation), ref ignored);
            }

            if (result.Status == AlgorithmResultStatus.Cancelled || progressWindow.WasCancelled
                || !ReferenceEquals(sourceChoices, image.ProfileMeasurementSources)
                || !ImageAlgorithmAnalysisSession.IsCurrent(image, documentId, sourceRevision, invocation.InvocationId))
            {
                result.Dispose();
                ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                return;
            }
            if (result.Status != AlgorithmResultStatus.Succeeded)
            {
                string message = string.Join(Environment.NewLine, result.Failures.Select(failure => $"[{failure.Code}] {failure.Message}"));
                result.Dispose();
                ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                if (selectedSource == null) throw new InvalidOperationException(message);
                AlgorithmAnalysisMessageBox.Show(windowOwner, message, LocalizedText.Get("剖面分析失败"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            Window CreateWindow(AlgorithmResult value)
            {
                ImageProfileResultWindow window = new(value, image, null);
                if (sources.Length > 0)
                    window.ConfigureSources(sources.Select(source => source.Name).Append("当前显示图像").ToArray(), sourceIndex,
                        index => _ = ExecuteAsync(roi, parameters, scope, workbench, windowOwner, index));
                return window;
            }
            try { workbench(result, CreateWindow); }
            catch { result.Dispose(); throw; }
            finally { ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId); }
        }

        internal static (double X, double Y) PixelScale(BitmapSource bitmap)
            => (SafeDpi(bitmap.DpiX) / 96, SafeDpi(bitmap.DpiY) / 96);

        private static double SafeDpi(double dpi) => double.IsFinite(dpi) && dpi > 0 ? dpi : 96;
    }

    public sealed class ImageProfileContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IIEditorToolContextMenu, IAlgorithmCatalogBoundMenu
    {
        public AlgorithmId AlgorithmId => StandardAlgorithmIds.ImageProfile;

        public bool RequiresRoi => true;

        public List<MenuItemMetadata> GetContextMenuItems()
        {
            ImageProfileEditorTool tool = new(image, draw);
            return
            [
                new MenuItemMetadata { OwnerGuid = AlgorithmMenuGroups.Statistics.Id, GuidId = "ImageProfile", Order = 2, Header = LocalizedText.Get("灰度与颜色剖面") },
                Item("ImageProfileHorizontal", "水平剖面...", 0, tool.ExecuteHorizontal),
                Item("ImageProfileVertical", "垂直剖面...", 1, tool.ExecuteVertical),
                Item("ImageProfilePolyline", "任意折线剖面...", 2, tool.ExecutePolyline),
            ];
        }

        private static MenuItemMetadata Item(string id, string header, int order, Action execute) => new()
        {
            OwnerGuid = "ImageProfile",
            GuidId = id,
            Order = order,
            Header = header,
            Command = new RelayCommand(_ => execute()),
        };
    }
}
