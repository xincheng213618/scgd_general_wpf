using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.RoiStatistics
{
    /// <summary>ImageView adapter for the catalog-backed ROI statistics algorithm.</summary>
    public sealed class RoiStatisticsEditorTool(ImageProcessingContext image, DrawEditorContext draw)
    {
        private readonly Guid _ownerId = Guid.NewGuid();

        public void Execute(SelectShapeType shapeType) =>
            AnalysisWorkbenchTool.Open(image, WorkbenchMode.Analysis, ActionId(shapeType));

        internal static string ActionId(SelectShapeType shapeType) => shapeType switch
        {
            SelectShapeType.Rectangle => "RoiStatisticsRectangle",
            SelectShapeType.Circle => "RoiStatisticsCircle",
            SelectShapeType.Polygon => "RoiStatisticsPolygon",
            _ => throw new NotSupportedException($"ROI selection type {shapeType} is unsupported."),
        };

        internal IEnumerable<MenuItem> DrawingItems(object target, SelectResult selection, bool supported)
        {
            if (target is Visual visual && !image.ImageShow.ContainsVisual(visual) ||
                TransientRoiSelectionSession.CaptureSourceScope(image) is not { HasPixels: true } scope) return [];
            selection.SourceScope = scope;
            MenuItem item = new() { Header = LocalizedText.Get("ROI 统计...") };
            item.Click += (_, _) =>
            {
                if (supported) AnalysisWorkbenchTool.Open(image, WorkbenchMode.Analysis, ActionId(selection.ShapeType), selection);
                else if (TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope))
                    Execute(FromSelection(selection, image.ViewBitmapSource as BitmapSource));
            };
            return [item];
        }

        // External callers may supply physical units or exact pixel coordinates that cannot round-trip through a canvas selection.
        public async void Execute(AlgorithmRoi roi)
        {
            AlgorithmAnalysisWindowOwner windowOwner = AlgorithmAnalysisWindowOwner.Capture();
            ImageSelectionScope? sourceScope = TransientRoiSelectionSession.CaptureSourceScope(image);
            if (sourceScope == null) return;
            RoiStatisticsParameters? parameters = EditParameters(windowOwner.Current);
            if (parameters == null) return;
            await ExecuteAsync(roi, parameters, sourceScope, windowOwner);
        }

        internal async Task ExecuteAsync(
            AlgorithmRoi roi,
            RoiStatisticsParameters parameters,
            ImageSelectionScope? expectedScope = null,
            AlgorithmAnalysisWindowOwner? windowOwner = null,
            Action<AlgorithmResult, Func<AlgorithmResult, Window>>? workbench = null)
        {
            ArgumentNullException.ThrowIfNull(roi);
            ArgumentNullException.ThrowIfNull(parameters);
            windowOwner ??= AlgorithmAnalysisWindowOwner.Capture();
            AlgorithmInvocation invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.RoiStatistics, parameters, roi);
            Guid documentId = image.DocumentInstanceId;
            AlgorithmRuntime runtime = image.AlgorithmRuntime;
            AlgorithmRunner runner = runtime.Runner;
            AlgorithmInput input;
            try
            {
                ImageSelectionScope? source = expectedScope ?? TransientRoiSelectionSession.CaptureSourceScope(image);
                if (ReferenceEquals(runtime, ImageAlgorithmPlatform.Runtime) && source != null
                    && RoiStatisticsAlgorithmProvider.GetDisplayRegion(roi, source) is { } region)
                {
                    runner = RoiStatisticsAlgorithmProvider.CreateDisplayRegionRunner(runtime, region, source);
                    Int32Rect bounds = new(region.MinimumX, region.MinimumY,
                        region.MaximumXExclusive - region.MinimumX, region.MaximumYExclusive - region.MinimumY);
                    input = ImageAlgorithmInputFactory.AcquireForRoiStatistics(image, source, bounds);
                }
                else input = ImageAlgorithmInputFactory.AcquireForRoiStatistics(image, expectedScope);
            }
            catch (Exception exception)
            {
                if (workbench != null) throw;
                AlgorithmAnalysisMessageBox.Show(windowOwner, exception.Message, LocalizedText.Get("ROI 统计"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (!long.TryParse(input.SourceRevision, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sourceRevision))
            {
                input.Image.Dispose();
                if (workbench != null) throw new InvalidOperationException(LocalizedText.Get("无法确定当前图像 revision。"));
                AlgorithmAnalysisMessageBox.Show(windowOwner, LocalizedText.Get("无法确定当前图像 revision。"), LocalizedText.Get("ROI 统计"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            using CancellationTokenSource cancellation = ImageAlgorithmAnalysisSession.Begin(
                image,
                documentId,
                sourceRevision,
                _ownerId,
                invocation.InvocationId);
            ImageAlgorithmProgressWindow? progressWindow = null;
            try
            {
                progressWindow = new ImageAlgorithmProgressWindow("ROI 统计", cancellation);
                if (!windowOwner.TryAssign(progressWindow))
                    throw new InvalidOperationException("发起 ROI 统计的窗口已关闭，请重试。");
                if (workbench == null) progressWindow.Show();
                else progressWindow.ShowDelayed();
            }
            catch (Exception exception)
            {
                Exception? ignored = null;
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => progressWindow?.Complete(), ref ignored);
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(input.Image.Dispose, ref ignored);
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId), ref ignored);
                if (workbench != null) throw;
                AlgorithmAnalysisMessageBox.Show(windowOwner, exception.Message, LocalizedText.Get("ROI 统计"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            AlgorithmResult? result = null;
            try
            {
                LocalAlgorithmPreferences.Current.Commit(parameters);
                Progress<AlgorithmProgress> progress = new(value => progressWindow.Report(value));
                result = await runner.RunAsync(new AlgorithmRunRequest
                {
                    Invocation = invocation,
                    Inputs = [input],
                    RequiredCapabilities = AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
                    Progress = progress,
                }, cancellation.Token);
            }
            catch (Exception exception)
            {
                bool cancelled = progressWindow.WasCancelled || cancellation.IsCancellationRequested;
                Exception? ignored = null;
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(input.Image.Dispose, ref ignored);
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId), ref ignored);
                if (cancelled) return;
                if (workbench != null) throw;
                AlgorithmAnalysisMessageBox.Show(windowOwner, exception.Message, LocalizedText.Get("ROI 统计"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            finally
            {
                Exception? ignored = null;
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(progressWindow.Complete, ref ignored);
                AlgorithmAnalysisResultWindowTransaction.CaptureCleanupFailure(() => ImageAlgorithmAnalysisSession.CompleteRun(image, invocation.InvocationId, cancellation), ref ignored);
            }

            if (result.Status == AlgorithmResultStatus.Cancelled || progressWindow.WasCancelled)
            {
                result.Dispose();
                ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                return;
            }
            if (!ImageAlgorithmAnalysisSession.IsCurrent(image, documentId, sourceRevision, invocation.InvocationId))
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
                if (workbench != null) throw new InvalidOperationException(message);
                AlgorithmAnalysisMessageBox.Show(windowOwner, message, LocalizedText.Get("ROI 统计失败"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            if (!ImageAlgorithmAnalysisSession.CanPresent(image, documentId, sourceRevision, invocation.InvocationId, out Window? previous))
            {
                result.Dispose();
                ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                return;
            }

            if (workbench != null)
            {
                try { workbench(result, value => new RoiStatisticsResultWindow(value, image, null)); }
                catch { result.Dispose(); throw; }
                finally { ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId); }
                return;
            }
            bool shown = AlgorithmAnalysisResultWindowTransaction.TryShow(
                result,
                windowOwner,
                value => new RoiStatisticsResultWindow(value, image, draw),
                window => ImageAlgorithmAnalysisSession.Present(image, invocation.InvocationId, window),
                () => ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId),
                previous,
                out Exception? presentationFailure);
            if (!shown && presentationFailure != null)
                AlgorithmAnalysisMessageBox.Show(windowOwner, presentationFailure.Message, LocalizedText.Get("ROI 统计结果"), MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private static RoiStatisticsParameters? EditParameters(Window? owner)
        {
            var parameters = LocalAlgorithmPreferences.Current.Create<RoiStatisticsParameters>();
            PropertyEditorWindow window = new(parameters)
            {
                Title = LocalizedText.Get("ROI 统计参数"),
                Owner = owner,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            bool submitted = false;
            window.Submitted += (_, _) => submitted = true;
            window.ShowDialog();
            return submitted ? parameters : null;
        }

        internal static AlgorithmRoi FromSelection(SelectResult selection, BitmapSource? source)
        {
            (double scaleX, double scaleY) = PixelScale(source);
            return selection.ShapeType switch
            {
                SelectShapeType.Rectangle => Rectangle(selection.Rect, scaleX, scaleY),
                SelectShapeType.Circle => Circle(selection.Center, selection.Radius, scaleX, scaleY),
                SelectShapeType.Polygon => Polygon(selection.Points, scaleX, scaleY),
                _ => throw new NotSupportedException($"ROI selection type {selection.ShapeType} is unsupported."),
            };
        }

        internal static RectangleAlgorithmRoi Rectangle(Rect rect, double scaleX, double scaleY)
            => new(rect.X * scaleX, rect.Y * scaleY, rect.Width * scaleX, rect.Height * scaleY);

        internal static AlgorithmRoi Circle(Point center, double radius, double scaleX, double scaleY)
        {
            if (Math.Abs(scaleX - scaleY) <= 1e-10 * Math.Max(scaleX, scaleY))
                return new CircleAlgorithmRoi(new AlgorithmPoint(center.X * scaleX, center.Y * scaleY), radius * scaleX);

            const int segments = 64;
            AlgorithmPoint[] points = new AlgorithmPoint[segments];
            for (int index = 0; index < segments; index++)
            {
                double angle = index * Math.PI * 2 / segments;
                points[index] = new AlgorithmPoint(
                    (center.X + radius * Math.Cos(angle)) * scaleX,
                    (center.Y + radius * Math.Sin(angle)) * scaleY);
            }
            return new PolygonAlgorithmRoi(points);
        }

        internal static PolygonAlgorithmRoi Polygon(IEnumerable<Point> points, double scaleX, double scaleY)
            => new(points.Select(point => new AlgorithmPoint(point.X * scaleX, point.Y * scaleY)).ToArray());

        internal static (double X, double Y) PixelScale(BitmapSource? source)
            => source == null ? (1, 1) : (SafeDpi(source.DpiX) / 96, SafeDpi(source.DpiY) / 96);

        private static double SafeDpi(double dpi) => double.IsFinite(dpi) && dpi > 0 ? dpi : 96;
    }

    public sealed class RoiStatisticsContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IIEditorToolContextMenu, IAlgorithmCatalogBoundMenu
    {
        public AlgorithmId AlgorithmId => StandardAlgorithmIds.RoiStatistics;

        public bool RequiresRoi => true;

        public List<MenuItemMetadata> GetContextMenuItems()
        {
            RoiStatisticsEditorTool tool = new(image, draw);
            return
            [
                new MenuItemMetadata { OwnerGuid = AlgorithmMenuGroups.Statistics.Id, GuidId = "RoiStatistics", Order = 1, Header = LocalizedText.Get("ROI 统计") },
                Item(SelectShapeType.Rectangle, "矩形 ROI...", 0),
                Item(SelectShapeType.Circle, "圆形 ROI...", 1),
                Item(SelectShapeType.Polygon, "多边形 ROI...", 2),
            ];

            MenuItemMetadata Item(SelectShapeType shape, string header, int order) => new()
            {
                OwnerGuid = "RoiStatistics",
                GuidId = RoiStatisticsEditorTool.ActionId(shape),
                Order = order,
                Header = header,
                Command = new RelayCommand(_ => tool.Execute(shape)),
            };
        }
    }

    public sealed class RoiStatisticsRectangleDrawingContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IDVContextMenu, IAlgorithmCatalogBoundMenu
    {
        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Statistics;

        public AlgorithmId AlgorithmId => StandardAlgorithmIds.RoiStatistics;

        public bool RequiresRoi => true;

        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            if (obj is not IRectangle rectangle) return [];
            if (WorkbenchRegion.TryRectangle(image, obj, out var bounds, out var scope))
                return [WorkbenchRegion.RectangleItem(image, RoiStatisticsEditorTool.ActionId(SelectShapeType.Rectangle), LocalizedText.Get("ROI 统计..."), bounds, scope)];
            var selection = new SelectResult { ShapeType = SelectShapeType.Rectangle, Rect = rectangle.Rect };
            return new RoiStatisticsEditorTool(image, draw).DrawingItems(obj, selection, supported: false);
        }
    }

    public sealed class RoiStatisticsCircleDrawingContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IDVContextMenu, IAlgorithmCatalogBoundMenu
    {
        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Statistics;

        public AlgorithmId AlgorithmId => StandardAlgorithmIds.RoiStatistics;

        public bool RequiresRoi => true;

        public Type ContextType => typeof(ICircle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            if (obj is not ICircle circle) return [];
            var properties = obj switch
            {
                IDrawingVisual drawing => drawing.BaseAttribute as CircleProperties,
                IDrawingVisualDatum datum => datum.BaseAttribute as CircleProperties,
                _ => obj as CircleProperties
            };
            bool finite = ShapeGeometry.TryGetEllipseBounds(circle.Center, circle.Radius, circle.Radius, out var bounds);
            var selection = new SelectResult { ShapeType = SelectShapeType.Circle, Center = circle.Center, Radius = circle.Radius, Rect = bounds };
            return new RoiStatisticsEditorTool(image, draw).DrawingItems(obj, selection,
                finite && circle.Radius > 0 && (properties == null || properties.RadiusX == properties.RadiusY));
        }
    }

    public sealed class RoiStatisticsPolygonDrawingContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IDVContextMenu, IAlgorithmCatalogBoundMenu
    {
        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Statistics;

        public AlgorithmId AlgorithmId => StandardAlgorithmIds.RoiStatistics;

        public bool RequiresRoi => true;

        public Type ContextType => typeof(DVPolygon);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            if (obj is not DVPolygon polygon || polygon.Points.Count < 3) return [];
            var selection = new SelectResult { ShapeType = SelectShapeType.Polygon, Points = [.. polygon.Points] };
            selection.Rect = PointCollectionGeometry.GetBounds(selection.Points);
            return new RoiStatisticsEditorTool(image, draw).DrawingItems(obj, selection,
                polygon.Attribute.Rotation == 0 && polygon.IsComple && TransientRoiSelectionSession.IsValidPolygon(selection.Points));
        }
    }

}
