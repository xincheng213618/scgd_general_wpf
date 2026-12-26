using ColorVision.Engine.Media;
using ColorVision.Engine.Services.POI;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using cvColorVision;
using FlowEngineLib.Algorithm;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ColorVision.ImageEditor.Tif;

namespace ColorVision.Engine.Services.Devices.Camera.Local
{
    internal readonly record struct MotorPreviewScore(int Position, EvaFunc Evaluation, double Score)
    {
        internal static MotorPreviewScore Measure(LocalFlowFrame frame, int position, EvaFunc evaluation, bool sourceIsRgb)
        {
            using var lease = frame.Acquire();
            var m = lease.Metadata;
            if (!lease.HasRaw || checked(m.Width * m.Height * m.Channels * (m.SourceBpp / 8)) != lease.RawLength)
                throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_InvalidFrame"));

            var image = new LocalAutoFocusFrame(lease.RawPointer, m.Width, m.Height, m.SourceBpp, m.Channels, sourceIsRgb);
            return new(position, evaluation, image.Score(evaluation));
        }
    }

    // Copy before a flow hands its mutable buffers downstream. The view retains only the latest snapshot.
    internal sealed class LocalCameraPreview
    {
        internal required WriteableBitmap Bitmap { get; init; }
        internal required byte[] CieData { get; init; }
        internal required LocalFrameMetadata Metadata { get; init; }
        internal required float[] Exposure { get; init; }
        internal required ColorVisionTiffParameters Parameters { get; init; }
        internal string RawFilePath { get; init; } = string.Empty;
        internal ColorCalibrationSnapshot? RawCalibration { get; init; }
        internal MotorPreviewScore? MotorScore { get; init; }
        private CVImageFlipMode ExportFlip { get; init; }

        public static LocalCameraPreview Create(LocalFlowFrame frame) => Create(frame, null);

        internal static LocalCameraPreview Create(LocalFlowFrame frame, MotorPreviewScore? motorScore)
        {
            using LocalFlowFrameLease lease = frame.Acquire();
            LocalFrameMetadata metadata = lease.Metadata;
            ColorCalibrationSnapshot? rawCalibration = lease.ColorCalibration;
            bool storedFlip = frame.SavedRawFlipApplied ?? (lease.IsRawFlipApplied || rawCalibration?.CanReplay == true);
            if (rawCalibration != null)
                rawCalibration = rawCalibration with { AppliedRawFlip = storedFlip ? metadata.FlipMode : CVImageFlipMode.None };
            return new LocalCameraPreview
            {
                Bitmap = CreateBitmap(lease, frame.IsRawFlipApplied), CieData = lease.CopyCieToArray(), Metadata = metadata,
                Exposure = (float[])metadata.Exposure.Clone(),
                Parameters = CameraFileMetadata.CreateParameters(metadata, lease.ColorCalibration, lease.CalibrationProvenance),
                RawFilePath = frame.CvRawFilePath,
                RawCalibration = rawCalibration,
                MotorScore = motorScore,
                ExportFlip = storedFlip ? CVImageFlipMode.None : metadata.FlipMode,
            };
        }

        internal static LocalCameraPreview CreateFromBorrowedRaw(IntPtr pixels, int length, LocalFrameMetadata metadata)
            => new()
            {
                Bitmap = CreateFrozenRawBitmap(pixels, length, metadata, metadata.FlipMode), CieData = [], Metadata = metadata,
                Exposure = (float[])metadata.Exposure.Clone(), Parameters = CameraFileMetadata.CreateParameters(metadata, null, null),
                ExportFlip = metadata.FlipMode,
            };

        internal CVCIEFile CreateExportHeader()
        {
            var header = LocalFrameFileService.CreateRawHeader(Metadata, Exposure);
            header.FilePath = RawFilePath;
            return header;
        }

        internal IReadOnlyDictionary<string, CVFileProperty> CreateExportProperties()
            => LocalFrameFileService.CreateRawProperties(Metadata, RawCalibration, Parameters.CalibrationSummary);

