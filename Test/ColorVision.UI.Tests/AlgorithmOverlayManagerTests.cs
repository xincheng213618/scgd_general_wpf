using ColorVision.Algorithms;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Algorithms;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AlgorithmOverlayManagerTests
{
    [Fact]
    public void PixelMarksLabelsAndPhysicalCirclesCoincideAcrossImageDpi()
    {
        using TestImageView host = new();
        WpfTestHost.Invoke(() =>
        {
            const int width = 192, height = 144;
            byte[] Render(int dpiX, int dpiY)
            {
                var source = new WriteableBitmap(width * dpiX / 96, height * dpiY / 96, dpiX, dpiY, PixelFormats.Bgra32, null);
                host.View.SetImageSource(source, enableEditorImageServices: false, configureDefaultLayerController: false);
                var viewport = host.View.Zoombox1;
                viewport.Measure(new Size(width, height));
                viewport.Arrange(new Rect(0, 0, width, height));
                viewport.ZoomNone();
                Assert.Equal(new Size(width, height), host.View.ImageShow.RenderSize);

                AlgorithmPoint Pixel(double x, double y) => new(x * dpiX / 96, y * dpiY / 96);
                using var result = new AlgorithmResult
                {
                    InvocationId = Guid.NewGuid(), AlgorithmId = StandardAlgorithmIds.RoiStatistics,
                    AlgorithmVersion = new(1, 0, 0), Status = AlgorithmResultStatus.Succeeded,
                    Artifacts =
                    [
                        new AlgorithmGeometryArtifact("points", AlgorithmCoordinateSpace.Pixel,
                        [
                            new("point", AlgorithmGeometryKind.Point, [Pixel(12, 12)]),
                            new("line", AlgorithmGeometryKind.Line, [Pixel(16, 56), Pixel(60, 42)]),
                            new("box", AlgorithmGeometryKind.Rectangle, [Pixel(68, 22), Pixel(118, 58)]),
                            new("path", AlgorithmGeometryKind.Polyline, [Pixel(12, 88), Pixel(54, 80), Pixel(92, 115)])
                        ]),
                        new AlgorithmGeometryArtifact("mm", AlgorithmCoordinateSpace.Physical,
                            [new("ring", AlgorithmGeometryKind.Circle, [new(38.1, 25.4)], Radius: 6.35)]),
                        new AlgorithmOverlayArtifact("marks", AlgorithmOverlayLifetime.Transient,
                            [new("point", new(Label: "P1")), new("line", new()), new("box", new()), new("path", new()), new("ring", new(Fill: "#FFFF0000"))])
                    ]
                };
                var editor = host.View.EditorContext;
                using var session = AlgorithmOverlayRenderer.Apply(editor.ProcessingContext, editor.DrawEditorContext, result);
                var rendered = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                rendered.Render(host.View.ImageShow);
                var pixels = new byte[width * height * 4];
                rendered.CopyPixels(pixels, width * 4, 0);
                return pixels;
            }

            byte[] baseline = Render(96, 96);
            // The text starts to the right of the point. The physical circle is centred at (144, 96) DIP.
            Assert.Contains(Enumerable.Range(12, 18), y => Enumerable.Range(18, 16).Any(x => baseline[(y * width + x) * 4 + 2] > 0));
            Assert.Equal(255, baseline[(96 * width + 144) * 4 + 2]);
            Assert.Equal(baseline, Render(192, 144));
        });
    }

    [Fact]
    public void PixelCircleCoversTheSameSourcePixelsAlongBothAxesOfAnAnisotropicBitmap()
    {
        using TestImageView host = new();
        WpfTestHost.Invoke(() =>
        {
            const int width = 192, height = 144;
            var source = new WriteableBitmap(width, height, 192, 96, PixelFormats.Bgra32, null);
            host.View.SetImageSource(source, enableEditorImageServices: false, configureDefaultLayerController: false);
            var canvas = host.View.ImageShow;
            canvas.Measure(new Size(source.Width, source.Height));
            canvas.Arrange(new Rect(0, 0, source.Width, source.Height));
            host.View.Zoombox1.ZoomNone();
            using var result = new AlgorithmResult
            {
                InvocationId = Guid.NewGuid(), AlgorithmId = StandardAlgorithmIds.RoiStatistics,
                AlgorithmVersion = new(1, 0, 0), Status = AlgorithmResultStatus.Succeeded,
                Artifacts =
                [
                    new AlgorithmGeometryArtifact("pixels", AlgorithmCoordinateSpace.Pixel,
                        [new("circle", AlgorithmGeometryKind.Circle, [new(96, 72)], Radius: 24)]),
                    new AlgorithmOverlayArtifact("marker", AlgorithmOverlayLifetime.Transient, [new("circle", new(Fill: "#FFFF0000"))])
                ]
            };
            var editor = host.View.EditorContext;
            using var session = AlgorithmOverlayRenderer.Apply(editor.ProcessingContext, editor.DrawEditorContext, result);
            var rendered = new RenderTargetBitmap(width, height, source.DpiX, source.DpiY, PixelFormats.Pbgra32);
            rendered.Render(canvas);
            var pixels = new byte[width * height * 4];
            rendered.CopyPixels(pixels, width * 4, 0);
            byte Red(int x, int y) => pixels[(y * width + x) * 4 + 2];
            Assert.Equal(255, Red(96 + 20, 72));
            Assert.Equal(255, Red(96, 72 + 20));
            Assert.Equal(0, Red(96 + 28, 72));
            Assert.Equal(0, Red(96, 72 + 28));
        });
    }

    [Fact]
    public void ApplyChangedFailureRollsBackTheStoreMutation()
    {
        AlgorithmOverlayStore store = new();
        store.Changed += (_, _) => throw new InvalidOperationException("subscriber failed");

        Assert.Throws<InvalidOperationException>(() => store.Apply(Overlay("failed-apply", AlgorithmOverlayLifetime.Transient)));

        Assert.Empty(store.Snapshot());
    }

    [Fact]
    public void RemoveChangedFailureRestoresTheRemovedEntry()
    {
        AlgorithmOverlayStore store = new();
        AlgorithmOverlayArtifact artifact = Overlay("failed-remove", AlgorithmOverlayLifetime.Persistent);
        store.Apply(artifact);
        store.Changed += (_, _) => throw new InvalidOperationException("subscriber failed");

        Assert.Throws<InvalidOperationException>(() => store.Remove(artifact.Name));

        Assert.Same(artifact, Assert.Single(store.Snapshot()));
    }

    [Fact]
    public void SourceCommitRemovesTransientVisualAndMetadata()
    {
        using TestImageView host = new();
        WpfTestHost.Invoke(() =>
        {
            ImageProcessingContext context = host.View.EditorContext.ProcessingContext;
            long sourceRevision = context.ImageRevision;
            int baselineVisuals = context.ImageShow.Visuals.Count;
            using AlgorithmResult result = Result("transient", AlgorithmOverlayLifetime.Transient);
            IDisposable session = AlgorithmOverlayRenderer.Apply(context, host.View.EditorContext.DrawEditorContext, result);

            Visual visual = Assert.Single(OverlayVisuals(host));
            Assert.Equal(baselineVisuals + 1, context.ImageShow.Visuals.Count);
            AlgorithmOverlayArtifact artifact = Assert.Single(context.AlgorithmOverlays.Snapshot());

            Assert.False(context.TryRegisterAlgorithmOverlay(artifact, new DrawingVisual(), Guid.NewGuid(), sourceRevision, out _));
            Assert.Same(visual, Assert.Single(OverlayVisuals(host)));

            context.NotifySourcePixelsChanged();

            Assert.Equal(sourceRevision + 1, context.ImageRevision);
            Assert.False(context.TryRegisterAlgorithmOverlay(artifact, new DrawingVisual(), context.DocumentInstanceId, sourceRevision, out _));
            Assert.Equal(baselineVisuals, context.ImageShow.Visuals.Count);
            Assert.Empty(OverlayVisuals(host));
            Assert.Empty(context.AlgorithmOverlays.Snapshot());
            session.Dispose();
        });
    }

    [Fact]
    public void PersistentOverlaySurvivesWindowCloseAndCommitThenReplacementClearsIt()
    {
        using TestImageView host = new();
        WpfTestHost.Invoke(() =>
        {
            ImageProcessingContext context = host.View.EditorContext.ProcessingContext;
            Guid documentInstanceId = context.DocumentInstanceId;
            long sourceRevision = context.ImageRevision;
            int baselineVisuals = context.ImageShow.Visuals.Count;
            using AlgorithmResult result = Result("persistent", AlgorithmOverlayLifetime.Persistent);
            IDisposable windowSession = AlgorithmOverlayRenderer.Apply(context, host.View.EditorContext.DrawEditorContext, result);
            Visual visual = Assert.Single(OverlayVisuals(host));

            windowSession.Dispose();
            Assert.True(context.ImageShow.ContainsVisual(visual));
            Assert.Single(context.AlgorithmOverlays.Snapshot());

            context.NotifySourcePixelsChanged();
            Assert.Equal(documentInstanceId, context.DocumentInstanceId);
            Assert.Equal(sourceRevision + 1, context.ImageRevision);
            // Apply delayed cleanup at this revision. A persistent overlay must have been
            // rebased to survive it, while the next actual document replacement clears it.
            context.InvalidateForDocumentMutation(ImageDocumentMutationKind.ImageSourceReplaced, sourceRevision, context.ImageRevision);
            Assert.Same(visual, Assert.Single(OverlayVisuals(host)));

            host.View.SetImageSource(Bitmap(9), enableEditorImageServices: false, configureDefaultLayerController: false);
            Assert.Equal(baselineVisuals, context.ImageShow.Visuals.Count);
            Assert.Empty(OverlayVisuals(host));
            Assert.Empty(context.AlgorithmOverlays.Snapshot());
        });
    }

    [Fact]
    public void StaleSameNameSessionCannotRemoveReplacement()
    {
        using TestImageView host = new();
        WpfTestHost.Invoke(() =>
        {
            ImageProcessingContext context = host.View.EditorContext.ProcessingContext;
            using AlgorithmResult firstResult = Result("same-name", AlgorithmOverlayLifetime.Transient, 1);
            IDisposable firstSession = AlgorithmOverlayRenderer.Apply(context, host.View.EditorContext.DrawEditorContext, firstResult);
            Visual firstVisual = Assert.Single(OverlayVisuals(host));

            using AlgorithmResult secondResult = Result("same-name", AlgorithmOverlayLifetime.Transient, 2);
            IDisposable secondSession = AlgorithmOverlayRenderer.Apply(context, host.View.EditorContext.DrawEditorContext, secondResult);
            Visual secondVisual = Assert.Single(OverlayVisuals(host));
            Assert.NotSame(firstVisual, secondVisual);
            Assert.False(context.ImageShow.ContainsVisual(firstVisual));
            Assert.True(context.ImageShow.ContainsVisual(secondVisual));

            firstSession.Dispose();
            Assert.True(context.ImageShow.ContainsVisual(secondVisual));
            Assert.Single(context.AlgorithmOverlays.Snapshot());

            secondSession.Dispose();
            Assert.False(context.ImageShow.ContainsVisual(secondVisual));
            Assert.Empty(context.AlgorithmOverlays.Snapshot());
        });
    }

    [Fact]
    public void QueuedFacadeClearCannotDeleteSameNameReplacement()
    {
        using TestImageView host = new();
        AlgorithmOverlayArtifact sharedArtifact = new(
            "queued-same-name",
            AlgorithmOverlayLifetime.Transient,
            [new AlgorithmOverlayItem("point", new AlgorithmOverlayStyle())]);
        IDisposable? firstSession = null;
        IDisposable? replacementSession = null;
        Visual? replacementVisual = null;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                ImageProcessingContext context = host.View.EditorContext.ProcessingContext;
                using AlgorithmResult first = Result(sharedArtifact, 1);
                firstSession = AlgorithmOverlayRenderer.Apply(context, host.View.EditorContext.DrawEditorContext, first);

                // Clear on a worker so the manager's visual cleanup is queued to this dispatcher.
                // Register the replacement before returning control, forcing the old callback to
                // observe a same-name entry with a different artifact identity/token.
                Task.Run(() => context.AlgorithmOverlays.ClearTransient(Guid.NewGuid())).GetAwaiter().GetResult();
                using AlgorithmResult replacement = Result(sharedArtifact, 2);
                replacementSession = AlgorithmOverlayRenderer.Apply(context, host.View.EditorContext.DrawEditorContext, replacement);
                replacementVisual = Assert.Single(OverlayVisuals(host));
            });

            WpfTestHost.Invoke(() =>
            {
                ImageProcessingContext context = host.View.EditorContext.ProcessingContext;
                Assert.Same(replacementVisual, Assert.Single(OverlayVisuals(host)));
                Assert.Same(sharedArtifact, Assert.Single(context.AlgorithmOverlays.Snapshot()));
            });
        }
        finally
        {
            WpfTestHost.Invoke(() =>
            {
                firstSession?.Dispose();
                replacementSession?.Dispose();
            });
        }
    }

    [Fact]
    public async Task DelayedOldRevisionCleanupPreservesANewRevisionOverlay()
    {
        using TestImageView host = new();
        using ManualResetEventSlim revisionAdvanced = new();
        using ManualResetEventSlim releaseCleanup = new();
        IDisposable? oldSession = null;
        IDisposable? newSession = null;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                ImageProcessingContext context = host.View.EditorContext.ProcessingContext;
                using AlgorithmResult oldResult = Result("old-revision", AlgorithmOverlayLifetime.Transient, 1);
                oldSession = AlgorithmOverlayRenderer.Apply(context, host.View.EditorContext.DrawEditorContext, oldResult);
                host.View.Document.ReplaceCapability(new RetiringCapability(() =>
                {
                    revisionAdvanced.Set();
                    Assert.True(releaseCleanup.Wait(TimeSpan.FromSeconds(5)));
                }), out _);
            });

            Task mutation = Task.Run(host.View.NotifySourcePixelsChanged);
            Assert.True(revisionAdvanced.Wait(TimeSpan.FromSeconds(5)));
            var replacement = WpfTestHost.Invoke(() =>
            {
                ImageProcessingContext context = host.View.EditorContext.ProcessingContext;
                Visual[] existing = OverlayVisuals(host).ToArray();
                using AlgorithmResult newResult = Result("new-revision", AlgorithmOverlayLifetime.Transient, 2);
                newSession = AlgorithmOverlayRenderer.Apply(context, host.View.EditorContext.DrawEditorContext, newResult);
                return (Visual: Assert.Single(OverlayVisuals(host).Except(existing)), Revision: context.ImageRevision);
            });

            releaseCleanup.Set();
            await mutation.WaitAsync(TimeSpan.FromSeconds(5));

            WpfTestHost.Invoke(() =>
            {
                ImageProcessingContext context = host.View.EditorContext.ProcessingContext;
                Assert.Equal(replacement.Revision, context.ImageRevision);
                Assert.Same(replacement.Visual, Assert.Single(OverlayVisuals(host)));
                Assert.Equal("new-revision", Assert.Single(context.AlgorithmOverlays.Snapshot()).Name);
            });
        }
        finally
        {
            releaseCleanup.Set();
            WpfTestHost.Invoke(() =>
            {
                oldSession?.Dispose();
                newSession?.Dispose();
            });
        }
    }

    private sealed class RetiringCapability(Action release) : IImageContentCapability
    {
        public void Activate() { }
        public void Dispose() => release();
        public IEnumerable<IEditorTool> GetEditorTools() => [];
        public void OnEditorToolsActivated(EditorContext context) { }
        public void OnEditorToolsDeactivated(EditorContext context) { }
    }

    private static AlgorithmResult Result(
        string name,
        AlgorithmOverlayLifetime lifetime,
        double x = 1)
        => Result(new AlgorithmOverlayArtifact(
            name,
            lifetime,
            [new AlgorithmOverlayItem("point", new AlgorithmOverlayStyle())]), x);

    private static AlgorithmResult Result(AlgorithmOverlayArtifact overlay, double x)
    {
        const string geometryId = "point";
        return new AlgorithmResult
        {
            InvocationId = Guid.NewGuid(),
            AlgorithmId = StandardAlgorithmIds.RoiStatistics,
            AlgorithmVersion = new AlgorithmVersion(1, 0, 0),
            Status = AlgorithmResultStatus.Succeeded,
            Artifacts =
            [
                new AlgorithmGeometryArtifact(
                    "geometry",
                    AlgorithmCoordinateSpace.Pixel,
                    [new AlgorithmGeometry(geometryId, AlgorithmGeometryKind.Point, [new AlgorithmPoint(x, 1)])]),
                overlay,
            ],
        };
    }

    private static AlgorithmOverlayArtifact Overlay(string name, AlgorithmOverlayLifetime lifetime)
        => new(name, lifetime, Array.Empty<AlgorithmOverlayItem>());

    private static WriteableBitmap Bitmap(byte value = 1)
    {
        WriteableBitmap bitmap = new(2, 2, 96, 96, PixelFormats.Gray8, null);
        bitmap.WritePixels(new Int32Rect(0, 0, 2, 2), new[] { value, value, value, value }, 2, 0);
        return bitmap;
    }

    private static IEnumerable<Visual> OverlayVisuals(TestImageView host)
        => host.View.ImageShow.Visuals.Except(host.InitialVisuals);

    private sealed class TestImageView : IDisposable
    {
        public TestImageView()
        {
            (View, InitialVisuals) = WpfTestHost.Invoke(() =>
            {
                EnsureImageViewTestResources();
                ImageView view = new();
                view.SetImageSource(Bitmap(), enableEditorImageServices: false, configureDefaultLayerController: false);
                return (view, view.ImageShow.Visuals.ToArray());
            });
        }

        public ImageView View { get; }
        public IReadOnlyList<Visual> InitialVisuals { get; }

        public void Dispose() => WpfTestHost.Invoke(View.Dispose);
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
}
