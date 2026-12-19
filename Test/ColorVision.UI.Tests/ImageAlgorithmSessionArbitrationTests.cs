using ColorVision.Algorithms;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImageAlgorithmSessionArbitrationTests
{
    [Fact]
    public async Task CatalogPreviewClaimsTheCanonicalDisplayAndUsesItsPrivateSnapshotUntilOneMutableCommit()
    {
        AlgorithmDescriptor descriptor = Descriptor("test.catalog-first-image");
        AlgorithmCatalog catalog = new();
        catalog.Register(descriptor);
        TaskCompletionSource<bool> providerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseProvider = new(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[]? observedInput = null;
        BlockingProvider provider = new(descriptor.Id, providerStarted, releaseProvider, 91,
            input => observedInput = input.Image.Data.ToArray());
        using AlgorithmExecutionScheduler scheduler = new(cpuConcurrency: 1);
        AlgorithmRuntime runtime = new(catalog, [provider], scheduler);
        ImageView view = CreateImageView(runtime);
        ImageAlgorithmPreviewSession? session = null;
        Task<AlgorithmResult>? pending = null;
        AlgorithmResult? result = null;
        DependencyPropertyDescriptor? sourceProperty = null;
        EventHandler? sourceChanged = null;
        bool? committedDuringPublication = null;
        try
        {
            ImageProcessingContext context = WpfTestHost.Invoke(() => view.EditorContext.ProcessingContext);
            WriteableBitmap canonical = WpfTestHost.Invoke(() => Assert.IsType<WriteableBitmap>(context.ViewBitmapSource));
            long revision = WpfTestHost.Invoke(() => context.ImageRevision);
            session = WpfTestHost.Invoke(() => ImageAlgorithmPreviewSession.StartForCatalogPreview(context));
            WpfTestHost.Invoke(() =>
            {
                Assert.True(session.OwnsHostPreview);
                Assert.Same(canonical, context.ViewBitmapSource);
                Assert.Same(canonical, context.ImageShow.Source);
                Assert.Null(context.FunctionImage);
                Assert.Equal(revision, context.ImageRevision);
                Assert.Throws<InvalidOperationException>(() => _ = session.PreviewBitmap);
                Assert.False(session.Commit());
                Assert.True(session.OwnsHostPreview);
                Assert.Throws<InvalidOperationException>(() => _ = session.PreviewBitmap);
                // The session must already own private input before the mutable source can be used again.
                canonical.WritePixels(new Int32Rect(0, 0, 4, 2), Enumerable.Repeat((byte)42, 8).ToArray(), 4, 0);
            });
            WpfTestHost.Invoke(() =>
            {
                sourceProperty = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(DrawCanvas))!;
                sourceChanged = (_, _) =>
                {
                    if (ReferenceEquals(context.ImageShow.Source, canonical) || committedDuringPublication.HasValue) return;
                    // Source changes synchronously inside Publish, before its transaction is ready to commit.
                    committedDuringPublication = session.Commit();
                };
                sourceProperty.AddValueChanged(context.ImageShow, sourceChanged);
            });
            pending = session.PreviewAsync(AlgorithmInvocation.Create(descriptor.Id, new NoAlgorithmParameters()));
            await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseProvider.TrySetResult(true);
            result = await pending.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
            Assert.False(committedDuringPublication);
            Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }, observedInput);
            WpfTestHost.Invoke(() =>
            {
                WriteableBitmap preview = session.PreviewBitmap;
                Assert.NotSame(canonical, preview);
                Assert.False(preview.IsFrozen);
                Assert.Same(preview, context.ImageShow.Source);
                Assert.Same(preview, context.FunctionImage);
                Assert.Same(canonical, context.ViewBitmapSource);
                Assert.Equal(revision, context.ImageRevision);
                Assert.Equal((byte)42, Pixel(canonical));
                preview.WritePixels(new Int32Rect(0, 0, 1, 1), new byte[] { 211 }, 1, 0);
                Assert.Equal((byte)42, Pixel(canonical));
                Assert.True(session.Commit());
                Assert.Same(preview, context.ViewBitmapSource);
                Assert.Same(preview, context.ImageShow.Source);
                Assert.Equal((byte)211, Pixel(preview));
                Assert.Null(context.FunctionImage);
                Assert.Equal(revision + 1, context.ImageRevision);
                Assert.False(session.Commit());
                Assert.Equal(revision + 1, context.ImageRevision);
            });
        }
        finally
        {
            releaseProvider.TrySetResult(true);
            try
            {
                if (result == null && pending != null) result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                result?.Dispose();
                WpfTestHost.Invoke(() =>
                {
                    if (sourceProperty != null && sourceChanged != null)
                        sourceProperty.RemoveValueChanged(view.ImageShow, sourceChanged);
                    session?.Dispose();
                    view.Dispose();
                });
            }
        }
    }

    [Fact]
    public async Task DisposedPreviewRetainsInFlightInputUntilRunnerExitsWithoutChangingTheNewSource()
    {
        AlgorithmDescriptor descriptor = Descriptor("test.disposed-preview-input-lifetime");
        AlgorithmCatalog catalog = new();
        catalog.Register(descriptor);
        TaskCompletionSource<bool> providerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseProvider = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AlgorithmInput? submittedInput = null;
        byte[]? observedPixels = null;
        BlockingProvider provider = new(descriptor.Id, providerStarted, releaseProvider, 91,
            input =>
            {
                submittedInput = input;
                observedPixels = input.Image.Data.ToArray();
            });
        using AlgorithmExecutionScheduler scheduler = new(cpuConcurrency: 1);
        AlgorithmRuntime runtime = new(catalog, [provider], scheduler);
        ImageView view = CreateImageView(runtime);
        ImageAlgorithmPreviewSession? session = null;
        Task<AlgorithmResult>? preview = null;
        AlgorithmResult? late = null;
        try
        {
            ImageProcessingContext context = WpfTestHost.Invoke(() => view.EditorContext.ProcessingContext);
            long sourceRevision = WpfTestHost.Invoke(() => context.ImageRevision);
            session = WpfTestHost.Invoke(() => ImageAlgorithmPreviewSession.Start(context));
            preview = session.PreviewAsync(AlgorithmInvocation.Create(descriptor.Id, new NoAlgorithmParameters()));
            await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            (ImageSource source, ImageSource displayed, ImageSource? functionImage, long revision) snapshot = WpfTestHost.Invoke(() =>
            {
                session.Dispose();
                WriteableBitmap replacement = new(4, 2, 96, 96, PixelFormats.Gray8, null);
                replacement.WritePixels(new Int32Rect(0, 0, 4, 2), Enumerable.Repeat((byte)42, 8).ToArray(), 4, 0);
                view.SetImageSource(replacement, enableEditorImageServices: false, configureDefaultLayerController: false);
                return (context.ViewBitmapSource, context.ImageShow.Source, context.FunctionImage, context.ImageRevision);
            });

            releaseProvider.TrySetResult(true);
            late = await preview.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }, observedPixels);
            Assert.NotNull(submittedInput);
            Assert.Equal("source", submittedInput.Name);
            Assert.Equal(sourceRevision.ToString(System.Globalization.CultureInfo.InvariantCulture), submittedInput.SourceRevision);
            Assert.Equal("encoded-device-values", submittedInput.ColorSpace);
            Assert.Equal(AlgorithmInputOwnership.Transferred, submittedInput.Ownership);
            Assert.True(submittedInput.Image.IsDisposed);
            Assert.NotNull(provider.ProducedImage);
            Assert.True(provider.ProducedImage.IsDisposed);
            Assert.Equal(AlgorithmResultStatus.Superseded, late.Status);
            WpfTestHost.Invoke(() =>
            {
                Assert.Same(snapshot.source, context.ViewBitmapSource);
                Assert.Same(snapshot.displayed, context.ImageShow.Source);
                Assert.Same(snapshot.functionImage, context.FunctionImage);
                Assert.Equal(snapshot.revision, context.ImageRevision);
                Assert.Equal((byte)42, Pixel((BitmapSource)context.ViewBitmapSource));
            });
        }
        finally
        {
            releaseProvider.TrySetResult(true);
            if (late == null && preview != null) late = await preview.WaitAsync(TimeSpan.FromSeconds(5));
            late?.Dispose();
            WpfTestHost.Invoke(() => { session?.Dispose(); view.Dispose(); });
        }
    }

    private static ImageView CreateImageView()
        => CreateImageView(ImageAlgorithmPlatform.Runtime);

    private static ImageView CreateImageView(AlgorithmRuntime runtime)
        => WpfTestHost.Invoke(() =>
        {
            EnsureImageViewTestResources();
            ImageView view = new(runtime);
            WriteableBitmap bitmap = new(4, 2, 96, 96, PixelFormats.Gray8, null);
            bitmap.WritePixels(new Int32Rect(0, 0, 4, 2), new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }, 4, 0);
            view.SetImageSource(bitmap, enableEditorImageServices: false, configureDefaultLayerController: false);
            return view;
        });

    private static byte Pixel(BitmapSource bitmap)
    {
        byte[] pixel = new byte[1];
        bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 1, 0);
        return pixel[0];
    }

    private static void EnsureImageViewTestResources()
    {
        Application application = Application.Current ?? new Application();
        application.Resources["TextBox.Small"] = new Style(typeof(TextBox));
        application.Resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        application.Resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        application.Resources["ToolBarImage"] = new Style(typeof(Image));
        application.Resources["BaseStyle"] = new Style(typeof(Control));
        application.Resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        application.Resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
    }

    private static AlgorithmDescriptor Descriptor(string id) => new(
        new AlgorithmId(id),
        new AlgorithmVersion(1, 0, 0),
        id,
        "test",
        "preview arbitration",
        typeof(NoAlgorithmParameters),
        new AlgorithmParameterSchema(1, Array.Empty<AlgorithmParameterField>(), AlgorithmJson.ToElement(new NoAlgorithmParameters())),
        new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Gray8 },
        AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
        OutputFormats: new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Gray8 });

    private sealed class BlockingProvider(
        AlgorithmId algorithmId,
        TaskCompletionSource<bool> started,
        TaskCompletionSource<bool> release,
        byte output,
        Action<AlgorithmInput>? inspectInputAfterRelease = null) : IImageAlgorithmProvider
    {
        public AlgorithmProviderMetadata Metadata { get; } = MetadataFor($"blocking-{algorithmId.Value}");

        public AlgorithmImageBuffer? ProducedImage { get; private set; }

        public bool CanExecuteDescriptor(AlgorithmDescriptor descriptor, out string? reason)
        {
            reason = descriptor.Id == algorithmId ? null : "wrong algorithm";
            return reason == null;
        }

        public bool CanExecute(AlgorithmDescriptor descriptor, IReadOnlyList<AlgorithmInput> inputs, out string? reason)
        {
            reason = descriptor.Id == algorithmId ? null : "wrong algorithm";
            return reason == null;
        }

        public async ValueTask<AlgorithmResult> ExecuteAsync(AlgorithmExecutionContext context, CancellationToken cancellationToken)
        {
            started.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            inspectInputAfterRelease?.Invoke(context.Inputs[0]);
            AlgorithmResult result = Result(output);
            ProducedImage = result.Artifacts.OfType<AlgorithmImageArtifact>().Single().Image;
            return result;
        }
    }

    private static AlgorithmProviderMetadata MetadataFor(string id) => new(
        id,
        id,
        AlgorithmProviderKind.Cpu,
        AlgorithmExecutionPlane.Local,
        1,
        AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
        new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Gray8 });

    private static AlgorithmResult Result(byte output) => new()
    {
        Status = AlgorithmResultStatus.Succeeded,
        Artifacts =
        [
            new AlgorithmImageArtifact(
                "output",
                "primary",
                new AlgorithmImageBuffer(4, 2, 4, AlgorithmImageFormat.Gray8, Enumerable.Repeat(output, 8).ToArray())),
        ],
    };
}