        internal byte[] CopyExportPixels()
        {
            int stride = checked(Metadata.Width * Metadata.Channels * (Metadata.SourceBpp / 8));
            byte[] pixels = GC.AllocateUninitializedArray<byte>(checked(stride * Metadata.Height));
            Bitmap.CopyPixels(pixels, stride, 0);
            // Undo the WPF channel order and any display-only mirror, preserving the CVRAW sample layout.
            if (Metadata.Channels == 3 && Metadata.SourceBpp == 16)
                LocalFrameFileService.SwapRgb48ToBgr48(pixels);
            if (ExportFlip != CVImageFlipMode.None)
            {
                MatType type = MatType.MakeType(Metadata.SourceBpp == 16 ? MatType.CV_16U : MatType.CV_8U, Metadata.Channels);
                using Mat image = Mat.FromPixelData(Metadata.Height, Metadata.Width, type, pixels, stride);
                Cv2.Flip(image, image, LocalFrameMirrorService.ToOpenCvFlipMode(ExportFlip));
            }
            return pixels;
        }

        internal PoiMeasurementBuffer? CreateReplayMeasurement()
        {
            if (RawCalibration is not { CanReplay: true } snapshot) return null;
            if (Bitmap.Format == PixelFormats.Rgb48)
                return new PoiMeasurementBuffer(new RawColorMeasurementSource(Bitmap, snapshot with { InterleavedBgr = false }));

            int stride = checked(Metadata.Width * Metadata.Channels * (Metadata.SourceBpp / 8));
            byte[] pixels = GC.AllocateUninitializedArray<byte>(checked(stride * Metadata.Height));
            Bitmap.CopyPixels(pixels, stride, 0);
            using CVCIEFile raw = CreateExportHeader();
            raw.Data = pixels;
            return new PoiMeasurementBuffer(raw, snapshot with { InterleavedBgr = true });
        }

        internal static BitmapSource CreateBitmap(LocalFlowFrame frame)
        {
            using LocalFlowFrameLease lease = frame.Acquire();
            return CreateBitmap(lease, frame.IsRawFlipApplied);
        }

        private static WriteableBitmap CreateBitmap(LocalFlowFrameLease lease, bool flipApplied)
        {
            LocalFrameMetadata metadata = lease.Metadata;
            CVImageFlipMode displayFlip = flipApplied ? CVImageFlipMode.None : metadata.FlipMode;
            return CreateFrozenRawBitmap(lease.RawPointer, lease.RawLength, metadata, displayFlip);
        }

        private static WriteableBitmap CreateFrozenRawBitmap(IntPtr pixels, int length, LocalFrameMetadata metadata, CVImageFlipMode displayFlip)
        {
            WriteableBitmap bitmap = CreateRawBitmap(pixels, length, metadata.SourceBpp, metadata.Channels, metadata.Width, metadata.Height, displayFlip);
            bitmap.Freeze();
            return bitmap;
        }

        private static WriteableBitmap CreateRawBitmap(IntPtr raw, int length, int bpp, int channels, int width, int height,
            CVImageFlipMode displayFlip)
        {
            MatType matType = (bpp, channels) switch
            {
                (8, 1) => MatType.CV_8UC1,
                (8, 3) => MatType.CV_8UC3,
                (16, 1) => MatType.CV_16UC1,
                (16, 3) => MatType.CV_16UC3,
                _ => throw new InvalidOperationException("本地预览的 RAW 图像格式无效。")
            };
            int stride = checked(width * channels * (bpp / 8));
            if (width <= 0 || height <= 0 || raw == IntPtr.Zero || length != checked(stride * height))
                throw new InvalidOperationException("本地预览的 RAW 图像格式或长度无效。");
            // Use the CVRAW decoder's BGR-to-WPF conversion, including BGR16 -> Rgb48.
            // The converter owns the display copy; neither source samples nor their order are changed.
            using Mat mat = Mat.FromPixelData(height, width, matType, raw, stride);
            WriteableBitmap bitmap = mat.CreateDisplayBitmap();
            if (displayFlip == CVImageFlipMode.None) return bitmap;

            // Orient the private display buffer without modifying the frame or allocating a second bitmap.
            bitmap.Lock();
            try
            {
                using Mat display = Mat.FromPixelData(height, width, matType, bitmap.BackBuffer, bitmap.BackBufferStride);
                Cv2.Flip(display, display, LocalFrameMirrorService.ToOpenCvFlipMode(displayFlip));
                bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
            }
            finally { bitmap.Unlock(); }
            return bitmap;
        }

