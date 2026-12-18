using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Impl.SolutionImpl;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using ColorVision.UI;
using cvColorVision;
using FlowEngineLib.Algorithm;
using System.ComponentModel;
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

public sealed class ImageViewHostLifecycleTests
{
    [Theory]
    [InlineData("poi")]
    [InlineData("keyboard")]
    public void PoiEditorsStartWithContinuousDrawingForBothShapes(string kind) => WpfTestHost.Invoke(() =>
    {
        using var scope = new PresentationScope();
        Window window = CreateEditor(kind);
        using var view = Preview(window);
        try
        {
            Assert.True(view.ImageEditMode);
            Assert.True(Assert.IsType<CircleManager>(view.IEditorToolFactory.GetToolBySlot(EditorToolSlots.Circle)).Config.IsContinuous);
            Assert.True(Assert.IsType<RectangleManager>(view.IEditorToolFactory.GetToolBySlot(EditorToolSlots.Rectangle)).Config.IsContinuous);
        }
        finally { window.Close(); }
    });


    [Theory]
    [InlineData("roi")]
    [InlineData("poi")]
    [InlineData("keyboard")]
    public void EditorsReleaseImagesEvenWhenNeverShown(string kind)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new PresentationScope();
            Window window = CreateEditor(kind);
            ImageView view = Preview(window);
            try
            {
                SetPixels(view);
                window.Close();
                PumpDispatcher();
                AssertDisposed(view);
            }
            finally
            {
                window.Close();
                view.Dispose();
            }
        });
    }

    [Theory]
    [InlineData("roi")]
    [InlineData("poi")]
    [InlineData("keyboard")]
    [InlineData("camera")]
    public void CancelledCloseKeepsPreviewUsableUntilActualClose(string kind)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new PresentationScope();
            using DeviceCamera? device = kind == "camera" ? new DeviceCamera(Resource("camera")) : null;
            Window window = device == null ? CreateEditor(kind) : new CameraLocalWindow(device);
            if (device != null)
            {
                // Exercise WPF lifetime without initializing the SDK or saving camera preferences.
                RemoveHandler(window, "Window_Loaded", typeof(RoutedEventHandler));
                RemoveHandler(window, "Window_Closing", typeof(CancelEventHandler));
            }
            ImageView view = Preview(window);
            CancelEventHandler cancel = (_, e) => e.Cancel = true;
            try
            {
                PlaceOffscreen(window);
                window.Show();
                PumpDispatcher();
                SetPixels(view);
                if (window is CameraLocalWindow camera)
                {
                    camera.rawArray = new byte[2048];
                    camera.srcrawArray = new byte[1024];
                }
                window.Closing += cancel;
                window.Close();
                Assert.NotNull(view.ViewBitmapSource);
                using (view.RegisterSettingsProvider(() => [])) { }
                window.Closing -= cancel;
                window.Close();
                PumpDispatcher();
                AssertDisposed(view);
                if (window is CameraLocalWindow closedCamera)
                {
                    Assert.Null(closedCamera.rawArray);
                    Assert.Null(closedCamera.srcrawArray);
                    closedCamera.Dispose();
                }
            }
            finally
            {
                window.Closing -= cancel;
                window.Close();
                view.Dispose();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CameraWindowRecoversWhenNativePreviewDetachFails(bool closeWindow)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new PresentationScope();
            string directory = Directory.CreateTempSubdirectory("ColorVision-camera-preview-close-").FullName;
            SysResourceDao previousDao = SysResourceDao.Instance;
            SysResourceDao.Instance = new SysResourceDao(new LocalTemplateStore(Path.Combine(directory, "camera.db")), () => false);
            try
            {
                var native = new LocalCameraSessionTests.FakeNative();
                var resource = Resource("camera-preview-close");
                resource.Id = 0;
                SysResourceDao.Instance.Save(resource, local: true);
                using var device = new DeviceCamera(resource);
                var session = new LocalCameraSession(native, device.CameraBackend, device.Config);
                device.LocalCameraSession.Dispose();
                typeof(DeviceCamera).GetField("<LocalCameraSession>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(device, session);
                Assert.Equal(cvErrorDefine.CV_ERR_SUCCESS, session.Open("offline-camera", TakeImageMode.Live, 8));
                var window = new CameraLocalWindow(device);
                RemoveHandler(window, "Window_Loaded", typeof(RoutedEventHandler));
                Action owner = typeof(CameraLocalWindow).GetMethod("StopLivePreview", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .CreateDelegate<Action>(window);
                session.RegisterPreview(_ => cvErrorDefine.CV_ERR_SUCCESS, owner);
                native.Events.Clear();
                ImageView view = Preview(window);
                bool closeThrew = false;
                try
                {
                    PlaceOffscreen(window);
                    window.Show();
                    PumpDispatcher();
                    SetPixels(view);
                    native.DetachError = new InvalidOperationException("simulated preview detach failure");

                    if (closeWindow)
                    {
                        Exception? closeError = Record.Exception(window.Close);
                        closeThrew = closeError != null;
                        Assert.Null(closeError);
                        Assert.True(window.IsVisible);
                        Assert.NotNull(view.ViewBitmapSource);
                        Assert.Contains(native.DetachError.Message, Assert.IsType<TextBlock>(window.FindName("CaptureStatusText")).Text);
                        native.DetachError = null;
                        window.Close();
                        Assert.False(window.IsVisible);
                    }
                    else
                    {
                        window.Dispose();
                        window.Dispose();
                    }

                    AssertDisposed(view);
                    Assert.Equal(closeWindow ? new[] { "detach", "detach" } : new[] { "detach" }, native.Events);
                    Assert.True(session.IsOpen);
                    Assert.Equal(0, native.Closes);
                }
                finally
                {
                    native.DetachError = null;
                    if (closeThrew) window.Dispose();
                    else window.Close();
                    view.Dispose();
                }
            }
            finally
            {
                SysResourceDao.Instance = previousDao;
                foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
                Directory.Delete(directory);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CameraMeasurementPublishesTheCapturedOrientationAndExposure(bool withCie)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new PresentationScope();
            using var device = new DeviceCamera(Resource("camera-capture"));
            var window = new CameraLocalWindow(device);
            RemoveHandler(window, "Window_Loaded", typeof(RoutedEventHandler));
            RemoveHandler(window, "Window_Closing", typeof(CancelEventHandler));
            ImageView view = Preview(window);
            var opener = new CVRawOpen(view.EditorContext);
            // The captured frame owns a RAW source even when CIE data is also available.
            view.IEditorToolFactory.IImageOpens[".cvraw"] = opener;
            try
            {
                byte[] raw = [1, 2, 3, 4, 5, 6], oriented = [3, 2, 1, 6, 5, 4];
                byte[] capturedRaw;
                LocalCameraPreview preview;
                using (LocalFlowFrame frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
                {
                    Width = 3, Height = 2, Channels = 1, SourceBpp = 8, CieBpp = 32, Exposure = [9],
                    FlipMode = CVImageFlipMode.Y, IsMirrorReady = withCie,
                    PrimaryBufferKind = withCie ? LocalFrameBufferKind.CvCie : LocalFrameBufferKind.CvRaw
                }, raw.Length, withCie ? raw.Length * sizeof(float) : 0))
                {
                    using LocalFlowFrameLease lease = frame.Acquire();
                    Marshal.Copy(raw, 0, lease.RawPointer, raw.Length);
                    if (withCie)
                    {
                        Marshal.Copy(raw.Select(value => (float)value).ToArray(), 0, lease.CiePointer, raw.Length);
                        LocalFrameMirrorService.ApplyPending(frame);
                    }
                    preview = LocalCameraPreview.Create(frame);
                    capturedRaw = lease.CopyRawToArray();
                }

                device.DisplayConfig.ExpTime = 99;
                window.ShowCapturedFrame(preview, capturedRaw);
                Assert.Same(preview.Bitmap, view.ViewBitmapSource);
                Assert.True(preview.Bitmap.IsFrozen);
                byte[] display = new byte[raw.Length];
                preview.Bitmap.CopyPixels(display, 3, 0);
                Assert.Equal(oriented, display);
                Assert.Equal(raw, window.srcrawArray);
                if (withCie)
                {
                    Assert.Same(opener, view.EditorContext.IImageOpen);
                    Assert.Equal(new[] { 9f }, view.Config.GetProperties<float[]>("Exp"));
                    Assert.Equal(oriented.Select(value => (float)value),
                        Enumerable.Range(0, raw.Length).Select(i => BitConverter.ToSingle(window.rawArray, i * sizeof(float))));
                }
                else Assert.Empty(window.rawArray);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void ClosedEditorsAndPreviewsCanBeCollected()
    {
        var scope = WpfTestHost.Invoke(() => new PresentationScope());
        try
        {
            WeakReference[] references = WpfTestHost.Invoke(CreateClosedEditorReferences);
            Collect(references);
        }
        finally { WpfTestHost.Invoke(scope.Dispose); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateClosedEditorReferences()
    {
        var references = new List<WeakReference>();
        foreach (string kind in new[] { "roi", "poi", "keyboard" })
        {
            Window window = CreateEditor(kind);
            ImageView view = Preview(window);
            PlaceOffscreen(window);
            window.Show();
            PumpDispatcher();
            SetPixels(view);
            if (kind != "roi")
            {
                var menu = Assert.IsType<ListView>(window.FindName("ListView1")).ContextMenu;
                window.GetType().GetMethod("ContextMenu_Opened", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [menu, new RoutedEventArgs()]);
            }
            references.Add(new WeakReference(window));
            references.Add(new WeakReference(view));
            window.Close();
            PumpDispatcher();
        }
        Application.Current.MainWindow = null;
        return references.ToArray();
    }

    private static void Collect(WeakReference[] references)
    {
        try
        {
            for (int i = 0; i < 3 && references.Any(reference => reference.IsAlive); i++)
            {
                WpfTestHost.Invoke(PumpDispatcher);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            Assert.All(references, reference => Assert.False(reference.IsAlive,
                "Disposed image owners and their previews/services must be collectible."));
        }
        finally
        {
            WpfTestHost.Invoke(() =>
            {
                foreach (var reference in references)
                    if (reference.Target is IDisposable disposable) disposable.Dispose();
            });
        }
    }

    private static SysResourceModel Resource(string name) => new()
    {
        Id = -2, Code = $"image-lifetime-{name}", Name = "Offline lifecycle fixture", Value = "{}"
    };

    private static Window CreateEditor(string kind) => kind switch
    {
        "roi" => new RoiEditorWindow(new PhyCameraCfg { SensorWidth = 64, SensorHeight = 32, Width = 32, Height = 16 }),
        "poi" => new EditPoiParam(new PoiParam { Id = -1, Width = 64, Height = 32, Name = "Lifecycle" }),
        "keyboard" => new EditPoiParam1(new TemplateJsonKBParam { KBJson = new KBJson { Width = 64, Height = 32 } }),
        _ => throw new ArgumentException(kind)
    };

    private static ImageView Preview(Window window) => Assert.IsType<ImageView>(
        window.FindName(window is RoiEditorWindow ? "PreviewImageView" : "ImageView"));

    private static void SetPixels(ImageView view)
    {
        view.SetImageSource(new WriteableBitmap(64, 32, 96, 96, PixelFormats.Gray8, null));
        using var frame = view.AcquireImageFrame();
        Assert.NotNull(frame);
    }

    private static void AssertDisposed(ImageView view)
    {
        Assert.Null(view.ViewBitmapSource);
        Assert.Throws<ObjectDisposedException>(() => view.RegisterSettingsProvider(() => []));
    }

    private static void RemoveHandler(Window window, string methodName, Type delegateType)
    {
        Delegate handler = window.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate(delegateType, window);
        if (handler is RoutedEventHandler loaded) window.Loaded -= loaded;
        if (handler is CancelEventHandler closing) window.Closing -= closing;
    }

    private static void PlaceOffscreen(Window window)
    {
        window.WindowState = WindowState.Normal;
        window.Width = 900;
        window.Height = 600;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -10000;
        window.Top = -10000;
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class PresentationScope : IDisposable
    {
        private readonly List<ResourceDictionary> _dictionaries = [];
        private readonly IConfigService? _previousConfig = ConfigService.Instance;
        private readonly Window? _previousMainWindow = Application.Current.MainWindow;

        public PresentationScope()
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
            {
                var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                _dictionaries.Add(dictionary);
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
            }
        }

        public void Dispose()
        {
            Application.Current.MainWindow = _previousMainWindow;
            TestEnvironment.SetConfig(_previousConfig!);
            foreach (var dictionary in _dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
        }
    }
}
