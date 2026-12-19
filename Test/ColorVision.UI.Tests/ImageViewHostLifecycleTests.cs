using ColorVision.Engine;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.ImageEditor;
using ColorVision.Themes;
using FlowEngineLib.Algorithm;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class ImageViewHostLifecycleTests
{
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
            var view = Assert.IsType<ImageView>(window.FindName("ImageView"));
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

    private static SysResourceModel Resource(string name) => new()
    {
        Id = -2, Code = $"image-lifetime-{name}", Name = "Offline lifecycle fixture", Value = "{}"
    };

    private static void RemoveHandler(Window window, string methodName, Type delegateType)
    {
        Delegate handler = window.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate(delegateType, window);
        if (handler is RoutedEventHandler loaded) window.Loaded -= loaded;
        if (handler is CancelEventHandler closing) window.Closing -= closing;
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