        private PoiMeasurementBuffer? CreateMeasurement(out CVCIEFile? xyz)
        {
            xyz = CieData.Length == 0 ? null : new CVCIEFile
            {
                Cols = Metadata.Width, Rows = Metadata.Height, Bpp = Metadata.CieBpp,
                Channels = CieData.Length / checked(Metadata.Width * Metadata.Height * (Metadata.CieBpp / 8)),
                FileExtType = CVType.CIE, Data = CieData,
            };
            return xyz != null ? new PoiMeasurementBuffer(xyz.Data, xyz.Cols, xyz.Rows, xyz.Bpp, xyz.Channels) : CreateReplayMeasurement();
        }

        public async Task<bool> ShowAsync(ImageView view, bool copyBitmap = true, bool fitToView = false, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return false;
            // Supersede an unfinished history open, but keep a completed frame and its measurements together until the replacement is ready.
            if (!view.ImageOpenCompletion.IsCompleted) view.ReleaseImageContent();
            bool empty = view.ViewBitmapSource == null;
            var openers = view.IEditorToolFactory.IImageOpens;
            CVRawOpen? rawOpener = openers.GetValueOrDefault(".cvraw") as CVRawOpen ?? openers.GetValueOrDefault(".cvcie") as CVRawOpen;
            PoiMeasurementBuffer? measurement = null;
            CvRawLayerController? controller = null;
            try
            {
                WriteableBitmap? display = null;
                if (rawOpener != null && Metadata.Width == Bitmap.PixelWidth && Metadata.Height == Bitmap.PixelHeight
                    && Metadata.SourceBpp is 8 or 16 && Metadata.Channels is 1 or 3)
                {
                    long version = view.ContentVersion;
                    var fileOpen = view.ImageOpenCompletion;
                    measurement = CreateMeasurement(out var xyz);
                    // A layer change on the previous frame changes its pixels, not the selected camera result.
                    string? selected;
                    do
                    {
                        selected = empty ? null : view.UserSelectedLayerId;
                        string layerId = selected ?? (CvcieDisplayConfig.Current.EnableTrueColor ? "cie-srgb" : "composite");
                        controller?.Dispose();
                        controller = CvRawLayerController.CreateCapturedRaw(view, this, xyz, measurement?.RawSource, layerId);
                        display = await controller.PrepareCaptureDisplayAsync(cancellationToken);
                        if (cancellationToken.IsCancellationRequested || view.ContentVersion != version
                            || !ReferenceEquals(view.ImageOpenCompletion, fileOpen)) return false;
                    }
                    while (!empty && view.UserSelectedLayerId != selected);
                }

                display ??= copyBitmap ? new WriteableBitmap(Bitmap) : Bitmap;
                bool published = false;
                using var publication = view.BeginImageContentPublication(() => published);
                if (!PublishBitmap(view, display)) return false;
                if (controller != null)
                {
                    if (!rawOpener!.TryAttachCapturedRaw(view, this, measurement, controller)) return false;
                    // The opener and the view now own the measurement buffer and the layer controller.
                    measurement = null;
                    controller = null;
                }
                if (fitToView) view.UpdateLayout();
                if (empty || fitToView) view.UpdateZoomAndScale();
                view.SetImageParameterRecord(Parameters);
                published = true;
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return false; }
            finally
            {
                controller?.Dispose();
                measurement?.Dispose();
            }
        }

        private static bool PublishBitmap(ImageView view, WriteableBitmap display)
        {
            view.ReleaseImageContent();
            view.IEditorToolFactory.ApplyImageOpenTools(null);
            view.SetLayerController(null);
            view.Config.ClearProperties();
            long revision = view.ImageRevision;
            long contentVersion = view.ContentVersion;
            var fileOpen = view.ImageOpenCompletion;
            view.OpenImage(display);
            return view.IsCurrentImageRevision(revision + 1) && view.ContentVersion == contentVersion + 1
                && ReferenceEquals(view.ViewBitmapSource, display) && ReferenceEquals(view.ImageOpenCompletion, fileOpen);
        }
    }
}
