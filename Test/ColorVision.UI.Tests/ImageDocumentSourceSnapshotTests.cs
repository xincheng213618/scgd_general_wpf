using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Documents;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class ImageDocumentSourceSnapshotTests
{
    [Fact]
    public void AlgorithmCaptureKeepsPrivatePixels()
    {
        WpfTestHost.Invoke(() =>
        {
            byte[] original = [10, 20, 30, 40];
            WriteableBitmap source = CreateBitmap(original);
            using ImageView view = CreateView(source);
            ImageProcessingContext context = view.EditorContext.ProcessingContext;
            long revision = context.ImageRevision;

            (AlgorithmImageBuffer image, long capturedRevision) = ImageAlgorithmInputFactory.AcquireCurrentFrame(context);
            using (image)
            {
                Assert.Equal(revision, capturedRevision);
                Assert.True(context.IsCurrentImageRevision(capturedRevision));
                Assert.Equal(original, image.Data.ToArray());

                source.WritePixels(new Int32Rect(0, 0, 4, 1), new byte[] { 90, 80, 70, 60 }, 4, 0);

                Assert.Equal(original, image.Data.ToArray());
                Assert.Same(source, context.ViewBitmapSource);
            }
        });
    }

    [Fact]
    public void CaptureDetectsACompatibilityReplacement()
    {
        WpfTestHost.Invoke(() =>
        {
            using ImageDocument document = new(Dispatcher.CurrentDispatcher);
            WriteableBitmap first = CreateBitmap([1, 2, 3, 4]);
            WriteableBitmap replacement = CreateBitmap([5, 6, 7, 8]);
            document.AssignSource(first);
            (ImageSource? source, long revision) = document.CaptureSourceState();
            Assert.Same(first, source);
            int changes = 0;
            document.Changed += (_, _, _) => changes++;

            document.AssignSource(replacement);
            (ImageSource? currentSource, long currentRevision) = document.CaptureSourceState();
            (ImageSource? repeatedSource, long repeatedRevision) = document.CaptureSourceState();

            Assert.Same(replacement, currentSource);
            Assert.Equal(revision + 1, currentRevision);
            Assert.Same(replacement, repeatedSource);
            Assert.Equal(currentRevision, repeatedRevision);
            Assert.Equal(1, changes);
            Assert.False(document.IsCurrent(revision));
            Assert.True(document.IsCurrent(currentRevision));
        });
    }

    [Fact]
    public void ExistingLeaseRemainsReadableAfterMetadataCapture()
    {
        WpfTestHost.Invoke(() =>
        {
            using ImageDocument document = new(Dispatcher.CurrentDispatcher);
            byte[] original = [1, 2, 3, 4];
            byte[] replacementPixels = [5, 6, 7, 8];
            document.AssignSource(CreateBitmap(original));
            using ImageFrameLease previous = Assert.IsType<ImageFrameLease>(document.AcquireFrame());
            long revision = previous.Revision;

            WriteableBitmap replacement = CreateBitmap(replacementPixels);
            document.AssignSource(replacement);
            (ImageSource? source, long currentRevision) = document.CaptureSourceState();

            Assert.Same(replacement, source);
            Assert.Equal(revision + 1, currentRevision);
            Assert.False(document.IsCurrent(previous.Revision));
            Assert.Equal(original, ReadLease(previous));

            using ImageFrameLease current = Assert.IsType<ImageFrameLease>(document.AcquireFrame());
            Assert.Equal(currentRevision, current.Revision);
            Assert.Equal(replacementPixels, ReadLease(current));
            Assert.Equal(original, ReadLease(previous));
        });
    }

    [Fact]
    public void CaptureReconcilesASourceReplacedAfterAReentrantNativeAcquisition()
    {
        WpfTestHost.Invoke(() =>
        {
            using ImageDocument document = new(Dispatcher.CurrentDispatcher);
            WriteableBitmap first = CreateBitmap([1, 2, 3, 4]);
            byte[] intermediatePixels = [5, 6, 7, 8];
            WriteableBitmap intermediate = CreateBitmap(intermediatePixels);
            byte[] finalPixels = [9, 10, 11, 12];
            WriteableBitmap final = CreateBitmap(finalPixels);
            document.AssignSource(first);
            long revision = document.CaptureSourceState().Revision;
            ImageFrameLease? reentrantLease = null;
            List<(long Previous, long Current)> changes = [];
            bool capturedIntermediate = false;
            bool assignedFinal = false;
            document.Changed += (_, previous, current) =>
            {
                changes.Add((previous, current));
                if (capturedIntermediate) return;
                capturedIntermediate = true;
                Assert.Same(intermediate, document.CaptureSourceState().Source);
                reentrantLease = Assert.IsType<ImageFrameLease>(document.AcquireFrame());
            };
            document.Changed += (_, _, _) =>
            {
                if (assignedFinal) return;
                assignedFinal = true;
                document.AssignSource(final);
            };

            try
            {
                document.AssignSource(intermediate);
                (ImageSource? source, long currentRevision) = document.CaptureSourceState();

                Assert.Same(final, source);
                Assert.Equal(revision + 2, currentRevision);
                Assert.Equal(new[] { (revision, revision + 1), (revision + 1, revision + 2) }, changes);
                ImageFrameLease intermediateLease = Assert.IsType<ImageFrameLease>(reentrantLease);
                Assert.Equal(revision + 1, intermediateLease.Revision);
                Assert.False(document.IsCurrent(intermediateLease.Revision));
                Assert.Equal(intermediatePixels, ReadLease(intermediateLease));
                using ImageFrameLease finalLease = Assert.IsType<ImageFrameLease>(document.AcquireFrame());
                Assert.Equal(currentRevision, finalLease.Revision);
                Assert.Equal(finalPixels, ReadLease(finalLease));
            }
            finally
            {
                reentrantLease?.Dispose();
            }
        });
    }

    [Fact]
    public void StartingAPreviewRejectsASourceReplacedByTheCaptureRetirementCallback()
    {
        WpfTestHost.Invoke(() =>
        {
            using ImageView view = CreateView(CreateBitmap([1, 2, 3, 4]));
            ImageProcessingContext context = view.EditorContext.ProcessingContext;
            _ = view.Document.CaptureSourceState();
            WriteableBitmap intermediate = CreateBitmap([5, 6, 7, 8]);
            WriteableBitmap final = CreateBitmap([9, 10, 11, 12]);
            context.ViewBitmapSource = intermediate;
            bool replaced = false;
            view.Document.Changed += (_, _, _) =>
            {
                if (replaced) return;
                replaced = true;
                context.ViewBitmapSource = final;
            };

            Assert.Throws<OperationCanceledException>(() => ImageAlgorithmPreviewSession.Start(context));

            Assert.True(replaced);
            Assert.Same(final, context.ViewBitmapSource);
            Assert.False(context.HasActiveAlgorithmPreview);
            Assert.Null(context.Presentation.FunctionImage);
        });
    }

    private static ImageView CreateView(WriteableBitmap source)
    {
        ResourceDictionary resources = Application.Current.Resources;
        resources["TextBox.Small"] = new Style(typeof(TextBox));
        resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        resources["ToolBarImage"] = new Style(typeof(Image));
        resources["BaseStyle"] = new Style(typeof(Control));
        resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
        ImageView view = new();
        view.SetImageSource(source, enableEditorImageServices: false, configureDefaultLayerController: false);
        return view;
    }

    private static WriteableBitmap CreateBitmap(byte[] pixels)
    {
        WriteableBitmap bitmap = new(4, 1, 96, 96, PixelFormats.Gray8, null);
        bitmap.WritePixels(new Int32Rect(0, 0, 4, 1), pixels, 4, 0);
        return bitmap;
    }

    private static byte[] ReadLease(ImageFrameLease lease)
    {
        byte[] pixels = new byte[4];
        Marshal.Copy(lease.Image.pData, pixels, 0, pixels.Length);
        return pixels;
    }
}
