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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageComparison
{
    /// <summary>ImageView adapter for strict two-input image comparison.</summary>
    public sealed class ImageComparisonEditorTool
    {
        private readonly ImageProcessingContext _image;
        private readonly Guid _ownerId = Guid.NewGuid();

        // Keep the public constructor for existing callers. The image's workbench now owns ROI drawing.
        public ImageComparisonEditorTool(ImageProcessingContext image, DrawEditorContext draw) => _image = image;

        public void Execute() => AnalysisWorkbenchTool.Open(_image, WorkbenchMode.Analysis, ActionId(null));

        public void Execute(SelectShapeType shapeType) =>
            AnalysisWorkbenchTool.Open(_image, WorkbenchMode.Analysis, ActionId(shapeType));

        internal static string ActionId(SelectShapeType? shape) => shape switch
        {
            null => "ImageComparisonWhole",
            SelectShapeType.Rectangle => "ImageComparisonRectangle",
            SelectShapeType.Circle => "ImageComparisonCircle",
            SelectShapeType.Polygon => "ImageComparisonPolygon",
            _ => throw new NotSupportedException($"ROI selection type {shape} is unsupported."),
        };

        internal async Task ExecuteAsync(
            string candidatePath,
            ImageComparisonParameters parameters,
            AlgorithmRoi? roi,
            ImageSelectionScope? expectedScope,
            Action<AlgorithmResult, Func<AlgorithmResult, Window>> workbench)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);
            ArgumentNullException.ThrowIfNull(parameters);
            if (parameters.Validate() is { IsValid: false } invalid)
                throw new InvalidDataException(string.Join(Environment.NewLine, invalid.Issues.Select(issue => issue.Message)));

            var owner = AlgorithmAnalysisWindowOwner.Capture();
            Guid documentId = _image.DocumentInstanceId;
            var reference = ImageAlgorithmInputFactory.Acquire(_image, expectedScope, "reference");
            using var referenceBuffer = reference.Image;
            var referenceSnapshot = Snapshot(_image.ViewBitmapSource as BitmapSource
                ?? throw new InvalidOperationException("当前 ImageView 没有可比较的位图。"));
            var candidateSnapshot = await Task.Run(() => Load(candidatePath));
            if (!long.TryParse(reference.SourceRevision, NumberStyles.Integer, CultureInfo.InvariantCulture, out long revision)
                || _image.IsDisposed || _image.DocumentInstanceId != documentId || !_image.IsCurrentImageRevision(revision))
                throw new InvalidOperationException(LocalizedText.Get("当前图像在创建比较快照时已改变，请重试。"));

            using var candidateBuffer = ImageAlgorithmInputFactory.Copy(candidateSnapshot);
            var candidate = new AlgorithmInput
            {
                Name = "candidate",
                Image = candidateBuffer,
                Ownership = AlgorithmInputOwnership.Transferred,
                SourceUri = Path.GetFullPath(candidatePath),
                ColorSpace = "encoded-device-values",
            };
            var invocation = new AlgorithmInvocation
            {
                AlgorithmId = StandardAlgorithmIds.ImageComparison,
                ParameterSchemaVersion = parameters.SchemaVersion,
                Parameters = AlgorithmJson.ToElement(parameters),
                Inputs =
                [
                    new AlgorithmInputReference("reference", Revision: reference.SourceRevision),
                    new AlgorithmInputReference("candidate", Uri: candidate.SourceUri),
                ],
                Roi = roi,
                Metadata = ImageComparisonOutputPlan.CreateMetadata(ImageComparisonArtifactOutputs.InteractiveVisualizations),
            };
            using var cancellation = ImageAlgorithmAnalysisSession.Begin(_image, documentId, revision, _ownerId, invocation.InvocationId);
            ImageAlgorithmProgressWindow? progress = null;
            AlgorithmResult? result = null;
            try
            {
                if (cancellation.IsCancellationRequested) return;
                progress = new ImageAlgorithmProgressWindow(LocalizedText.Get("图像比较"), cancellation);
                if (!owner.TryAssign(progress)) return;
                progress.ShowDelayed();
                result = await _image.AlgorithmRuntime.Runner.RunAsync(new AlgorithmRunRequest
                {
                    Invocation = invocation,
                    Inputs = [reference, candidate],
                    RequiredCapabilities = AlgorithmInvocationCapabilities.Derive(
                        AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
                        inputCount: 2,
                        hasRoi: roi != null),
                    Progress = new Progress<AlgorithmProgress>(progress.Report),
                }, cancellation.Token);
                progress.Complete();
                if (result.Status == AlgorithmResultStatus.Cancelled || cancellation.IsCancellationRequested
                    || !ImageAlgorithmAnalysisSession.IsCurrent(_image, documentId, revision, invocation.InvocationId)) return;
                if (result.Status != AlgorithmResultStatus.Succeeded)
                    throw new InvalidDataException(string.Join(Environment.NewLine, result.Failures.Select(f => $"[{f.Code}] {f.Message}")));

                string candidateName = Path.GetFileName(candidatePath);
                workbench(result, value => new ImageComparisonResultWindow(value, referenceSnapshot, candidateSnapshot, candidateName, _image, draw: null));
                result = null;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                result?.Dispose();
                progress?.Complete();
                ImageAlgorithmAnalysisSession.CompleteRun(_image, invocation.InvocationId, cancellation);
                ImageAlgorithmAnalysisSession.Release(_image, invocation.InvocationId);
            }
        }

        internal static BitmapSource Load(string filePath)
        {
            if (!File.Exists(filePath)) throw new FileNotFoundException("图像文件不存在。", filePath);
            using FileStream stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("图像文件没有可读取的帧。");
            BitmapSource frame = decoder.Frames[0];
            _ = ImageAlgorithmInputFactory.FromPixelFormat(frame.Format);
            return Snapshot(frame);
        }

        private static WriteableBitmap Snapshot(BitmapSource source)
        {
            WriteableBitmap snapshot = new(source);
            if (snapshot.CanFreeze) snapshot.Freeze();
            return snapshot;
        }
    }

    public sealed class ImageComparisonContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IIEditorToolContextMenu, IAlgorithmCatalogBoundMenu
    {
        public AlgorithmId AlgorithmId => StandardAlgorithmIds.ImageComparison;

        public int PlannedInputCount => 2;

        public List<MenuItemMetadata> GetContextMenuItems()
        {
            ImageComparisonEditorTool tool = new(image, draw);
            return
            [
                new MenuItemMetadata
                {
                    OwnerGuid = AlgorithmMenuGroups.Statistics.Id,
                    GuidId = "ImageComparison",
                    Order = 3,
                    Header = LocalizedText.Get("图像比较"),
                },
                Item(null, "全图比较...", 0),
                Item(SelectShapeType.Rectangle, "矩形 ROI...", 1),
                Item(SelectShapeType.Circle, "圆形 ROI...", 2),
                Item(SelectShapeType.Polygon, "多边形 ROI...", 3),
            ];

            MenuItemMetadata Item(SelectShapeType? shape, string header, int order) => new()
            {
                OwnerGuid = "ImageComparison",
                GuidId = ImageComparisonEditorTool.ActionId(shape),
                Order = order,
                Header = header,
                Command = new RelayCommand(_ =>
                {
                    if (shape.HasValue) tool.Execute(shape.Value);
                    else tool.Execute();
                }, _ => CanExecute(shape.HasValue)),
            };
        }

        private bool CanExecute(bool hasRoi)
            => image.AlgorithmRuntime.Catalog.TryResolve(AlgorithmId, out AlgorithmDescriptor? descriptor)
                && descriptor != null
                && StandardAlgorithmAdapterContract.IsCompatible(descriptor)
                && StandardAlgorithmAdapterContract.TryGetInteractiveRequiredCapabilities(
                    descriptor,
                    inputCount: 2,
                    hasRoi,
                    AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
                    out AlgorithmHostCapabilities required)
                && image.AlgorithmRuntime.CanExecuteDescriptor(descriptor, required);
    }
}
