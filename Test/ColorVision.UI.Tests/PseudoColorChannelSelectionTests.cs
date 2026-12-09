using ColorVision.Algorithms;
using ColorVision.Common.Utilities;
using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Layers;
using ColorVision.ImageEditor.Presentation.PseudoColor;
using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit.Abstractions;

namespace ColorVision.UI.Tests;

public sealed class PseudoColorChannelSelectionTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TurningPseudoColorOffUsesRawPremultipliedSourceInsteadOfItsCanonicalInput()
    {
        WriteOwnerIdentity();
        Fixture fixture = WpfTestHost.Invoke(() => new Fixture(defaultSourceEntry: true, pbgra32: true));
        AlgorithmImageBuffer? canonical = null;
        bool cacheBeforeOff = false;
        try
        {
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() => fixture.State.IsEnabled = true);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                Assert.True(fixture.State.IsEnabled);
                Assert.True(fixture.Context.HasActiveAlgorithmPreview);
                ImageAlgorithmPreviewSession session = Assert.IsType<ImageAlgorithmPreviewSession>(fixture.PseudoColorSession);
                canonical = Assert.IsType<AlgorithmImageBuffer>(typeof(ImageAlgorithmPreviewSession)
                    .GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session));
                Assert.Equal(AlgorithmImageFormat.Bgra32, canonical.Format);
                Assert.Equal(new byte[] { 90, 60, 30, 85, 180, 120, 60, 85, 45, 30, 15, 85, 27, 24, 21, 85 }, canonical.Data.ToArray());
                Assert.False(fixture.HasCachedSourceFrame);
            });
            await fixture.SelectLayerAsync("red");
            WpfTestHost.Invoke(() =>
            {
                cacheBeforeOff = fixture.HasCachedSourceFrame;
                Assert.False(cacheBeforeOff);
                fixture.State.IsEnabled = false;
            });
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                DisplaySnapshot final = fixture.Snapshot();
                output.WriteLine(JsonSerializer.Serialize(new { cacheBeforeOff, cacheAfterOff = fixture.HasCachedSourceFrame, canonicalRed = new[] { 30, 60, 15, 21 }, final }));
                fixture.AssertDocumentUnchanged();
                Assert.False(fixture.State.IsEnabled);
                Assert.False(fixture.Context.HasActiveAlgorithmPreview);
                Assert.Equal("red", final.SelectedLayer);
                Assert.Equal(PixelFormats.Gray8.ToString(), final.Format);
                Assert.Equal(new[] { 10, 20, 5, 7 }, final.Pixels);
                Assert.True(canonical!.IsDisposed);
                Assert.Empty(fixture.Provider.Runs);
            });
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public async Task ChangingTheSelectedChannelWhileEnabledRerendersPseudoColorAndKeepsItOnDisable()
    {
        WriteOwnerIdentity();
        Fixture fixture = WpfTestHost.Invoke(() => new Fixture());
        try
        {
            await fixture.WaitForOwnWorkAsync();
            await fixture.SelectLayerAsync("red");
            await fixture.EnablePseudoColorAsync();
            int previousRuns = fixture.Provider.Runs.Length;

            await fixture.SelectLayerAsync("green");
            var changedWhileEnabled = WpfTestHost.Invoke(fixture.Snapshot);
            ProviderRun[] runsAfterChange = fixture.Provider.Runs;
            WpfTestHost.Invoke(() => fixture.State.IsEnabled = false);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                output.WriteLine(JsonSerializer.Serialize(new { previousRuns, changedWhileEnabled, runsAfterChange, disabled = fixture.Snapshot() }));
                fixture.AssertDocumentUnchanged();
                // Observe quiescent state first: an absent rerender is a behavior failure, not a timeout waiting for it.
                Assert.True(runsAfterChange.Length > previousRuns);
                Assert.Equal(1, runsAfterChange[^1].Channel);
                Assert.Equal(PixelFormats.Bgr24.ToString(), changedWhileEnabled.Format);
                Assert.True(changedWhileEnabled.HasActivePreview);
                fixture.AssertSelectedDisplay("green");
            });
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Theory]
    [InlineData("algorithm")]
    [InlineData("display")]
    public async Task TurningPseudoColorOffPreservesASynchronousReplacementDuringCancel(string takeover)
    {
        WriteOwnerIdentity();
        Fixture fixture = WpfTestHost.Invoke(() => new Fixture());
        ImageAlgorithmPreviewSession? replacement = null;
        AlgorithmInvocationClaim? replacementClaim = null;
        WriteableBitmap? replacementDisplay = null;
        int callbacks = 0;
        Exception? callbackFailure = null;
        bool replacementWasPublished = false;
        try
        {
            await fixture.WaitForOwnWorkAsync();
            await fixture.EnablePseudoColorAsync();
            await fixture.SelectLayerAsync("red");
            WpfTestHost.Invoke(() => Assert.False(fixture.HasCachedSourceFrame));
            WpfTestHost.Invoke(() => fixture.SourceChanged = () =>
            {
                if (!ReferenceEquals(fixture.View.ImageShow.Source, fixture.Source) || callbacks != 0) return;
                callbacks++;
                try
                {
                    if (takeover == "algorithm")
                    {
                        replacement = ImageAlgorithmPreviewSession.StartForCatalogPreview(fixture.Context);
                        replacementClaim = fixture.CurrentClaim();
                    }
                    else
                    {
                        replacementDisplay = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray8, null);
                        replacementDisplay.WritePixels(new Int32Rect(0, 0, 2, 2), new byte[] { 201, 202, 203, 204 }, 2, 0);
                        replacementDisplay.Freeze();
                        fixture.Context.Presentation.Publish(replacementDisplay, replacementDisplay);
                        replacementWasPublished = ReferenceEquals(replacementDisplay, fixture.View.ImageShow.Source);
                    }
                }
                catch (Exception ex)
                {
                    callbackFailure = ex;
                    throw;
                }
            });

            WpfTestHost.Invoke(() => fixture.State.IsEnabled = false);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                output.WriteLine(JsonSerializer.Serialize(new { takeover, callbacks, replacementClaim, replacementWasPublished, callbackFailure = callbackFailure?.ToString(), final = fixture.Snapshot() }));
                Assert.Null(callbackFailure);
                Assert.Equal(1, callbacks);
                fixture.AssertDocumentUnchanged();
                Assert.Equal("red", fixture.View.SelectedLayer!.Id);
                if (replacement != null)
                {
                    Assert.True(replacement.OwnsHostPreview);
                    Assert.Equal(replacementClaim, fixture.CurrentClaim());
                    Assert.Same(fixture.Source, fixture.View.ImageShow.Source);
                }
                else
                {
                    Assert.Same(replacementDisplay, fixture.View.ImageShow.Source);
                    Assert.Same(replacementDisplay, fixture.Context.FunctionImage);
                }
            });
        }
        finally
        {
            WpfTestHost.Invoke(() => { fixture.SourceChanged = null; replacement?.Dispose(); });
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("accepted", false)]
    [InlineData("rejected", false)]
    [InlineData("direct", false)]
    [InlineData("accepted", true)]
    [InlineData("rejected", true)]
    public async Task ActiveStreamChannelSelectionUsesItsOwnerAndPreservesOrdinaryFallback(string route, bool manualPseudo)
    {
        WriteOwnerIdentity();
        Fixture fixture = WpfTestHost.Invoke(() => new Fixture(defaultSourceEntry: true));
        bool producerAllowsPublication = true, cachedAfterSelection = false;
        int predicateCalls = 0, predicateCallsDuringSelection = 0, presentations = 0, presentationsBeforeSelection = 0;
        long revision = 0;
        void OnPresented(Guid _, WriteableBitmap source) => presentations++;
        try
        {
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                Assert.False(fixture.State.IsEnabled);
                Assert.Equal("composite", fixture.View.SelectedLayer!.Id);
                fixture.Context.StreamPresentation.FramePresented += OnPresented;
                fixture.Context.StreamPresentation.Submit(fixture.Source, Guid.NewGuid(), () =>
                {
                    predicateCalls++;
                    return producerAllowsPublication;
                });
                if (manualPseudo)
                {
                    fixture.State.IsAutoSetRange = false;
                    fixture.State.ColormapTypes = ColorVision.Core.ColormapTypes.COLORMAP_HOT;
                    fixture.State.IsEnabled = true;
                    fixture.State.SliderValueStart = 64;
                    fixture.State.SliderValueEnd = 90;
                }
            });
            await WpfTestHost.Invoke(() => fixture.Context.StreamPresentation.Completion).WaitAsync(Watchdog);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(manualPseudo, fixture.State.IsEnabled);
                Assert.True(fixture.Context.StreamPresentation.IsActive);
                Assert.False(fixture.HasCachedSourceFrame);
                revision = fixture.Context.ImageRevision;
                presentationsBeforeSelection = presentations;
                if (!manualPseudo) Assert.Equal(1, presentationsBeforeSelection);
                producerAllowsPublication = route != "rejected";
                int callsBeforeSelection = predicateCalls;
                if (route == "direct") fixture.View.ExtractChannel(2);
                else fixture.View.ComboBoxLayers.SelectedItem = fixture.View.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>().Single(layer => layer.Id == "red");
                cachedAfterSelection = fixture.HasCachedSourceFrame;
                predicateCallsDuringSelection = predicateCalls - callsBeforeSelection;
            });
            await WpfTestHost.Invoke(() => fixture.Context.StreamPresentation.Completion).WaitAsync(Watchdog);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                DisplaySnapshot display = fixture.Snapshot();
                output.WriteLine(JsonSerializer.Serialize(new { route, manualPseudo, revision, cachedAfterSelection,
                    predicateCallsDuringSelection, presentationsBeforeSelection, presentations, display,
                    range = fixture.CaptureRange() }));
                fixture.AssertDocumentUnchanged(revision + (route == "accepted" ? 1 : 0));
                Assert.Equal(manualPseudo, fixture.State.IsEnabled);
                Assert.True(fixture.Context.StreamPresentation.IsActive);
                Assert.Equal(route == "direct" ? "composite" : "red", display.SelectedLayer);
                Assert.Equal(display.SelectedLayer, display.ComboLayer);
                bool pseudoRendered = manualPseudo && route == "accepted";
                Assert.Equal((pseudoRendered ? PixelFormats.Bgr24 : PixelFormats.Gray8).ToString(), display.Format);
                Assert.Equal(pseudoRendered ? new[] { 0, 0, 0, 0, 0, 0, 255, 255, 255, 255, 255, 255 }
                    : new[] { 31, 61, 91, 121 }, display.Pixels);
                Assert.True(Assert.IsAssignableFrom<BitmapSource>(fixture.View.ImageShow.Source).IsFrozen);
                Assert.Same(fixture.View.ImageShow.Source, fixture.Context.FunctionImage);
                Assert.Equal(presentationsBeforeSelection + (route == "accepted" ? 1 : 0), presentations);
                Assert.Equal(route == "direct" ? 0 : 1, predicateCallsDuringSelection);
                Assert.Equal(route != "accepted", cachedAfterSelection);
                if (manualPseudo)
                {
                    Assert.False(fixture.State.IsAutoSetRange);
                    Assert.Equal(64d, fixture.State.SliderValueStart);
                    Assert.Equal(90d, fixture.State.SliderValueEnd);
                    Assert.Equal(ColorVision.Core.ColormapTypes.COLORMAP_HOT, fixture.State.ColormapTypes);
                    Assert.True(fixture.Context.DisplayEffects.TryCapturePseudoColorRequest(out var frameRequest));
                    Assert.Equal(2, frameRequest.Channel);
                    Assert.Equal(64u, frameRequest.Min);
                    Assert.Equal(90u, frameRequest.Max);
                    Assert.False(frameRequest.HasValidAutoRange);
                }
                Assert.Empty(fixture.Provider.Runs);
            });
        }
        finally
        {
            WpfTestHost.Invoke(() => fixture.Context.StreamPresentation.FramePresented -= OnPresented);
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ActiveStreamDoesNotBypassACustomLayerController()
    {
        WriteOwnerIdentity();
        Fixture fixture = WpfTestHost.Invoke(() => new Fixture(defaultSourceEntry: true));
        WriteableBitmap? derived = null;
        int selections = 0;
        Guid document = Guid.Empty;
        try
        {
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                fixture.Context.StreamPresentation.Submit(fixture.Source, Guid.NewGuid());
                Assert.True(fixture.Context.StreamPresentation.IsActive);
                document = fixture.Context.DocumentInstanceId;
                derived = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray8, null);
                derived.WritePixels(new Int32Rect(0, 0, 2, 2), new byte[] { 201, 202, 203, 204 }, 2, 0);
                derived.Freeze();
                CallbackLayerController controller = new(layer =>
                {
                    Assert.Equal("derived", layer.Id);
                    selections++;
                    fixture.View.SetDisplayLayerSource(derived);
                });
                fixture.View.SetLayerController(controller);
                fixture.View.ComboBoxLayers.SelectedItem = controller.Layers[1];
            });
            await WpfTestHost.Invoke(() => fixture.Context.StreamPresentation.Completion).WaitAsync(Watchdog);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                output.WriteLine(JsonSerializer.Serialize(new { selections, display = fixture.Snapshot() }));
                Assert.Equal(1, selections);
                Assert.Same(derived, fixture.Context.ViewBitmapSource);
                Assert.Same(derived, fixture.View.ImageShow.Source);
                Assert.Null(fixture.Context.FunctionImage);
                Assert.Equal(document, fixture.Context.DocumentInstanceId);
                Assert.False(fixture.Context.StreamPresentation.IsActive);
                Assert.Equal("derived", fixture.View.SelectedLayer!.Id);
                Assert.Equal(new[] { 201, 202, 203, 204 }, fixture.Snapshot().Pixels);
            });
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public async Task Rgb48RedUsesCanonicalBgrChannelForStaticPseudoColorAndSourceChannelForFrames()
    {
        WriteOwnerIdentity();
        Fixture fixture = WpfTestHost.Invoke(() => new Fixture(rgb48: true));
        try
        {
            await fixture.WaitForOwnWorkAsync();
            await fixture.SelectLayerAsync("red");
            await fixture.EnablePseudoColorAsync();
            WpfTestHost.Invoke(() =>
            {
                Assert.True(fixture.Context.DisplayEffects.TryCapturePseudoColorRequest(out var frame));
                ProviderRun run = fixture.Provider.Runs[^1];
                output.WriteLine(JsonSerializer.Serialize(new { sourceIndex = fixture.View.GetSelectedLayerSourceChannelIndex(), frame, run, final = fixture.Snapshot() }));
                fixture.AssertDocumentUnchanged();
                Assert.Equal(0, fixture.View.GetSelectedLayerSourceChannelIndex());
                Assert.Equal(0, frame.Channel);
                Assert.Equal(AlgorithmImageFormat.Bgr48, run.InputFormat);
                Assert.Equal(2, run.Channel);
            });
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public async Task QueuedOwnedChannelSelectionCannotOverwriteADisplayChosenDuringAnOlderRun()
    {
        WriteOwnerIdentity();
        Fixture fixture = WpfTestHost.Invoke(() => new Fixture());
        ProviderRunGate? gate = null;
        WriteableBitmap? replacement = null;
        AlgorithmInvocationClaim? claimAtTakeover = null;
        long sequenceAtTakeover = 0;
        int runsAtTakeover = 0;
        try
        {
            await fixture.WaitForOwnWorkAsync();
            await fixture.EnablePseudoColorAsync();
            int previousRuns = fixture.Provider.Runs.Length;
            gate = fixture.Provider.BlockNextRun();
            WpfTestHost.Invoke(() => fixture.State.ColormapTypes = ColorVision.Core.ColormapTypes.COLORMAP_TURBO);
            await gate.Started.Task.WaitAsync(Watchdog);
            WpfTestHost.Invoke(() =>
            {
                fixture.View.ComboBoxLayers.SelectedItem = fixture.View.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>().Single(layer => layer.Id == "red");
                replacement = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray8, null);
                replacement.WritePixels(new Int32Rect(0, 0, 2, 2), new byte[] { 201, 202, 203, 204 }, 2, 0);
                replacement.Freeze();
                fixture.Context.Presentation.Publish(replacement, replacement);
                runsAtTakeover = fixture.Provider.Runs.Length;
                Assert.Equal(previousRuns + 1, runsAtTakeover);
                claimAtTakeover = fixture.CurrentClaim();
                sequenceAtTakeover = fixture.Context.AlgorithmClaimSequence;
            });
            gate.Release.TrySetResult(true);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                output.WriteLine(JsonSerializer.Serialize(new { runsAtTakeover, sequenceAtTakeover,
                    actualSequence = fixture.Context.AlgorithmClaimSequence, claimAtTakeover, final = fixture.Snapshot() }));
                Assert.Same(replacement, fixture.View.ImageShow.Source);
                Assert.Same(replacement, fixture.Context.FunctionImage);
                Assert.Equal(runsAtTakeover, fixture.Provider.Runs.Length);
                Assert.Equal(sequenceAtTakeover, fixture.Context.AlgorithmClaimSequence);
                Assert.Equal(claimAtTakeover, fixture.CurrentClaim());
                fixture.AssertDocumentUnchanged();
                Assert.True(fixture.State.IsEnabled);
                Assert.Equal("red", fixture.View.SelectedLayer!.Id);
            });
        }
        finally
        {
            gate?.Release.TrySetResult(true);
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ContinuousNativePseudoColorOffRestoresTheLatestSelectedRedProjection()
    {
        WriteOwnerIdentity();
        Fixture fixture = WpfTestHost.Invoke(() => new Fixture(defaultSourceEntry: true));
        Guid sourceId = Guid.NewGuid();
        TaskCompletionSource<WriteableBitmap> presented = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int presentations = 0;
        void OnPresented(Guid id, WriteableBitmap source)
        {
            if (id != sourceId) return;
            presentations++;
            presented.TrySetResult(source);
        }
        try
        {
            await fixture.WaitForOwnWorkAsync();
            await fixture.SelectLayerAsync("red");
            byte[] framePixels = [255, 20, 0, 0, 60, 255, 255, 100, 0, 0, 140, 255];
            long revision = WpfTestHost.Invoke(() =>
            {
                fixture.AssertSelectedDisplay("red");
                fixture.Context.StreamPresentation.FramePresented += OnPresented;
                long beforeSubmit = fixture.Context.ImageRevision;
                WriteableBitmap frame = new(2, 2, 96, 96, PixelFormats.Bgr24, null);
                frame.WritePixels(new Int32Rect(0, 0, 2, 2), framePixels, 6, 0);
                fixture.Context.StreamPresentation.Submit(frame, sourceId);
                return beforeSubmit;
            });
            Guid document = WpfTestHost.Invoke(() => fixture.Context.DocumentInstanceId);
            await presented.Task.WaitAsync(Watchdog);
            await WpfTestHost.Invoke(() => fixture.Context.StreamPresentation.Completion).WaitAsync(Watchdog);
            WpfTestHost.Invoke(() =>
            {
                presented = new(TaskCreationOptions.RunContinuationsAsynchronously);
                fixture.State.ColormapTypes = ColorVision.Core.ColormapTypes.COLORMAP_HOT;
                fixture.State.SliderValueStart = 0;
                fixture.State.SliderValueEnd = 255;
                fixture.State.IsEnabled = true;
            });
            await presented.Task.WaitAsync(Watchdog);
            await WpfTestHost.Invoke(() => fixture.Context.StreamPresentation.Completion).WaitAsync(Watchdog);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                DisplaySnapshot enabled = fixture.Snapshot();
                output.WriteLine(JsonSerializer.Serialize(new { phase = "native-stream-pseudo-on", presentations, enabled }));
                WriteNativeOwnerIdentity();
                Assert.True(fixture.State.IsEnabled);
                Assert.Equal("red", enabled.SelectedLayer);
                Assert.Equal(PixelFormats.Bgr24.ToString(), enabled.Format);
                // HOT endpoints are black and white; Red is literally 0,255,0,255 in the submitted BGR frame.
                Assert.Equal(new[] { 0, 0, 0, 255, 255, 255, 0, 0, 0, 255, 255, 255 }, enabled.Pixels);
                Assert.Empty(fixture.Provider.Runs);
                presented = new(TaskCreationOptions.RunContinuationsAsynchronously);
                fixture.State.IsEnabled = false;
            });
            WriteableBitmap accepted = await presented.Task.WaitAsync(Watchdog);
            await WpfTestHost.Invoke(() => fixture.Context.StreamPresentation.Completion).WaitAsync(Watchdog);
            await fixture.WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                BitmapSource source = Assert.IsAssignableFrom<BitmapSource>(fixture.Context.ViewBitmapSource);
                byte[] actualSource = new byte[12];
                source.CopyPixels(actualSource, 6, 0);
                DisplaySnapshot disabled = fixture.Snapshot();
                output.WriteLine(JsonSerializer.Serialize(new { phase = "native-stream-pseudo-off", presentations,
                    revision, actualRevision = fixture.Context.ImageRevision, actualSource, source.IsFrozen, disabled }));
                Assert.Equal(3, presentations);
                Assert.Equal(document, fixture.Context.DocumentInstanceId);
                Assert.Equal(revision + 3, fixture.Context.ImageRevision);
                Assert.Same(accepted, source);
                Assert.Equal(PixelFormats.Bgr24, source.Format);
                Assert.Equal(framePixels, actualSource);
                Assert.True(source.IsFrozen);
                Assert.False(fixture.State.IsEnabled);
                Assert.Equal("red", disabled.SelectedLayer);
                Assert.Equal("red", disabled.ComboLayer);
                Assert.Equal(PixelFormats.Gray8.ToString(), disabled.Format);
                Assert.Equal(new[] { 0, 255, 0, 255 }, disabled.Pixels);
                Assert.Same(fixture.View.ImageShow.Source, fixture.Context.FunctionImage);
            });
        }
        finally
        {
            WpfTestHost.Invoke(() => fixture.Context.StreamPresentation.FramePresented -= OnPresented);
            await fixture.DisposeAsync();
        }
    }

    private void WriteOwnerIdentity()
    {
        string path = typeof(ImageView).Assembly.Location;
        output.WriteLine($"ImageEditor: {path}; SHA256={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}");
    }

    private void WriteNativeOwnerIdentity()
    {
        string core = typeof(ColorVision.Core.OpenCVMediaHelper).Assembly.Location;
        output.WriteLine($"Core: {core}; SHA256={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(core)))}");
        using System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess();
        foreach (System.Diagnostics.ProcessModule module in process.Modules)
        {
            if (!module.ModuleName.Equals("opencv_helper.dll", StringComparison.OrdinalIgnoreCase)
                && !module.ModuleName.Equals("OpenCvSharpExtern.dll", StringComparison.OrdinalIgnoreCase)) continue;
            output.WriteLine($"Native module: {module.FileName}; SHA256={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(module.FileName)))}");
        }
    }

    private sealed record DisplaySnapshot(string? SelectedLayer, string? ComboLayer, string Format, int[] Pixels,
        long Revision, bool SourceIsOriginal, bool HasActivePreview, int Publications, ProviderRun[] Runs);

    private sealed record RangeSnapshot(bool AutomaticRange, uint DataMinimum, uint DataMaximum,
        double SliderMinimum, double SliderMaximum, double ValueStart, double ValueEnd, DisplaySnapshot Display);

    private sealed class Fixture
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly IDictionary Executors = (IDictionary)typeof(TaskConflator).GetField("_executors", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        private readonly string _renderKey;
        private readonly object _pseudoColorController;
        private readonly object _channels;
        private readonly object _channelSync;
        private readonly object _frameStore;
        private readonly object _frameStoreSync;
        private readonly DependencyPropertyDescriptor _sourceProperty;
        private readonly byte[] _sourcePixels;
        private readonly long _revision;
        private readonly Guid _document;
        private int _publications;

        public Fixture(bool rgb48 = false, bool defaultSourceEntry = false, bool pbgra32 = false, bool rgb24 = false)
        {
            ResourceDictionary resources = Application.Current.Resources;
            resources["TextBox.Small"] = new Style(typeof(TextBox));
            resources["ComboBox.Small"] = new Style(typeof(ComboBox));
            resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
            resources["ToolBarImage"] = new Style(typeof(Image));
            resources["BaseStyle"] = new Style(typeof(Control));
            resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
            resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
            Provider = new ControlledPseudoProvider();
            PseudoColorParameters defaults = new();
            AlgorithmCatalog catalog = new();
            catalog.Register(new AlgorithmDescriptor(StandardAlgorithmIds.PseudoColor, new AlgorithmVersion(1, 0, 0),
                "Controlled pseudo color", "test", "Real display and layer ownership", typeof(PseudoColorParameters),
                new AlgorithmParameterSchema(defaults.SchemaVersion, Array.Empty<AlgorithmParameterField>(), AlgorithmJson.ToElement(defaults)),
                new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Bgr24, AlgorithmImageFormat.Bgr48 },
                AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
                OutputFormats: new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Bgr24 }));
            View = defaultSourceEntry ? new ImageView() : new ImageView(new AlgorithmRuntime(catalog, [Provider], new ImmediateScheduler()));
            Context = View.EditorContext.ProcessingContext;
            Source = new WriteableBitmap(2, 2, 96, 96, rgb48 ? PixelFormats.Rgb48 : pbgra32 ? PixelFormats.Pbgra32
                : rgb24 ? PixelFormats.Rgb24 : PixelFormats.Bgr24, null);
            _sourcePixels = rgb48 ? Rgb48Pixels() : pbgra32
                ? [30, 20, 10, 85, 60, 40, 20, 85, 15, 10, 5, 85, 9, 8, 7, 85]
                : [11, 21, 31, 41, 51, 61, 71, 81, 91, 101, 111, 121];
            Source.WritePixels(new Int32Rect(0, 0, 2, 2), _sourcePixels, rgb48 ? 12 : pbgra32 ? 8 : 6, 0);
            // Immutable frames keep nested Source publication clear of mutable Freezable inheritance bookkeeping.
            if (!pbgra32) Source.Freeze();
            if (defaultSourceEntry) Context.SetImageSource(Source);
            else View.SetImageSource(Source, enableEditorImageServices: false, configureDefaultLayerController: true);
            _revision = Context.ImageRevision;
            _document = Context.DocumentInstanceId;
            _pseudoColorController = typeof(ColorVision.ImageEditor.Presentation.ImageDisplayEffects).GetField("_pseudoColorController", Instance)!.GetValue(Context.DisplayEffects)!;
            _renderKey = (string)_pseudoColorController.GetType().GetField("_renderTaskKey", Instance)!.GetValue(_pseudoColorController)!;
            _channels = typeof(ImageView).GetField("_channels", Instance)!.GetValue(View)!;
            _channelSync = _channels.GetType().GetField("_selectionSync", Instance)!.GetValue(_channels)!;
            _frameStore = View.Document.GetType().GetField("_frames", Instance)!.GetValue(View.Document)!;
            _frameStoreSync = _frameStore.GetType().GetField("_sync", Instance)!.GetValue(_frameStore)!;
            _sourceProperty = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(DrawCanvas))!;
            _sourceProperty.AddValueChanged(View.ImageShow, OnSourceChanged);
            View.AlgorithmPreviewPublicationHook = _ => _publications++;
            State.IsAutoSetRange = false;
        }

        public ImageView View { get; }
        public ImageProcessingContext Context { get; }
        public WriteableBitmap Source { get; }
        public ControlledPseudoProvider Provider { get; }
        public PseudoColorState State => Context.DisplayEffects.PseudoColor;
        public Action? SourceChanged { get; set; }
        public ImageAlgorithmPreviewSession? PseudoColorSession
            => (ImageAlgorithmPreviewSession?)_pseudoColorController.GetType().GetField("_previewSession", Instance)!.GetValue(_pseudoColorController);
        public bool HasCachedSourceFrame
        {
            get { lock (_frameStoreSync) return _frameStore.GetType().GetField("_current", Instance)!.GetValue(_frameStore) != null; }
        }

        private void OnSourceChanged(object? sender, EventArgs e) => SourceChanged?.Invoke();

        public async Task SelectLayerAsync(string id)
        {
            WpfTestHost.Invoke(() => View.ComboBoxLayers.SelectedItem = View.ComboBoxLayers.Items.Cast<ImageLayerDescriptor>().Single(layer => layer.Id == id));
            await WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() => Assert.Equal(id, View.SelectedLayer!.Id));
        }

        public async Task EnablePseudoColorAsync()
        {
            WpfTestHost.Invoke(() => State.IsEnabled = true);
            await Provider.Started.Task.WaitAsync(Watchdog);
            Provider.Release.TrySetResult(true);
            await Provider.ResultDisposed.Task.WaitAsync(Watchdog);
            await WaitForOwnWorkAsync();
            WpfTestHost.Invoke(() =>
            {
                Assert.True(State.IsEnabled);
                Assert.True(_publications > 0);
                Assert.True(Context.HasActiveAlgorithmPreview);
                Assert.Equal(PixelFormats.Bgr24, Assert.IsAssignableFrom<BitmapSource>(View.ImageShow.Source).Format);
                Assert.NotSame(Source, View.ImageShow.Source);
                Assert.Equal(ControlledPseudoProvider.OutputPixels, ReadPixels(Assert.IsAssignableFrom<BitmapSource>(View.ImageShow.Source)));
            });
        }

        public Task WaitForOwnWorkAsync() => Task.Run(() =>
        {
            // Read only this repository's own executor/selection state under its locks.
            // The watchdog bounds a stuck test; no fixed delay or latency acceptance is used.
            Assert.True(SpinWait.SpinUntil(() => RenderIdle() && ChannelIdle(), Watchdog), "Watchdog: own display work did not become idle.");
        });

        private bool RenderIdle()
        {
            object? executor = Executors[_renderKey];
            if (executor == null) return true;
            object sync = executor.GetType().GetField("_lock", Instance)!.GetValue(executor)!;
            lock (sync) return !(bool)executor.GetType().GetField("_isRunning", Instance)!.GetValue(executor)!;
        }

        private bool ChannelIdle()
        {
            lock (_channelSync) return _channels.GetType().GetField("_selection", Instance)!.GetValue(_channels) == null;
        }

        public AlgorithmInvocationClaim? CurrentClaim()
            => Context.AlgorithmRuntime.InvocationCoordinator.TryGetCurrent(new AlgorithmInvocationScope(Context.DocumentInstanceId, Context.ImageRevision), out AlgorithmInvocationClaim claim) ? claim : null;

        public DisplaySnapshot Snapshot()
        {
            BitmapSource display = Assert.IsAssignableFrom<BitmapSource>(View.ImageShow.Source);
            return new(View.SelectedLayer?.Id, (View.ComboBoxLayers.SelectedItem as ImageLayerDescriptor)?.Id,
                display.Format.ToString(), ReadPixels(display).Select(value => (int)value).ToArray(), Context.ImageRevision,
                ReferenceEquals(Source, Context.ViewBitmapSource), Context.HasActiveAlgorithmPreview, _publications, Provider.Runs);
        }

        public RangeSnapshot CaptureRange()
            => new(State.IsAutoSetRange, State.DataMin, State.DataMax, State.SliderMinimum, State.SliderMaximum,
                State.SliderValueStart, State.SliderValueEnd, Snapshot());

        public void AssertDocumentUnchanged(long? expectedRevision = null)
        {
            Assert.Same(Source, Context.ViewBitmapSource);
            Assert.Equal(expectedRevision ?? _revision, Context.ImageRevision);
            Assert.Equal(_document, Context.DocumentInstanceId);
            Assert.Equal(_sourcePixels, ReadPixels(Source));
        }

        public void AssertSelectedDisplay(string id)
        {
            Assert.Equal(id, View.SelectedLayer!.Id);
            Assert.Equal(id, Assert.IsType<ImageLayerDescriptor>(View.ComboBoxLayers.SelectedItem).Id);
            if (id == "composite") Assert.Same(Source, View.ImageShow.Source);
            else
            {
                BitmapSource display = Assert.IsAssignableFrom<BitmapSource>(View.ImageShow.Source);
                if (Source.Format == PixelFormats.Rgb48)
                {
                    Assert.Equal(PixelFormats.Gray16, display.Format);
                    Assert.Equal(id == "red" ? new byte[] { 232, 3, 76, 4, 176, 4, 20, 5 } : new byte[] { 208, 7, 52, 8, 152, 8, 252, 8 }, ReadPixels(display));
                }
                else
                {
                    Assert.Equal(PixelFormats.Gray8, display.Format);
                    Assert.Equal(id == "red" ? new byte[] { 31, 61, 91, 121 } : new byte[] { 21, 51, 81, 111 }, ReadPixels(display));
                }
            }
        }

        public async Task DisposeAsync()
        {
            Provider.Release.TrySetResult(true);
            WpfTestHost.Invoke(() =>
            {
                SourceChanged = null;
                View.AlgorithmPreviewPublicationHook = null;
                _sourceProperty.RemoveValueChanged(View.ImageShow, OnSourceChanged);
                View.Dispose();
            });
            await WaitForOwnWorkAsync();
        }

        private static byte[] ReadPixels(BitmapSource bitmap)
        {
            int stride = (bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 7) / 8;
            byte[] pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            return pixels;
        }

        private static byte[] Rgb48Pixels()
        {
            ushort[] values = [1000, 2000, 3000, 1100, 2100, 3100, 1200, 2200, 3200, 1300, 2300, 3300];
            byte[] bytes = new byte[values.Length * 2];
            for (int i = 0; i < values.Length; i++)
            {
                bytes[i * 2] = (byte)values[i];
                bytes[i * 2 + 1] = (byte)(values[i] >> 8);
            }
            return bytes;
        }
    }

    private sealed class CallbackLayerController(Action<ImageLayerDescriptor> select) : IImageLayerController
    {
        public IReadOnlyList<ImageLayerDescriptor> Layers { get; } =
        [
            new() { Id = "base", DisplayName = "Base", Kind = ImageLayerKind.Composite },
            new() { Id = "derived", DisplayName = "Derived", Kind = ImageLayerKind.Derived, SourceChannelIndex = 2 },
        ];
        public ImageLayerDescriptor? DefaultLayer => Layers[0];
        public void SelectLayer(ImageLayerDescriptor layer) => select(layer);
    }

    private sealed class ImmediateScheduler : IAlgorithmExecutionScheduler
    {
        public ValueTask<AlgorithmResult> ScheduleAsync(AlgorithmProviderMetadata metadata,
            Func<CancellationToken, ValueTask<AlgorithmResult>> operation, CancellationToken cancellationToken)
            => operation(cancellationToken);
    }

    private sealed record ProviderRun(Guid InvocationId, int Channel, AlgorithmImageFormat InputFormat,
        uint Minimum, uint Maximum, bool AutoRange, bool UseNominalRange, uint DataMinimum, uint DataMaximum);

    private sealed class ProviderRunGate
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ControlledPseudoProvider : IImageAlgorithmProvider, IAlgorithmDescriptorSupport
    {
        public static readonly byte[] OutputPixels = [150, 70, 220, 151, 71, 221, 152, 72, 222, 153, 73, 223];
        private readonly List<ProviderRun> _runs = [];
        private ProviderRunGate? _nextRunGate;
        public ProviderRun[] Runs { get { lock (_runs) return _runs.ToArray(); } }
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ResultDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderRunGate BlockNextRun()
        {
            ProviderRunGate gate = new();
            Assert.Null(Interlocked.CompareExchange(ref _nextRunGate, gate, null));
            return gate;
        }
        public AlgorithmProviderMetadata Metadata { get; } = new("test.pseudo-color-channel", "Controlled pseudo color",
            AlgorithmProviderKind.Cpu, AlgorithmExecutionPlane.Local, 1,
            AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
            new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Bgr24, AlgorithmImageFormat.Bgr48 });

        public bool CanExecuteDescriptor(AlgorithmDescriptor descriptor, out string? reason)
        {
            reason = descriptor.Id == StandardAlgorithmIds.PseudoColor ? null : "wrong algorithm";
            return reason == null;
        }

        public bool CanExecute(AlgorithmDescriptor descriptor, IReadOnlyList<AlgorithmInput> inputs, out string? reason)
            => CanExecuteDescriptor(descriptor, out reason);

        public async ValueTask<AlgorithmResult> ExecuteAsync(AlgorithmExecutionContext context, CancellationToken cancellationToken)
        {
            PseudoColorParameters parameters = Assert.IsType<PseudoColorParameters>(context.Parameters);
            lock (_runs) _runs.Add(new(context.Invocation.InvocationId, parameters.Channel, context.Inputs[0].Image.Format,
                parameters.Minimum, parameters.Maximum, parameters.AutoRange, parameters.UseNominalRange, parameters.DataMinimum, parameters.DataMaximum));
            ProviderRunGate? gate = Interlocked.Exchange(ref _nextRunGate, null);
            Started.TrySetResult(true);
            if (gate != null)
            {
                gate.Started.TrySetResult(true);
                await gate.Release.Task.ConfigureAwait(false);
            }
            await Release.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new AlgorithmResult
            {
                InvocationId = context.Invocation.InvocationId,
                AlgorithmId = context.Descriptor.Id,
                AlgorithmVersion = context.Descriptor.Version,
                Status = AlgorithmResultStatus.Succeeded,
                Artifacts = [new AlgorithmImageArtifact("image", "primary", new AlgorithmImageBuffer(2, 2, 6, AlgorithmImageFormat.Bgr24, OutputPixels.ToArray())), new DisposalSignal(ResultDisposed)],
            };
        }
    }

    private sealed record DisposalSignal(TaskCompletionSource<bool> Signal) : AlgorithmArtifact("test-result-disposal"), IDisposable
    {
        public void Dispose() => Signal.TrySetResult(true);
    }
}
