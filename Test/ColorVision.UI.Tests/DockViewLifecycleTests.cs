using AvalonDock.Layout;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Controls;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Video;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Engine.Templates.Jsons.FindCross;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.Ghost2;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.Solution.Workspace;
using ColorVision.Themes;
using ColorVision.UI.Views;
using FlowEngineLib.Algorithm;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class DockViewLifecycleTests
{

    [Fact]
    public void AlgorithmCardFallsBackFromFindCrossWithoutUnregisteringServiceAlgorithms()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var device = new DeviceAlgorithm(Resource("algorithm"));
            device.DisplayConfig.LastSelectTemplate = "FindCross";
            var card = Assert.IsType<DisplayAlgorithm>(device.GetDisplayControl());
            var selector = Assert.IsType<ComboBox>(card.FindName("CB_Algorithms"));
            var registered = DisplayAlgorithmManager.GetInstance().AlgorithmMetas.Select(meta => meta.Type);
            var visible = selector.Items.Cast<DisplayAlgorithmMeta>().Select(meta => meta.Type);

            Assert.Equal(0, selector.SelectedIndex);
            Assert.Equal(Assert.IsType<DisplayAlgorithmMeta>(selector.SelectedItem).Name, device.DisplayConfig.LastSelectTemplate);
            Assert.Equal(
                new[] { typeof(AlgorithmFOV2), typeof(AlgorithmMTF2), typeof(AlgorithmGhost2), typeof(AlgorithmKB), typeof(AlgorithmFindCross) }.OrderBy(type => type.Name),
                registered.Except(visible).OrderBy(type => type.Name));
        });
    }

    [Fact]
    public void QueuedCameraFlowPreviewIsDiscardedAfterItsDatabaseRetires() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        using var camera = new DeviceCamera(Resource("fixed-preview-database"));
        DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
        var view = camera.View;
        MySqlConnectedEndpoint? active = null;
        MySqlConnectedEndpoint first = new(endpoint => ReferenceEquals(active, endpoint), () => throw new InvalidOperationException());
        MySqlConnectedEndpoint second = new(endpoint => ReferenceEquals(active, endpoint), () => throw new InvalidOperationException());
        active = first;
        camera.ResultDatabaseEndpoint = first;
        using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 2, Height = 1, SourceBpp = 8, Channels = 1 }, 2, 0);
        camera.PublishLocalPreview(frame, new MeasureResultImgModel { Id = 51, Result = "stale" }, forceDisplay: true, databaseEndpoint: first);
        active = second;
        camera.ResultDatabaseEndpoint = second;
        Pump();
        Assert.Empty(view.ViewResults);
        Assert.Null(view.ImageView.ViewBitmapSource);

        camera.PublishLocalPreview(frame, new MeasureResultImgModel { Id = 51, Result = "current" }, forceDisplay: true, databaseEndpoint: second);
        Pump();
        Assert.Equal("current", Assert.Single(view.ViewResults).ResultMsg);
        Assert.Equal(2, Assert.IsType<WriteableBitmap>(view.ImageView.ViewBitmapSource).PixelWidth);
    });

    [Theory]
    [InlineData(8, 1, CVImageFlipMode.None)]
    [InlineData(16, 3, CVImageFlipMode.XY)]
    public void AutofocusProgressKeepsPixelsAfterTheNativeCallbackBufferIsFreed(int bits, int channels, CVImageFlipMode flip)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("focus-preview"));
            DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
            var view = camera.View.ImageView;
            camera.DisplayConfig.FlipMode = flip;

            const int width = 5, height = 3;
            int sampleBytes = bits / 8, pixelBytes = channels * sampleBytes, rowBytes = width * pixelBytes;
            byte[] raw = Enumerable.Range(1, rowBytes * height).Select(index => (byte)index).ToArray();
            byte[] expected = new byte[raw.Length];
            bool reverseRows = flip is CVImageFlipMode.X or CVImageFlipMode.XY;
            bool reverseColumns = flip is CVImageFlipMode.Y or CVImageFlipMode.XY;
            bool swapRedBlue = bits == 16 && channels == 3;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int sourceY = reverseRows ? height - 1 - y : y;
                    int sourceX = reverseColumns ? width - 1 - x : x;
                    int sourcePixel = sourceY * rowBytes + sourceX * pixelBytes;
                    int destinationPixel = y * rowBytes + x * pixelBytes;
                    for (int channel = 0; channel < channels; channel++)
                    {
                        int sourceChannel = swapRedBlue ? 2 - channel : channel;
                        raw.AsSpan(sourcePixel + sourceChannel * sampleBytes, sampleBytes)
                            .CopyTo(expected.AsSpan(destinationPixel + channel * sampleBytes, sampleBytes));
                    }
                }

            bool previousCache = LocalCameraRawBufferPool.IsCacheEnabled;
            LocalCameraRawBufferPool.IsCacheEnabled = true;
            try
            {
                // An intermediate pooled RAW frame would evict this slot and return a full-frame allocation.
                var pool = camera.LocalCameraSession.RawBufferPool;
                pool.Return(pool.Rent(1), 1);
                IntPtr borrowed = Marshal.AllocHGlobal(raw.Length);
                try
                {
                    Marshal.Copy(raw, 0, borrowed, raw.Length);
                    camera.PublishLocalFocusPreview(new(borrowed, width, height, bits, channels), exposure: 10f, gain: 3f);
                    Assert.Null(view.ViewBitmapSource);
                    byte[] unchanged = new byte[raw.Length];
                    Marshal.Copy(borrowed, unchanged, 0, unchanged.Length);
                    Assert.Equal(raw, unchanged);
                    Marshal.Copy(new byte[raw.Length], 0, borrowed, raw.Length);
                }
                finally { Marshal.FreeHGlobal(borrowed); }

                Pump();
                var displayed = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                Assert.False(displayed.IsFrozen);
                Assert.Equal((width, height), (displayed.PixelWidth, displayed.PixelHeight));
                Assert.Equal((bits, channels) switch
                {
                    (8, 1) => PixelFormats.Gray8, (8, 3) => PixelFormats.Bgr24,
                    (16, 1) => PixelFormats.Gray16, _ => PixelFormats.Rgb48
                }, displayed.Format);
                byte[] displayedPixels = new byte[raw.Length];
                displayed.CopyPixels(displayedPixels, rowBytes, 0);
                Assert.Equal(expected, displayedPixels);
                Assert.Equal(1, pool.IdleBytes);
                Assert.Equal(3f, view.Document.ParameterRecord!.Gain);
                Assert.Equal(Enumerable.Repeat(10f, channels), view.Document.ParameterRecord.Exposure);
            }
            finally { LocalCameraRawBufferPool.IsCacheEnabled = previousCache; }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateCameraResultsKeepTheRunningVideoAndRemainInHistory(bool persistedOnly)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("video-with-delayed-result"));
            using var pipeline = new CameraRealtimeFramePipeline();
            DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
            var view = camera.View;
            ViewCameraConfig.Instance.AutoRefreshView = true;
            var results = Assert.IsType<ListView>(view.FindName("listView1"));
            view.ShowResult(new MeasureResultImgModel { Id = 10 });
            Assert.Equal(10, Assert.IsType<ViewResultImage>(results.SelectedItem).Id);
            using var captured = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 2, Height = 1, SourceBpp = 8, Channels = 1 }, 2, 0);

            pipeline.Start(view.ImageView, showOverlayRoi: false, showOverlayMetrics: false);
            camera.DisplayConfig.IsLocalVideoOpen = true;
            view.ImageView.SetImageSource(new WriteableBitmap(4, 1, 96, 96, PixelFormats.Gray8, null));
            var live = Assert.IsAssignableFrom<BitmapSource>(view.ImageView.ViewBitmapSource);
            Assert.Equal(4, live.PixelWidth);

            var result = new MeasureResultImgModel { Id = 11 };
            if (persistedOnly) view.ShowResult(result);
            else
            {
                camera.PublishLocalPreview(captured, result, forceDisplay: true);
                Pump();
            }
            Assert.Same(live, view.ImageView.ViewBitmapSource);
            Assert.Equal(10, Assert.IsType<ViewResultImage>(results.SelectedItem).Id);
            Assert.Equal(new[] { 10, 11 }, view.ViewResults.Select(item => item.Id).Order());

            camera.DisplayConfig.IsLocalVideoOpen = false;
            pipeline.Stop(resetRealtime: true);
            results.SelectedItem = view.ViewResults.Single(item => item.Id == 11);
            if (!persistedOnly) Assert.Equal(2, Assert.IsAssignableFrom<BitmapSource>(view.ImageView.ViewBitmapSource).PixelWidth);
        });
    }

    [Fact]
    public void AbsoluteMotorPositionsAreExplicitPerCameraAndDoNotReplaceRelativeMoves()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            string path = Assert.IsType<ConfigHandler>(ConfigService.Instance).ConfigFilePath;
            using var camera = new DeviceCamera(Resource("motor-positions"));
            camera.Config.MotorConfig.IsUseMotor = true;
            var display = Assert.IsType<DisplayCamera>(camera.GetDisplayControl());
            var capture = Assert.IsType<CameraCaptureControl>(display.FindName("Capture"));
            var box = capture.AbsolutePositionBox;
            void Save(string value)
            {
                box.Text = value;
                capture.SavePositionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            try
            {
                camera.CameraBackend.SetLocalStatus(DeviceStatusType.Opened);
                Pump();
                Assert.Equal(Visibility.Collapsed, capture.AbsolutePositionPanel.Visibility);
                capture.TextPos.Text = "-100";
                capture.CheckBoxIsAbs.IsChecked = true;
                Assert.Equal(Visibility.Visible, capture.AbsolutePositionPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, capture.TextPos.Visibility);
                Assert.True(box.IsEditable);
                box.ApplyTemplate();
                var editor = Assert.IsAssignableFrom<TextBox>(box.Template.FindName("PART_EditableTextBox", box));
                editor.Text = "250000";
                Assert.True(capture.SavePositionButton.IsEnabled);
                Assert.Empty(box.Items);
                Save("invalid");
                Save("2147483648");
                Assert.Empty(box.Items);
                Assert.False(capture.SavePositionButton.IsEnabled);
                Save("250000");
                Assert.False(capture.SavePositionButton.IsEnabled);
                editor.Text = "25";
                Assert.Equal("25", box.Text);
                Assert.True(capture.SavePositionButton.IsEnabled);
                box.SelectedItem = 250000;
                Assert.Equal("250000", editor.Text);
                Save("0");
                Save("0250000");
                Assert.Equal(new[] { 0, 250000 }, camera.DisplayConfig.SavedMotorPositions);
                box.SelectedItem = 0;
                Assert.Equal("0", box.Text);
                box.SelectedItem = 250000;
                Assert.Equal("250000", box.Text);

                var row = (DockPanel)box.ItemTemplate.LoadContent();
                row.DataContext = box.SelectedItem;
                var remove = Assert.Single(row.Children.OfType<Button>());
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("250000", box.Text);
                Assert.True(capture.SavePositionButton.IsEnabled);
                Assert.Equal(0, Assert.Single(camera.DisplayConfig.SavedMotorPositions));
                capture.CheckBoxIsAbs.IsChecked = false;
                Assert.Equal("-100", capture.TextPos.Text);
                Assert.Equal(Visibility.Visible, capture.TextPos.Visibility);

                var reloaded = new ConfigHandler { ConfigFilePath = path };
                reloaded.LoadConfigs();
                var manager = reloaded.GetRequiredService<DisplayConfigManager>();
                Assert.Equal(0, Assert.Single(manager.GetDisplayConfig<DisplayCameraConfig>(camera.Config.Code).SavedMotorPositions));
                Assert.Empty(manager.GetDisplayConfig<DisplayCameraConfig>("other-camera").SavedMotorPositions);
            }
            finally { File.Delete(path); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OldMotorPositionNamesImportAsDistinctNumbersAndDeletedEntriesStayDeleted(bool namesFirst)
    {
        const string names = """ "MotorPositionTemplates":[{"Name":"Grid","Position":4000},{"Name":"White","Position":317},{"Name":"Other","Position":317},{"Name":"Missing"}] """;
        const string values = """ "SavedMotorPositions":[4000,-461] """;
        var json = "{" + (namesFirst ? names + "," + values : values + "," + names) + "}";
        var config = Newtonsoft.Json.JsonConvert.DeserializeObject<DisplayCameraConfig>(json)!;
        Assert.Equal(new[] { 4000, -461, 317 }, config.SavedMotorPositions);
        config.SavedMotorPositions.Remove(317);
        var saved = Newtonsoft.Json.Linq.JObject.FromObject(config);
        Assert.Null(saved["MotorPositionTemplates"]);
        Assert.Equal(new[] { 4000, -461 }, saved.ToObject<DisplayCameraConfig>()!.SavedMotorPositions);
    }

    [Fact]
    public async Task ClosedCameraViewCanBeCollectedWhileDeviceStaysAlive()
    {
        using var sample = new RawFile();
        Scope? scope = null;
        DeviceCamera? device = null;
        try
        {
            WpfTestHost.Invoke(() => { scope = new Scope(); device = new DeviceCamera(Resource("camera")); device.GetDisplayControl(); });
            Task loading = WpfTestHost.Invoke(() => OpenRaw(device!, sample.Path));
            await loading.WaitAsync(TimeSpan.FromSeconds(15));
            WeakReference[] references = WpfTestHost.Invoke(() => CloseAndCapture(device!));
            Collect(references);
            Assert.All(references, reference => Assert.False(reference.IsAlive,
                "A live device must not retain its closed view or bitmap."));
            WpfTestHost.Invoke(() => Assert.Null(device!.ViewRegistration.Current));
        }
        finally
        {
            WpfTestHost.Invoke(() => { device?.Dispose(); scope?.Dispose(); });
        }
    }

    private static Task OpenRaw(DeviceCamera device, string path)
    {
        DockViewManager.GetInstance().OpenView(device.ViewRegistration);
        ImageView image = device.View.ImageView;
        image.IEditorToolFactory.IEditorTools.Clear();
        image.IEditorToolFactory.IImageOpens[".cvraw"] = new CVRawOpen(image.EditorContext);
        image.OpenImage(path);
        return image.ImageOpenCompletion;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CloseAndCapture(DeviceCamera device)
    {
        Control control = device.ViewRegistration.Current!;
        ImageView image = device.View.ImageView;
        using (var lease = image.AcquireImageFrame()) Assert.NotNull(lease);
        var references = new[] { new WeakReference(control), new WeakReference(image), new WeakReference(image.ViewBitmapSource) };
        DockViewManager.GetInstance().CloseView(control);
        Assert.Null(image.ViewBitmapSource);
        Assert.DoesNotContain(control, DockViewManager.GetInstance().Views);
        Pump();
        return references;
    }

    private static void Collect(WeakReference[] references)
    {
        for (int i = 0; i < 3 && references.Any(reference => reference.IsAlive); i++)
        {
            WpfTestHost.Invoke(Pump);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static SysResourceModel Resource(string kind) => new()
    {
        Id = -2, Code = $"dock-lifetime-{kind}-{Guid.NewGuid():N}", Name = "Offline view lifecycle", Value = "{}"
    };

    private sealed class Scope : IDisposable
    {
        private readonly IConfigService? _previousConfig = ConfigService.Instance;
        private readonly LayoutDocumentPane _previousPane = WorkspaceManager.LayoutDocumentPane;
        private readonly LayoutRoot _previousRoot = WorkspaceManager.layoutRoot;
        private readonly List<ResourceDictionary> _dictionaries = [];
        private readonly DockViewManager _manager = DockViewManager.GetInstance();
        private readonly Action<Control>? _active;
        private readonly Action<Control>? _added;
        private readonly Action<Control>? _removed;
        private readonly Action<Control, string>? _title;
        private readonly Action? _showAll;
        private readonly Control? _lastActive;
        private readonly Control[] _views;
        private readonly DockViewRegistration[] _registrationsBefore;
        public LayoutDocumentPane Pane { get; } = new();

        // DockViewManager is a process-wide singleton; other test classes leave views and registrations
        // behind, and ShowAllViews would re-open them into this scope's pane.
        private List<DockViewRegistration> Registrations => (List<DockViewRegistration>)typeof(DockViewManager)
            .GetField("_registrations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_manager)!;

        public Scope()
        {
            _views = _manager.Views.ToArray();
            _registrationsBefore = Registrations.ToArray();
            _manager.Views.Clear();
            Registrations.Clear();
            _active = _manager.ActiveViewHandler;
            _added = _manager.ViewAddedHandler;
            _removed = _manager.ViewRemovedHandler;
            _title = _manager.ViewTitleChangedHandler;
            _showAll = _manager.ShowAllViewsHandler;
            _lastActive = _manager.LastActiveView;
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
            {
                var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                _dictionaries.Add(dictionary);
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
            }
            var root = new LayoutRoot { RootPanel = new LayoutPanel() };
            root.RootPanel.Children.Add(Pane);
            WorkspaceManager.layoutRoot = root;
            WorkspaceManager.LayoutDocumentPane = Pane;
            DockViewManagerHost.Initialize();
        }

        public void Dispose()
        {
            _manager.ActiveViewHandler = _active;
            _manager.ViewAddedHandler = _added;
            _manager.ViewRemovedHandler = _removed;
            _manager.ViewTitleChangedHandler = _title;
            _manager.ShowAllViewsHandler = _showAll;
            _manager.LastActiveView = _lastActive;
            _manager.Views.Clear();
            _manager.Views.AddRange(_views);
            Registrations.Clear();
            Registrations.AddRange(_registrationsBefore);
            WorkspaceManager.LayoutDocumentPane = _previousPane;
            WorkspaceManager.layoutRoot = _previousRoot;
            TestEnvironment.SetConfig(_previousConfig!);
            foreach (var dictionary in _dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
        }
    }

    private sealed class RawFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"dock-lifetime-{Guid.NewGuid():N}.cvraw");
        public RawFile(int width = 1024, int height = 1024)
        {
            using var raw = new CVCIEFile
            {
                Version = 1, FileExtType = CVType.Raw, Cols = width, Rows = height, Bpp = 16, Channels = 3,
                Exp = [1, 1, 1], Data = new byte[width * height * 6]
            };
            Assert.True(CVFileUtil.WriteCIEFile(Path, raw));
        }
        public void Dispose() { CVFileReadCache.Release(); File.Delete(Path); }
    }
}
