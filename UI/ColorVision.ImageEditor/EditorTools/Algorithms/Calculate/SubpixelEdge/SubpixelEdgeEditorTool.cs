using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SubpixelEdge
{
    /// <summary>ImageView adapter for the catalog-backed subpixel caliper provider.</summary>
    public sealed class SubpixelEdgeEditorTool(ImageProcessingContext image, DrawEditorContext draw)
    {
        private readonly Guid _ownerId = Guid.NewGuid();

        public async void ExecuteHorizontal()
        {
            SubpixelEdgeParameters? parameters = EditParameters();
            if (parameters == null || image.ViewBitmapSource is not BitmapSource bitmap) return;
            SelectResult? selection = await new TransientRoiSelectionSession(draw, SelectShapeType.Rectangle).Start();
            if (selection == null) return;
            (double scaleX, double scaleY) = ImageProfile.ImageProfileEditorTool.PixelScale(bitmap);
            double y = (selection.Rect.Top + selection.Rect.Height / 2) * scaleY;
            await ExecuteAsync(new PolylineAlgorithmRoi(
                [new AlgorithmPoint(selection.Rect.Left * scaleX, y), new AlgorithmPoint(selection.Rect.Right * scaleX, y)]), parameters, selection.SourceScope);
        }

        public async void ExecuteVertical()
        {
            SubpixelEdgeParameters? parameters = EditParameters();
            if (parameters == null || image.ViewBitmapSource is not BitmapSource bitmap) return;
            SelectResult? selection = await new TransientRoiSelectionSession(draw, SelectShapeType.Rectangle).Start();
            if (selection == null) return;
            (double scaleX, double scaleY) = ImageProfile.ImageProfileEditorTool.PixelScale(bitmap);
            double x = (selection.Rect.Left + selection.Rect.Width / 2) * scaleX;
            await ExecuteAsync(new PolylineAlgorithmRoi(
                [new AlgorithmPoint(x, selection.Rect.Top * scaleY), new AlgorithmPoint(x, selection.Rect.Bottom * scaleY)]), parameters, selection.SourceScope);
        }

        public async void ExecutePolyline()
        {
            SubpixelEdgeParameters? parameters = EditParameters();
            if (parameters == null || image.ViewBitmapSource is not BitmapSource bitmap) return;
            SelectResult? selection = await new TransientRoiSelectionSession(draw, SelectShapeType.Polygon).Start();
            if (selection == null || selection.Points.Count < 2) return;
            (double scaleX, double scaleY) = ImageProfile.ImageProfileEditorTool.PixelScale(bitmap);
            await ExecuteAsync(new PolylineAlgorithmRoi(
                selection.Points.Select(point => new AlgorithmPoint(point.X * scaleX, point.Y * scaleY)).ToArray()), parameters, selection.SourceScope);
        }

        internal async Task ExecuteAsync(PolylineAlgorithmRoi roi, SubpixelEdgeParameters parameters, ImageSelectionScope? expectedScope = null)
        {
            AlgorithmInvocation invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.SubpixelEdge, parameters, roi);
            Guid documentId = image.DocumentInstanceId;
            AlgorithmInput input;
            try { input = ImageAlgorithmInputFactory.Acquire(image, expectedScope); }
            catch (Exception exception)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), exception.Message, LocalizedText.Get("亚像素边缘"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            if (!long.TryParse(input.SourceRevision, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sourceRevision))
            {
                input.Image.Dispose();
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Get("无法确定当前图像 revision。"), LocalizedText.Get("亚像素边缘"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            using CancellationTokenSource cancellation = ImageAlgorithmAnalysisSession.Begin(
                image,
                documentId,
                sourceRevision,
                _ownerId,
                invocation.InvocationId);
            ImageAlgorithmProgressWindow progressWindow;
            try
            {
                progressWindow = new ImageAlgorithmProgressWindow("亚像素边缘", cancellation) { Owner = Application.Current.GetActiveWindow() };
                progressWindow.Show();
            }
            catch (Exception exception)
            {
                input.Image.Dispose();
                ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                MessageBox.Show(Application.Current.GetActiveWindow(), exception.Message, LocalizedText.Get("亚像素边缘"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            AlgorithmResult result;
            try
            {
                LocalAlgorithmPreferences.Current.Commit(parameters);
                Progress<AlgorithmProgress> progress = new(value => progressWindow.Report(value));
                result = await image.AlgorithmRuntime.Runner.RunAsync(new AlgorithmRunRequest
                {
                    Invocation = invocation,
                    Inputs = [input],
                    RequiredCapabilities = AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
                    Progress = progress,
                }, cancellation.Token);
            }
            catch (Exception exception)
            {
                input.Image.Dispose();
                ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                if (!progressWindow.WasCancelled)
                    MessageBox.Show(progressWindow.Owner, exception.Message, LocalizedText.Get("亚像素边缘"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            finally
            {
                progressWindow.Complete();
                ImageAlgorithmAnalysisSession.CompleteRun(image, invocation.InvocationId, cancellation);
            }

            if (result.Status == AlgorithmResultStatus.Cancelled || progressWindow.WasCancelled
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
                MessageBox.Show(progressWindow.Owner, message, LocalizedText.Get("亚像素边缘失败"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            if (!ImageAlgorithmAnalysisSession.CanPresent(image, documentId, sourceRevision, invocation.InvocationId, out Window? previous))
            {
                result.Dispose();
                ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                return;
            }
            previous?.Close();
            try
            {
                SubpixelEdgeResultWindow window = new(result, image, draw) { Owner = Application.Current.GetActiveWindow() };
                if (!ImageAlgorithmAnalysisSession.Present(image, invocation.InvocationId, window))
                {
                    window.Close();
                    result.Dispose();
                    ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                    return;
                }
                window.Show();
            }
            catch (Exception exception)
            {
                result.Dispose();
                ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
                MessageBox.Show(Application.Current.GetActiveWindow(), exception.Message, LocalizedText.Get("亚像素边缘结果"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static SubpixelEdgeParameters? EditParameters()
        {
            var parameters = LocalAlgorithmPreferences.Current.Create<SubpixelEdgeParameters>();
            PropertyEditorWindow window = new(parameters)
            {
                Title = LocalizedText.Get("亚像素边缘参数"),
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            bool submitted = false;
            window.Submitted += (_, _) => submitted = true;
            window.ShowDialog();
            return submitted ? parameters : null;
        }
    }

    public sealed class SubpixelEdgeContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IIEditorToolContextMenu, IAlgorithmCatalogBoundMenu
    {
        public AlgorithmId AlgorithmId => StandardAlgorithmIds.SubpixelEdge;

        public bool RequiresRoi => true;

        public List<MenuItemMetadata> GetContextMenuItems()
        {
            SubpixelEdgeEditorTool tool = new(image, draw);
            return
            [
                new MenuItemMetadata { OwnerGuid = AlgorithmMenuGroups.Localization.Id, GuidId = "SubpixelEdge", Order = 7, Header = LocalizedText.Get("亚像素边缘") },
                Item("SubpixelEdgeHorizontal", "水平卡尺...", 0, tool.ExecuteHorizontal),
                Item("SubpixelEdgeVertical", "垂直卡尺...", 1, tool.ExecuteVertical),
                Item("SubpixelEdgePolyline", "折线卡尺组...", 2, tool.ExecutePolyline),
            ];
        }

        private static MenuItemMetadata Item(string id, string header, int order, Action execute) => new()
        {
            OwnerGuid = "SubpixelEdge",
            GuidId = id,
            Order = order,
            Header = header,
            Command = new RelayCommand(_ => execute()),
        };
    }
}
