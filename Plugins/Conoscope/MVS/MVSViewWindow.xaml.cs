using ColorVision.UI.Menus;
using log4net;
using MvCamCtrl.NET;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using static MvCamCtrl.NET.MyCamera;
using Strings = Conoscope.Properties.Resources;

namespace Conoscope.MVS
{
    public class MenuMVSVideo : MenuItemBase
    {
        public override string OwnerGuid => MenuItemConstants.View;
        public override int Order => 1000;

        public override string Header => "MVSVideo";

        public override void Execute()
        {
            new MVSViewWindow().Show();
        }
    }

    public partial class MVSViewWindow : Window
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MVSViewWindow));

        private enum CaptureState { Idle, Streaming, Stopping }

        public MVSViewManager MVSViewManager { get; set; } = MVSViewManager.GetInstance();
        private readonly MyCamera camera = new();
        private CaptureState captureState;
        private bool refreshAfterDisconnect;
        private bool driverUnavailable;
        private string originalParameterText = string.Empty;
        private static readonly DependencyPropertyDescriptor ImageSourceDescriptor =
            DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
        private static readonly TimeSpan CaptureStopTimeout = TimeSpan.FromSeconds(2);
        private readonly MvsCaptureSession captureSession;
        private readonly MvsDeferredCleanup deferredCleanup;
        private readonly object nativeCleanupGate = new();
        private MvsSdkLease? sdkLease;
        private bool deviceCreated;
        private bool deviceOpen;
        private bool nativeCleanupCompleted;
        private readonly MvsFrameUiUpdateGate frameUiUpdateGate = new();
        private volatile bool windowClosing;
        private readonly MVSGratingOverlayVisual gratingOverlay = new MVSGratingOverlayVisual();
        private Core.ConoscopeModelProfile? hookedObservationCameraProfile;

        public MVSViewWindow()
        {
            captureSession = new MvsCaptureSession(
                () => camera.MV_CC_StartGrabbing_NET(),
                () => camera.MV_CC_StopGrabbing_NET(),
                ReceiveThreadProcess,
                ex => log.Error("Observation camera capture thread failed", ex),
                CaptureStopTimeout,
                action => Dispatcher.BeginInvoke(DispatcherPriority.Send, action),
                HandleCaptureFault);
            deferredCleanup = new MvsDeferredCleanup(
                captureSession.WaitForExit,
                CloseDeviceAndFinalizeSdk,
                ex => log.Error("Observation camera deferred cleanup failed", ex));
            InitializeComponent();
            Width = Math.Min(Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height);
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
            Language = System.Windows.Markup.XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag);
            DataContext = MVSViewManager;
            MVSViewManager.Config.EnsureSelectedGratingDiameter();
            MVSViewManager.Config.PropertyChanged += MVSConfig_PropertyChanged;
            MVSViewManager.PropertyChanged += MVSViewManager_PropertyChanged;
            HookObservationCameraProfile(MVSViewManager.CurrentModelProfile);
            imgDisplay.Zoombox1.ContentMatrixChanged += ImageDisplay_ContentMatrixChanged;
            imgDisplay.Zoombox1.SizeChanged += Preview_SizeChanged;
            ImageSourceDescriptor.AddValueChanged(imgDisplay.ImageShow, ImageSourceChanged);
            UpdateGratingOverlay();
            ResetReadings();
            UpdateControls();
            Loaded += Window_Loaded;
            Closed += Window_Closed;
        }

        private void OpenImage_Click(object sender, RoutedEventArgs e) => imgDisplay.OpenImage();

        private void EmptyPreview_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files && System.IO.File.Exists(files[0]))
            {
                imgDisplay.OpenImage(files[0]);
                e.Handled = true;
            }
        }

        private void ImageSourceChanged(object? sender, EventArgs e)
        {
            Visibility visibility = imgDisplay.ImageShow.Source == null ? Visibility.Visible : Visibility.Collapsed;
            if (visibility == EmptyPreview.Visibility) return;
            EmptyPreview.Visibility = visibility;
            UpdateGratingOverlay();
        }

        private void ImageDisplay_ContentMatrixChanged(object? sender, EventArgs e) => UpdateGratingOverlay();

        private void Preview_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Keep a fitted image centered across panel/window changes. A
            // manually zoomed or panned inspection must keep its own viewport.
            Size image = imgDisplay.ImageShow.DesiredSize;
            Size viewport = e.PreviousSize;
            if (image.Width <= 0 || image.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0) return;

            var matrix = imgDisplay.Zoombox1.ContentMatrix;
            double fit = Math.Min(viewport.Width / image.Width, viewport.Height / image.Height);
            if (Math.Abs(matrix.M11 - fit) < 1e-6 && Math.Abs(matrix.M22 - fit) < 1e-6 &&
                Math.Abs(matrix.OffsetX - (viewport.Width - image.Width * fit) / 2) < 0.5 &&
                Math.Abs(matrix.OffsetY - (viewport.Height - image.Height * fit) / 2) < 0.5)
            {
                imgDisplay.Zoombox1.ZoomUniform();
            }
        }

        private void MVSViewManager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MVSViewManager.CurrentModelProfile))
            {
                HookObservationCameraProfile(MVSViewManager.CurrentModelProfile);
                UpdateGratingOverlay();
            }
        }

        private void MVSConfig_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MVSViewWindowConfig.SelectedGratingDiameterMillimeters))
            {
                UpdateGratingOverlay();
            }
            else if (e.PropertyName == nameof(MVSViewWindowConfig.OnlyShowCs200Devices))
            {
                if (deviceOpen)
                    refreshAfterDisconnect = true;
                else if (IsLoaded)
                    RefreshDeviceList();
            }
        }

        private void ObservationCameraProfile_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Core.ConoscopeModelProfile.ObservationCameraCenterX) ||
                e.PropertyName == nameof(Core.ConoscopeModelProfile.ObservationCameraCenterY) ||
                e.PropertyName == nameof(Core.ConoscopeModelProfile.ObservationCameraScaleCoefficient))
            {
                UpdateGratingOverlay();
            }
        }

        private void HookObservationCameraProfile(Core.ConoscopeModelProfile profile)
        {
            if (ReferenceEquals(hookedObservationCameraProfile, profile))
            {
                return;
            }

            if (hookedObservationCameraProfile != null)
            {
                hookedObservationCameraProfile.PropertyChanged -= ObservationCameraProfile_PropertyChanged;
            }

            hookedObservationCameraProfile = profile;
            hookedObservationCameraProfile.PropertyChanged += ObservationCameraProfile_PropertyChanged;
        }

        private void UpdateGratingOverlay()
        {
            double diameterMillimeters = MVSViewManager.Config.SelectedGratingDiameterMillimeters;
            if (diameterMillimeters <= 0)
            {
                gratingOverlay.Clear();
                OverlayInfo.Text = Strings.Conoscope_TestAreaNotDisplayed;
                return;
            }

            Core.ConoscopeModelProfile currentModelProfile = MVSViewManager.CurrentModelProfile;
            double scaleCoefficient = currentModelProfile.ObservationCameraScaleCoefficient;
            if (scaleCoefficient <= double.Epsilon)
            {
                gratingOverlay.Clear();
                OverlayInfo.Text = Strings.Conoscope_ScaleCoefficientNotConfigured;
                return;
            }

            double imagePixelDiameter = diameterMillimeters / scaleCoefficient;
            if (imagePixelDiameter <= 0 || !double.IsFinite(imagePixelDiameter) ||
                !double.IsFinite(currentModelProfile.ObservationCameraCenterX) || !double.IsFinite(currentModelProfile.ObservationCameraCenterY))
            {
                gratingOverlay.Clear();
                OverlayInfo.Text = Strings.Conoscope_TestAreaSizeInvalid;
                return;
            }

            OverlayInfo.Text = Core.CompositeFormatCache.Format(Strings.MvsOverlayInfo, imagePixelDiameter,
                currentModelProfile.ObservationCameraCenterX, currentModelProfile.ObservationCameraCenterY);
            if (imgDisplay.ImageShow.Source == null)
            {
                gratingOverlay.Clear();
                return;
            }

            // ImageView.Clear also removes overlays when closing a local file.
            imgDisplay.ImageShow.AddOverlayVisual(gratingOverlay);
            gratingOverlay.Update(new Point(currentModelProfile.ObservationCameraCenterX, currentModelProfile.ObservationCameraCenterY),
                imagePixelDiameter, imgDisplay.Zoombox1.ContentMatrix.M11);
            imgDisplay.ImageShow.TopVisual(gratingOverlay);
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded -= Window_Loaded;
            RefreshDeviceList();
        }

        private void RefreshDevices_Click(object sender, RoutedEventArgs e) => RefreshDeviceList();

        private void RefreshDeviceList()
        {
            if (deviceOpen || windowClosing) return;

            string? previousDevice = (DeviceList.SelectedItem as MvsPreviewDevice)?.DisplayName;
            DeviceList.ItemsSource = null;
            refreshAfterDisconnect = false;
            driverUnavailable = false;
            try
            {
                if (sdkLease == null)
                {
                    // The process-wide SDK lease outlives this window's last native worker.
                    var result = MvsSdkLifetime.Shared.Acquire();
                    if (!result.Acquired)
                    {
                        driverUnavailable = true;
                        log.Error($"Initialize MVS SDK failed: 0x{result.NativeResult:X8}");
                        return;
                    }
                    sdkLease = result.Lease;
                }

                int error = MvsPreviewDevice.Enumerate(MVSViewManager.Config.OnlyShowCs200Devices, out var devices);
                if (error != MyCamera.MV_OK)
                {
                    ShowErrorMsg("Enumerate devices failed", error);
                    return;
                }

                DeviceList.ItemsSource = devices;
                DeviceList.SelectedItem = devices.Find(item => item.DisplayName == previousDevice);
                if (DeviceList.SelectedIndex < 0 && devices.Count > 0)
                    DeviceList.SelectedIndex = 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                driverUnavailable = true;
                log.Error("Observation camera SDK unavailable", ex);
            }
            finally
            {
                UpdateControls();
            }
        }

        private void ToggleControls_Click(object sender, RoutedEventArgs e)
        {
            bool hide = ControlPanel.Visibility == Visibility.Visible;
            ControlPanel.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
            RestoreControls.Visibility = hide ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateControls()
        {
            bool streaming = captureState == CaptureState.Streaming;
            bool stopping = captureState == CaptureState.Stopping;
            bool filtered = MVSViewManager.Config.OnlyShowCs200Devices;
            bool hasDevice = DeviceList.SelectedItem != null;
            DeviceList.IsEnabled = !deviceOpen && hasDevice;
            RefreshDevices.IsEnabled = !deviceOpen;
            DevicePlaceholder.Visibility = hasDevice ? Visibility.Collapsed : Visibility.Visible;
            DevicePlaceholder.Text = driverUnavailable ? Strings.MvsDriverError : filtered ? Strings.MvsNoCs200 : Strings.MvsNoDevice;
            ConnectionButton.Content = deviceOpen ? Strings.BtnCloseDevice : Strings.BtnOpenDevice;
            ConnectionButton.IsEnabled = deviceOpen || hasDevice;
            CaptureButton.Content = stopping ? Strings.MvsStopping : streaming ? Strings.BtnStopCapture : Strings.BtnStartCapture;
            CaptureButton.IsEnabled = Parameters.IsEnabled = deviceOpen && !stopping;
            ConnectionButton.SetResourceReference(StyleProperty, !deviceOpen && hasDevice ? "CV.Button.Primary" : "CV.Button.Secondary");
            CaptureButton.SetResourceReference(StyleProperty, deviceOpen ? "CV.Button.Primary" : "CV.Button.Secondary");
            RefreshDevices.SetResourceReference(StyleProperty, !hasDevice ? "CV.Button.Primary" : "CV.Button.Secondary");
            CameraState.Text = stopping ? Strings.MvsStopping : streaming ? Strings.MvsStreaming
                : deviceOpen ? Strings.MvsConnected : Strings.MvsDisconnected;
            StateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, streaming ? "CV.Status.Success"
                : deviceOpen ? "CV.Accent.Primary" : "CV.Text.Disabled");

            PreviewTitle.Text = hasDevice ? Strings.MvsPreview : DevicePlaceholder.Text;
            PreviewHint.Text = captureState switch
            {
                CaptureState.Stopping => Strings.MvsStopping,
                CaptureState.Streaming => Strings.MvsWaiting,
                _ when deviceOpen => Strings.MvsStartHint,
                _ when hasDevice => Strings.MvsOpenHint,
                _ when driverUnavailable => Strings.MvsDriverHint,
                _ when filtered => Strings.MvsFilterHint,
                _ => Strings.MvsConnectHint
            };
        }

        private void ShowErrorMsg(string csMessage, int nErrorNum)
        {
            log.Warn($"Observation camera: {csMessage} (0x{nErrorNum:X8})");

            string errorMsg;
            if (nErrorNum == 0)
            {
                errorMsg = csMessage;
            }
            else
            {
                errorMsg = csMessage + ": Error =" + String.Format("{0:X}", nErrorNum);
            }

            switch (nErrorNum)
            {
                case MyCamera.MV_E_HANDLE: errorMsg += " Error or invalid handle "; break;
                case MyCamera.MV_E_SUPPORT: errorMsg += " Not supported function "; break;
                case MyCamera.MV_E_BUFOVER: errorMsg += " Cache is full "; break;
                case MyCamera.MV_E_CALLORDER: errorMsg += " Function calling order error "; break;
                case MyCamera.MV_E_PARAMETER: errorMsg += " Incorrect parameter "; break;
                case MyCamera.MV_E_RESOURCE: errorMsg += " Applying resource failed "; break;
                case MyCamera.MV_E_NODATA: errorMsg += " No data "; break;
                case MyCamera.MV_E_PRECONDITION: errorMsg += " Precondition error, or running environment changed "; break;
                case MyCamera.MV_E_VERSION: errorMsg += " Version mismatches "; break;
                case MyCamera.MV_E_NOENOUGH_BUF: errorMsg += " Insufficient memory "; break;
                case MyCamera.MV_E_UNKNOW: errorMsg += " Unknown error "; break;
                case MyCamera.MV_E_GC_GENERIC: errorMsg += " General error "; break;
                case MyCamera.MV_E_GC_ACCESS: errorMsg += " Node accessing condition error "; break;
                case MyCamera.MV_E_ACCESS_DENIED: errorMsg += " No permission "; break;
                case MyCamera.MV_E_BUSY: errorMsg += " Device is busy, or network disconnected "; break;
                case MyCamera.MV_E_NETER: errorMsg += " Network error "; break;
            }

            MessageBox.Show(this, errorMsg, Strings.Prompt, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void Connection_Click(object sender, RoutedEventArgs e)
        {
            if (deviceOpen)
            {
                if (!StopPreview()) return;
                CloseDevice();
                MVSViewManager.IsOpen = false;
                ResetReadings();
                if (refreshAfterDisconnect) RefreshDeviceList();
                else UpdateControls();
            }
            else if (DeviceList.SelectedItem is MvsPreviewDevice selected)
            {
                OpenDevice(selected.Info);
                UpdateControls();
            }
        }

        private void OpenDevice(MV_CC_DEVICE_INFO device)
        {
            imgDisplay.Realtime.Reset();
            int nRet = camera.MV_CC_CreateDevice_NET(ref device);
            if (MyCamera.MV_OK != nRet)
            {
                ShowErrorMsg("Device creation failed", nRet);
                return;
            }
            deviceCreated = true;

            nRet = camera.MV_CC_OpenDevice_NET();
            if (MyCamera.MV_OK != nRet)
            {
                camera.MV_CC_DestroyDevice_NET();
                deviceCreated = false;
                ShowErrorMsg("Device open fail!", nRet);
                return;
            }
            deviceOpen = true;

            if (device.nTLayerType == MyCamera.MV_GIGE_DEVICE)
            {
                int nPacketSize = camera.MV_CC_GetOptimalPacketSize_NET();
                if (nPacketSize > 0)
                {
                    nRet = camera.MV_CC_SetIntValueEx_NET("GevSCPSPacketSize", nPacketSize);
                    if (nRet != MyCamera.MV_OK)
                    {
                        ShowErrorMsg("Set Packet Size failed!", nRet);
                    }
                }
                else
                {
                    ShowErrorMsg("Get Packet Size failed!", nPacketSize);
                }
            }
            var requestedFormat = MVSViewManager.Config.PixelType;
            int pixelWriteResult = camera.MV_CC_SetEnumValue_NET("PixelFormat", (uint)requestedFormat);
            if (pixelWriteResult != MyCamera.MV_OK)
            {
                log.Warn($"Observation camera declined PixelFormat {requestedFormat} (0x{pixelWriteResult:X8}); using the camera's frame format");
            }

            if (!TryDisablePreviewTriggers(out nRet) ||
                !TrySetPreviewMode("AcquisitionMode", (uint)MV_CAM_ACQUISITION_MODE.MV_ACQ_MODE_CONTINUOUS, out nRet))
            {
                CloseDevice();
                ShowErrorMsg("Could not configure continuous observation camera preview", nRet);
                return;
            }

            ReadParameters();
            MVSViewManager.IsOpen = true;
        }

        private bool TryDisablePreviewTriggers(out int error)
        {
            const uint triggerOff = (uint)MV_CAM_TRIGGER_MODE.MV_TRIGGER_MODE_OFF;
            MVCC_ENUMVALUE selectors = new();
            int readResult = camera.MV_CC_GetEnumValue_NET("TriggerSelector", ref selectors);
            if (readResult != MyCamera.MV_OK || selectors.nSupportedNum == 0)
            {
                return TrySetPreviewMode("TriggerMode", triggerOff, out error);
            }

            if (selectors.nSupportValue == null || selectors.nSupportedNum > selectors.nSupportValue.Length)
            {
                error = MyCamera.MV_E_PARAMETER;
                log.Warn("Observation camera returned an invalid TriggerSelector list");
                return false;
            }

            error = MyCamera.MV_OK;
            for (int index = 0; index < selectors.nSupportedNum; index++)
            {
                if (!TrySetPreviewMode("TriggerSelector", selectors.nSupportValue[index], out error) ||
                    !TrySetPreviewMode("TriggerMode", triggerOff, out error))
                {
                    break;
                }
            }

            bool selectorRestored = TrySetPreviewMode("TriggerSelector", selectors.nCurValue, out int restoreError);
            if (error == MyCamera.MV_OK && !selectorRestored)
            {
                error = restoreError;
            }
            return error == MyCamera.MV_OK;
        }

        private bool TrySetPreviewMode(string feature, uint expected, out int error)
        {
            int writeResult = camera.MV_CC_SetEnumValue_NET(feature, expected);
            MVCC_ENUMVALUE setting = new();
            int readResult = camera.MV_CC_GetEnumValue_NET(feature, ref setting);
            if (readResult == MyCamera.MV_OK && setting.nCurValue == expected)
            {
                log.Info($"Observation camera verified {feature}={expected} (set 0x{writeResult:X8})");
                error = MyCamera.MV_OK;
                return true;
            }

            log.Warn($"Observation camera could not verify {feature}={expected}; set 0x{writeResult:X8}, read 0x{readResult:X8}, value {setting.nCurValue}");
            error = writeResult != MyCamera.MV_OK ? writeResult : readResult;
            if (error == MyCamera.MV_OK)
            {
                error = MyCamera.MV_E_GC_ACCESS;
            }
            return false;
        }

        private void ReceiveThreadProcess(CancellationToken cancellationToken)
        {
            long generation = frameUiUpdateGate.BeginGeneration();
            MvsFrameReceiver.Run(camera, MVSViewManager.Config, imgDisplay.Realtime,
                () => QueueFrameUiUpdate(generation, cancellationToken), cancellationToken);
        }

        private void QueueFrameUiUpdate(long generation, CancellationToken cancellationToken)
        {
            if (!frameUiUpdateGate.TryQueue(generation))
            {
                return;
            }

            imgDisplay.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!frameUiUpdateGate.TryComplete(generation))
                {
                    return;
                }

                if (windowClosing || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                MVSViewManager.Count++;
            }));
        }

        public Int32 ConvertToRGB(object obj, IntPtr pSrc, ushort nHeight, ushort nWidth, MyCamera.MvGvspPixelType nPixelType, IntPtr pDst)
        {
            if (obj is not MyCamera device || pSrc == IntPtr.Zero || pDst == IntPtr.Zero)
                return MyCamera.MV_E_PARAMETER;

            MV_PIXEL_CONVERT_PARAM conversion = new()
            {
                pSrcData = pSrc,
                nWidth = nWidth,
                nHeight = nHeight,
                enSrcPixelType = nPixelType,
                nSrcDataLen = (uint)(nWidth * nHeight * (((uint)nPixelType >> 16) & 0xff) >> 3),
                pDstBuffer = pDst,
                enDstPixelType = MvGvspPixelType.PixelType_Gvsp_RGB8_Packed,
                nDstBufferSize = (uint)nWidth * nHeight * 3
            };
            return device.MV_CC_ConvertPixelType_NET(ref conversion) == MyCamera.MV_OK ? MyCamera.MV_OK : -1;
        }

        private void Capture_Click(object sender, RoutedEventArgs e)
        {
            if (captureState == CaptureState.Streaming)
            {
                StopPreview();
                return;
            }

            var result = captureSession.Start();
            if (result.Started)
            {
                captureState = CaptureState.Streaming;
                UpdateControls();
            }
            else if (result.AlreadyRunning)
            {
                log.Warn("Observation camera capture is already running or still stopping");
            }
            else
            {
                ShowErrorMsg("Start Grabbing Fail!", result.NativeResult);
            }
        }

        private bool StopPreview()
        {
            var result = StopCapture(showNativeError: true);
            captureState = result.WorkerExited ? CaptureState.Idle : CaptureState.Stopping;
            UpdateControls();
            if (!result.WorkerExited)
                ShowErrorMsg("Capture thread did not stop; device remains open", 0);
            return result.WorkerExited;
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            windowClosing = true;
            MvsCaptureStopResult stopResult = StopCapture(showNativeError: false);
            MVSViewManager.Config.PropertyChanged -= MVSConfig_PropertyChanged;
            MVSViewManager.PropertyChanged -= MVSViewManager_PropertyChanged;
            if (hookedObservationCameraProfile != null)
            {
                hookedObservationCameraProfile.PropertyChanged -= ObservationCameraProfile_PropertyChanged;
                hookedObservationCameraProfile = null;
            }
            ImageSourceDescriptor.RemoveValueChanged(imgDisplay.ImageShow, ImageSourceChanged);
            imgDisplay.Zoombox1.ContentMatrixChanged -= ImageDisplay_ContentMatrixChanged;
            imgDisplay.Zoombox1.SizeChanged -= Preview_SizeChanged;
            imgDisplay.ImageShow.RemoveOverlayVisual(gratingOverlay);
            imgDisplay.Dispose();
            MVSViewManager.IsOpen = false;

            if (stopResult.WorkerExited)
            {
                CloseDeviceAndFinalizeSdk();
            }
            else
            {
                log.Warn("Observation camera worker did not stop in time; native cleanup is deferred until it exits");
                deferredCleanup.Schedule();
            }
        }

        private MvsCaptureStopResult StopCapture(bool showNativeError)
        {
            MvsCaptureStopResult result = captureSession.Stop();
            if (showNativeError && result.StopRequested && result.NativeResult != MyCamera.MV_OK)
            {
                ShowErrorMsg("Stop Grabbing Fail!", result.NativeResult);
            }

            if (result.WorkerExited)
            {
                imgDisplay.Realtime.Reset();
            }

            return result;
        }

        private void HandleCaptureFault(Exception exception, MvsCaptureStopResult stopResult)
        {
            if (windowClosing)
            {
                return;
            }

            imgDisplay.Realtime.Reset();
            captureState = stopResult.WorkerExited ? CaptureState.Idle : CaptureState.Stopping;
            UpdateControls();

            if (stopResult.NativeResult != MyCamera.MV_OK)
            {
                ShowErrorMsg("Stop Grabbing Fail!", stopResult.NativeResult);
            }

            ShowErrorMsg($"Capture stopped because the receive thread failed: {exception.Message}", 0);
        }

        private void CloseDevice()
        {
            lock (nativeCleanupGate)
            {
                if (deviceOpen)
                {
                    camera.MV_CC_CloseDevice_NET();
                    deviceOpen = false;
                }

                if (deviceCreated)
                {
                    camera.MV_CC_DestroyDevice_NET();
                    deviceCreated = false;
                }
            }
        }

        private void CloseDeviceAndFinalizeSdk()
        {
            lock (nativeCleanupGate)
            {
                if (nativeCleanupCompleted)
                {
                    return;
                }

                CloseDevice();

                if (sdkLease != null)
                {
                    int releaseResult = sdkLease.Release();
                    sdkLease = null;
                    if (releaseResult != MyCamera.MV_OK)
                    {
                        log.Error($"Finalize MVS SDK failed: 0x{releaseResult:X8}");
                    }
                }

                nativeCleanupCompleted = true;
            }
        }

        private void ResetReadings()
        {
            ExposureInput.Text = GainInput.Text = ExposureReading.Text = GainReading.Text = FrameRateReading.Text = "—";
            ParameterError.Visibility = Visibility.Collapsed;
        }

        private void ReadParameters()
        {
            MVCC_FLOATVALUE value = new();
            if (camera.MV_CC_GetFloatValue_NET("ExposureTime", ref value) == MyCamera.MV_OK)
                DisplayExposure(value.fCurValue / 1000);

            if (camera.MV_CC_GetFloatValue_NET("Gain", ref value) == MyCamera.MV_OK)
                GainReading.Text = GainInput.Text = value.fCurValue.ToString("0.0###", CultureInfo.CurrentCulture);

            if (camera.MV_CC_GetFloatValue_NET("ResultingFrameRate", ref value) == MyCamera.MV_OK)
                FrameRateReading.Text = $"{value.fCurValue:F1} FPS";
        }

        private void DisplayExposure(double milliseconds)
        {
            MVSViewManager.Config.Exposure = milliseconds;
            ExposureInput.Text = milliseconds.ToString("0.0#####", CultureInfo.CurrentCulture);
            ExposureReading.Text = $"{ExposureInput.Text} ms";
        }

        private void Parameter_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            originalParameterText = ((TextBox)sender).Text;
        }

        private void Parameter_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            // Focus loss is the only commit path, including Enter.
            ((TextBox)sender).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        }

        private void Parameter_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (!deviceOpen || windowClosing || sender is not TextBox input) return;

            bool exposure = input == ExposureInput;
            string previous = originalParameterText;
            if (input.Text == previous) return;

            ParameterError.Visibility = Visibility.Collapsed;
            if (!Core.ConoscopeNumericHelper.TryParseDouble(input.Text, out double value) || !float.IsFinite((float)value))
            {
                RejectParameter(input, previous, Strings.MvsInvalidNumber);
                return;
            }

            double max = MVSViewManager.Config.MaxExposure;
            if (exposure && ((float)value <= 0 || value > max || !float.IsFinite((float)value * 1000)))
            {
                RejectParameter(input, previous, Core.CompositeFormatCache.Format(Strings.MvsExposureInvalid, max));
                return;
            }

            camera.MV_CC_SetEnumValue_NET(exposure ? "ExposureAuto" : "GainAuto", 0);
            int result = camera.MV_CC_SetFloatValue_NET(exposure ? "ExposureTime" : "Gain", exposure ? (float)value * 1000 : (float)value);
            if (result != MyCamera.MV_OK)
            {
                input.Text = previous;
                ShowErrorMsg(exposure ? "Set Exposure Time Fail!" : "Set Gain Fail!", result);
                return;
            }

            if (exposure)
                DisplayExposure(value);
            else
                GainReading.Text = input.Text = ((float)value).ToString("0.0###", CultureInfo.CurrentCulture);
        }

        private void RejectParameter(TextBox input, string previous, string message)
        {
            input.Text = previous;
            ParameterError.Text = message;
            ParameterError.Visibility = Visibility.Visible;
        }
    }
}
