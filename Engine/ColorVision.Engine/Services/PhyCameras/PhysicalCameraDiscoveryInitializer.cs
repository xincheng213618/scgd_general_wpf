using ColorVision.UI;
using cvColorVision;
using log4net;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ColorVision.Engine.Services.PhyCameras;

public sealed class PhysicalCameraDiscoveryInitializer : MainWindowInitializedBase, IBackgroundMainWindowInitializer
{
    private const int DeviceChangeMessage = 0x0219;
    private const int DeviceNodesChanged = 0x0007;
    private static readonly CameraModel[] UsbDiscoveryModels =
        [CameraModel.QHY_USB, CameraModel.HK_USB, CameraModel.NN_USB, CameraModel.TOUP_USB];
    private static readonly ILog log = LogManager.GetLogger(typeof(PhysicalCameraDiscoveryInitializer));

    public override Task Initialize()
    {
        var manager = PhyCameraManager.GetInstance();
        var window = Application.Current.MainWindow;
        if (window == null || PresentationSource.FromVisual(window) is not HwndSource source)
            return manager.RefreshLocalCameraStatusAsync(CancellationToken.None);

        var lifetime = new CancellationTokenSource();
        var cancellation = lifetime.Token;
        var timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        Task pendingRefresh = manager.RefreshLocalCameraStatusAsync(cancellation);
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            if (!pendingRefresh.IsCompleted)
            {
                timer.Start();
                return;
            }

            try
            {
                pendingRefresh = manager.RefreshLocalCameraStatusAsync(cancellation, UsbDiscoveryModels);
                await pendingRefresh;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) { log.Warn("Physical camera refresh after device change failed.", error); }
        };

        IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == DeviceChangeMessage && wParam == (IntPtr)DeviceNodesChanged)
            {
                timer.Stop();
                timer.Start();
            }
            return IntPtr.Zero;
        }

        source.AddHook(OnWindowMessage);
        window.Closed += (_, _) =>
        {
            timer.Stop();
            if (!source.IsDisposed) source.RemoveHook(OnWindowMessage);
            lifetime.Cancel();
            lifetime.Dispose();
        };
        return pendingRefresh;
    }
}
