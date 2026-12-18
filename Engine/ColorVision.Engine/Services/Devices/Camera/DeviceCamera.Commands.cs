using ColorVision.Engine.Messages;
using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.CameraRunParam;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.Results;
using cvColorVision;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.Camera
{
    public partial class DeviceCamera
    {
        internal const int LocalAutoFocusCanceledCode = -2;
        internal const int LocalIpChangeDeclinedCode = -3;
        internal const string VidMotorJogEvent = "JogVidMotor";
        internal readonly record struct LocalMotorTravelLimit(int Minimum, int Maximum);
        private object? motorMovePreviewSync;
        private CancellationTokenSource? motorMovePreview;
        private long motorMovePreviewVersion;

        // Keep the existing command completion contract for timed buttons, POI and scheduled captures.
        // Local commands deliberately never enter MQTT publishing or its timeout timer.
        internal MsgRecord RunLocalCommand(string eventName, Func<object?> work)
        {
            MsgRecord record = new()
            {
                MsgID = Guid.NewGuid().ToString(), SendTime = DateTime.Now,
                MsgSend = new MsgSend { EventName = eventName, DeviceCode = Code },
                MsgRecordState = MsgRecordState.Sended
            };
            Exception? reservationError = null;
            bool closing = eventName == "Close";
            Task? pendingCommand = null;
            try
            {
                if (closing)
                {
                    pendingCommand = CameraBackend.BeginLocalClose();
                    LocalCameraSession.StopVidMotorJogForPreview();
                }
                else CameraBackend.BeginLocalCommand();
            }
            catch (Exception ex) { reservationError = ex; }
            Application.Current.Dispatcher.BeginInvoke(async () =>
            {
                object? data = null;
                Exception? failure = reservationError;
                try
                {
                    if (failure == null)
                    {
                        if (eventName != "GetPosition") CancelMotorMovePreview();
                        if (pendingCommand != null) await pendingCommand;
                        ObjectDisposedException.ThrowIf(IsDisposed, this);
                        data = await Task.Run(work);
                    }
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    if (reservationError == null)
                    {
                        if (closing) CameraBackend.EndLocalClose();
                        else CameraBackend.EndLocalCommand();
                    }
                    bool canceled = eventName is ("AutoFocus" or "FocusAnalysis") && failure is OperationCanceledException;
                    record.ReciveTime = DateTime.Now;
                    record.MsgReturn = new MsgReturn
                    {
                        MsgID = record.MsgID, EventName = eventName, DeviceCode = Code,
                        Code = failure switch
                        {
                            null => 0,
                            HikIpDeclinedException => LocalIpChangeDeclinedCode,
                            _ when canceled => LocalAutoFocusCanceledCode,
                            _ => -1
                        },
                        Message = canceled ? EngineLocalization.Get(eventName == "FocusAnalysis" ? "FocusAnalysis_Stopped" : "CameraPanel_AutoFocusStopped") : failure?.Message ?? "ok",
                        Data = failure is LocalMotorTravelLimitException limit ? new LocalMotorTravelLimit(limit.Minimum, limit.Maximum) : data!
                    };
                    record.MsgRecordState = failure == null ? MsgRecordState.Success : MsgRecordState.Fail;
                }
            });
            return record;
        }

        internal MsgRecord OpenLocalCamera(string cameraId, TakeImageMode mode, int bpp) => RunLocalCommand("Open", () =>
        {
            if (mode == TakeImageMode.Live) mode = TakeImageMode.Measure_Normal;
            int result = LocalCameraSession.Open(cameraId, mode, bpp);
            if (result != cvErrorDefine.CV_ERR_SUCCESS) throw LocalCameraCaptureService.CreateNativeException("本地相机打开失败", result);
            Config.TakeImageMode = mode;
            return null;
        });

        internal MsgRecord CloseLocalCamera() => RunLocalCommand("Close", () =>
        {
            CancelMotorMovePreview();
            LocalCameraSession.Close(unregisterCallback: true);
            return null;
        });

        internal MsgRecord RunLocalMotorCommand(string eventName, Func<LocalCameraMotorSession, int?> operation)
            => RunLocalCommand(eventName, () => ExecuteLocalMotor(operation, allowLive: true));

        internal MsgRecord HomeMotorLocally() => RunLocalMotorCommand("GoHome", motor => motor.Home());

        internal MsgRecord ReadMotorPositionLocally() => RunLocalMotorCommand("GetPosition", motor => motor.ReadPosition());

        internal MsgRecord MoveDiaphragmLocally(double position) => RunLocalMotorCommand("MoveDiaphragm", motor =>
        {
            motor.Aperture(position);
            return null;
        });

        internal MsgRecord SetLocalMotorPower(bool enabled) => RunLocalCommand("SetMotorPower", () =>
        {
            LocalCameraSession.SetMotorPowerEnabled(enabled);
            return null;
        });

        internal MsgRecord MoveMotorAndCaptureLocally(int target, bool absolute) => RunLocalMotorMove(motor =>
        {
            int reached = motor.Move(target, absolute);
            return (reached, motor.ConvertVid(reached));
        });

        internal MsgRecord MoveToVidLocally(double targetMm) => RunLocalMotorMove(motor => motor.MoveToVid(targetMm));

        internal MsgRecord JogVidMotorLocally(Action previewOwner, bool towardMaximum, int speed, CancellationToken stop, Action<int?> reportSpeed) =>
            RunLocalCommand(VidMotorJogEvent, () =>
            {
                var reached = LocalCameraSession.JogVidMotor(previewOwner, towardMaximum, speed, stop, reportSpeed);
                return reached is { } result ? CompleteMotorMove(result.Position, result.VidPosition, capturePreview: false) : null;
            });

        private MsgRecord RunLocalMotorMove(Func<LocalCameraMotorSession, (int Position, double? VidPosition)> move) => RunLocalCommand("Move", () =>
        {
            var (position, vid, capturePreview) = LocalCameraSession.UseMotor(motor =>
            {
                var reached = move(motor);
                return (reached.Position, reached.VidPosition, LocalCameraSession.OpenedMode != TakeImageMode.Live);
            }, allowLive: true);
            return CompleteMotorMove(position, vid, capturePreview);
        });

        private object CompleteMotorMove(int position, double? vid, bool capturePreview)
        {
            var result = new { nPosition = position, VidPos = vid };
            PublishLocalMotorPosition(position, vid);
            if (!capturePreview) return result;
            object sync = LazyInitializer.EnsureInitialized(ref motorMovePreviewSync);
            CancellationTokenSource preview;
            long version;
            lock (sync)
            {
                if (IsDisposed) return result;
                motorMovePreview?.Cancel();
                motorMovePreview = preview = new CancellationTokenSource();
                version = Interlocked.Increment(ref motorMovePreviewVersion);
            }
            _ = Task.Run(() => CaptureMotorMovePreview(position, preview, sync, version));
            return result;
        }

        private void CancelMotorMovePreview()
        {
            if (Volatile.Read(ref motorMovePreviewSync) is not { } sync) return;
            lock (sync)
            {
                Interlocked.Increment(ref motorMovePreviewVersion);
                motorMovePreview?.Cancel();
            }
        }

        private void CaptureMotorMovePreview(int position, CancellationTokenSource preview, object sync, long version)
        {
            CancellationToken stop = preview.Token;
            bool IsCurrent() => !IsDisposed && version == Volatile.Read(ref motorMovePreviewVersion)
                && CameraBackend.LocalOwned && !CameraBackend.VideoOwned && CameraBackend.Status != DeviceStatusType.LiveOpened;
            try
            {
                stop.ThrowIfCancellationRequested();
                LocalCameraCaptureResult capture = LocalCameraCaptureService.Capture(new LocalCameraCaptureRequest
                {
                    Device = this, CameraParameters = BuildLocalCameraParameters(), SaveFiles = false,
                    FlipMode = DisplayConfig.FlipMode, Stop = stop, RequireMeasurementSession = true
                });
                using LocalFlowFrame frame = capture.Frame;
                PublishMotorMovePreview(frame, position, stop, IsCurrent);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                MQTTServiceBase.log.Warn($"[LocalMotor] Camera={Code} Position={position} capture after motor move failed.", ex);
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (!IsCurrent()) return;
                    HandyControl.Controls.Growl.Warning(string.Format(CultureInfo.CurrentCulture,
                        EngineLocalization.Get("CameraPanel_MotorMoveCaptureFailed"), position, ex.Message));
                });
            }
            finally
            {
                lock (sync)
                {
                    if (ReferenceEquals(motorMovePreview, preview)) motorMovePreview = null;
                    preview.Dispose();
                }
            }
        }

        internal void PublishMotorMovePreview(LocalFlowFrame frame, int position, CancellationToken stop, Func<bool> isCurrent)
        {
            if (stop.IsCancellationRequested || !isCurrent()) return;
            MotorPreviewScore? score = null;
            try
            {
                var evaluation = LocalAutoFocusParameters.ReadDevice(DisplayConfig)?.Evaluation ?? EvaFunc.Variance;
                score = MotorPreviewScore.Measure(frame, position, evaluation,
                    LocalCameraSession.OpenedPreviewColorOrder == Video.CameraPreviewColorOrder.Rgb);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MQTTServiceBase.log.Warn($"[LocalMotor] Camera={Code} Position={position} focus scoring failed. Keeping the captured image.", ex);
            }
            if (stop.IsCancellationRequested || !isCurrent()) return;
            if (score is { } measured)
                MQTTServiceBase.log.Info(FormattableString.Invariant($"[LocalMotor] Camera={Code} Position={position} Evaluation={measured.Evaluation} Score={measured.Score:R} ScoreModel=FocusV1"));
            // A queued image can be superseded before the dispatcher runs. Keep its score in the same snapshot.
            PublishLocalPreview(frame, source => LocalCameraPreview.Create(source, score),
                null, forceDisplay: true, focusFrame: false, isCurrent: isCurrent);
        }

        internal object? ExecuteLocalMotor(Func<LocalCameraMotorSession, int?> operation, bool allowLive = false)
            => LocalCameraSession.UseMotor(motor =>
            {
                if (operation(motor) is not int position) return null;

                double? vidPosition = null;
                try
                {
                    vidPosition = motor.ConvertVid(position);
                    return new { nPosition = position, VidPos = vidPosition };
                }
                finally
                {
                    // The position read from the drive remains valid if VID conversion fails.
                    PublishLocalMotorPosition(position, vidPosition);
                }
            }, allowLive);

        internal void PublishLocalMotorPosition(int? position, double? vidPosition)
        {
            var target = Config.MotorConfig;
            int version = LocalCameraSession.ConnectionVersion;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (IsDisposed || version != LocalCameraSession.ConnectionVersion || !ReferenceEquals(Config.MotorConfig, target)) return;
                target.SetReadout(position, vidPosition);
            });
        }

        internal MsgRecord AutoFocusLocally(AutoFocusParam template, CancellationToken stop = default, bool fineOnly = false) =>
            RunLocalAutoFocus(template, stop, fineOnly, captureEvidence: false);

        internal MsgRecord RunPanelAutoFocus(CancellationToken stop, bool fineOnly, bool hardwareRoi)
        {
            LocalAutoFocusSettings settings;
            string source;
            try
            {
                settings = ResolveDeviceFocus(fineOnly, out source) with { UseHardwareFocusRoiTest = hardwareRoi };
            }
            catch (Exception ex) { return RunLocalCommand("AutoFocus", () => throw ex); }
            return StartLocalAutoFocus(settings, stop, captureEvidence: false, source, panelResult: true);
        }

        /// <summary>Runs local autofocus and returns a detached <see cref="CameraAutoFocusEvidence"/> in the completed command.</summary>
        public MsgRecord AutoFocusLocallyWithEvidence(AutoFocusParam template, CancellationToken stop, bool fineOnly) =>
            RunLocalAutoFocus(template, stop, fineOnly, captureEvidence: true);

        /// <summary>Snapshot the panel selection before opening the camera, copying a legacy selection to this device once.</summary>
        public Func<CancellationToken, MsgRecord> PrepareSelectedAutoFocus(bool fineOnly, bool captureEvidence)
        {
            var settings = ResolveDeviceFocus(fineOnly, out string source);
            return stop => StartLocalAutoFocus(settings, stop, captureEvidence, source);
        }

        internal LocalAutoFocusSettings ResolveDeviceFocus(bool fineOnly, out string source) =>
            LocalAutoFocusParameters.ResolveSelection(DisplayConfig, PhyCamera?.Config.MotorConfig ?? Config.MotorConfig,
                LocalAutoFocusParameters.SaveDisplaySettings, out source) with { FineOnly = fineOnly };

        private MsgRecord RunLocalAutoFocus(AutoFocusParam template, CancellationToken stop, bool fineOnly, bool captureEvidence)
        {
            LocalAutoFocusSettings settings;
            try
            {
                settings = LocalAutoFocusSettings.FromTemplate(template, PhyCamera?.Config.MotorConfig ?? Config.MotorConfig) with { FineOnly = fineOnly };
            }
            catch (Exception ex) { return RunLocalCommand("AutoFocus", () => throw ex); }
            return StartLocalAutoFocus(settings, stop, captureEvidence, $"Template Name={template.Name} Id={template.Id}");
        }

        private MsgRecord StartLocalAutoFocus(LocalAutoFocusSettings settings, CancellationToken stop, bool captureEvidence, string source, bool panelResult = false)
        {
            float exposure = (float)(Config.CameraMode == CameraMode.CV_MODE ? DisplayConfig.ExpTimeR : DisplayConfig.ExpTime);
            float gain = DisplayConfig.Gain;
            bool saveResult = !captureEvidence && DisplayConfig.SaveLocalAutoFocusChart;
            string saveDirectory = DisplayConfig.LocalAutoFocusChartDirectory;
            MQTTServiceBase.log.Info($"[LocalAutoFocus] {source}");
            return RunLocalCommand("AutoFocus", () =>
            {
                List<KeyValuePair<int, double>>? curve = captureEvidence || saveResult ? new() : null;
                LocalAutoFocusResult result = ExecuteLocalAutoFocus(settings, exposure, gain, stop, showProgress: true, evidenceSamples: curve);
                stop.ThrowIfCancellationRequested();
                LocalCameraCaptureResult capture = LocalCameraCaptureService.Capture(new LocalCameraCaptureRequest
                {
                    Device = this, CameraParameters = BuildLocalCameraParameters(), SaveFiles = false, FlipMode = DisplayConfig.FlipMode, Stop = stop
                });
                CameraAutoFocusEvidence? evidence = null;
                using (capture.Frame)
                {
                    stop.ThrowIfCancellationRequested();
                    if (settings.UseHardwareFocusRoiTest)
                    {
                        var metadata = capture.Frame.Metadata;
                        MQTTServiceBase.log.Info(FormattableString.Invariant($"[LocalAutoFocusRoi] RestoredCapture Camera={Code} Width={metadata.Width} Height={metadata.Height} Bits={metadata.SourceBpp} Channels={metadata.Channels} CaptureMs={capture.CaptureTimeMs} TotalMs={capture.TotalTimeMs}"));
                    }
                    PublishLocalPreview(capture.Frame, null, forceDisplay: true, focusFrame: true);
                    if (curve != null)
                    {
                        try
                        {
                            evidence = new CameraAutoFocusEvidence(LocalCameraPreview.CreateBitmap(capture.Frame), result, curve,
                                Code, settings.Evaluation.ToString());
                        }
                        catch (Exception ex)
                        {
                            MQTTServiceBase.log.Warn($"[LocalAutoFocus] Camera={Code} evidence image could not be prepared.", ex);
                        }
                    }
                }
                if (evidence != null)
                {
                    if (captureEvidence) return evidence;
                    try
                    {
                        string path = evidence.SaveLocalResult(saveDirectory, DateTime.Now, stop);
                        MQTTServiceBase.log.Info($"[LocalAutoFocus] Result saved: {path}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        MQTTServiceBase.log.Warn($"[LocalAutoFocus] Camera={Code} result could not be saved.", ex);
                    }
                }
                // Only the camera card needs to distinguish the selected target from a drive readback.
                if (panelResult) return result;
                return new { Position = result.ResultPosition, result.Score, result.Samples, result.TotalTime, result.VidPosition };
            });
        }

        internal bool HasVisibleCameraView => _view is { IsVisible: true, Current: ViewCamera };

        internal LocalAutoFocusResult ExecuteLocalAutoFocus(LocalAutoFocusSettings settings, float exposure, float gain,
            CancellationToken stop = default, bool showProgress = false, List<KeyValuePair<int, double>>? evidenceSamples = null,
            bool previewBestPosition = false)
        {
            settings = settings.WithCameraPreferences(DisplayConfig);
            // Preview delivery coalesces frames. Tag the whole ROI run, not just its first callback.
            Guid? focusRoiSession = settings.UseHardwareFocusRoiTest ? Guid.NewGuid() : null;
            Action<LocalAutoFocusFrame>? preview = showProgress ? source =>
            {
                if (!stop.IsCancellationRequested) PublishLocalFocusPreview(source, exposure, gain, focusRoiSession);
            } : null;
            string evaluation = settings.Evaluation.ToString();
            if (showProgress) DispatchFocusView(view => view.FocusChart.BeginAutoFocus(evaluation));
            try
            {
                LocalAutoFocusResult result = LocalCameraSession.AutoFocus(settings, exposure, gain, stop, preview, (position, vid, score) =>
                {
                    if (!score.HasValue) PublishLocalMotorPosition(position, vid);
                    else
                    {
                        evidenceSamples?.Add(new(position, score.Value));
                        if (showProgress) DispatchFocusView(view => view.FocusChart.AddAutoFocusSample(position, score.Value));
                    }
                }, previewBestPosition: previewBestPosition);
                stop.ThrowIfCancellationRequested();
                if (showProgress) DispatchFocusView(view => view.FocusChart.CompleteAutoFocus(result));
                return result;
            }
            catch (OperationCanceledException)
            {
                if (showProgress) DispatchFocusView(view => view.FocusChart.EndAutoFocus(canceled: true));
                throw;
            }
            catch
            {
                if (showProgress) DispatchFocusView(view => view.FocusChart.EndAutoFocus(canceled: false));
                throw;
            }
        }

        private void DispatchFocusView(Action<ViewCamera> update)
        {
            ViewCamera? view = ExistingView;
            if (IsDisposed || view == null || !_view.IsVisible) return;
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (IsDisposed || !_view.IsVisible || !ReferenceEquals(ExistingView, view)) return;
                view.EnsureInitialized();
                update(view);
            });
        }

        internal void PublishLocalFocusPreview(LocalAutoFocusFrame source, float exposure, float gain, Guid? focusRoiSession = null)
        {
            if (IsDisposed || ExistingView == null) return;
            if (source.Pixels == IntPtr.Zero || source.Width <= 0 || source.Height <= 0 || source.Bits is not (8 or 16) || source.Channels is not (1 or 3))
                throw new InvalidOperationException("自动对焦过程图像格式无效。");
            int length = checked(source.Width * source.Height * source.Channels * (source.Bits / 8));
            LocalFrameMetadata metadata = new()
            {
                Width = source.Width, Height = source.Height, SourceBpp = source.Bits, Channels = source.Channels,
                Gain = gain, Exposure = source.Channels == 1 ? [exposure] : [exposure, exposure, exposure],
                DeviceCode = Code, PrimaryBufferKind = LocalFrameBufferKind.CvRaw, FlipMode = DisplayConfig.FlipMode
            };
            PublishLocalPreview((Pixels: source.Pixels, Length: length, Metadata: metadata),
                static raw => LocalCameraPreview.CreateFromBorrowedRaw(raw.Pixels, raw.Length, raw.Metadata),
                null, forceDisplay: true, focusFrame: true, focusRoiSession: focusRoiSession);
        }

        internal MsgRecord AutoExposeLocally(CalibrationParam? calibration)
        {
            CameraRunParam parameters = BuildLocalCameraParameters(calibration: calibration);
            string configuration;
            try { configuration = LocalCameraAutoExposure.BuildDeviceConfiguration(DisplayConfig); }
            catch (Exception ex) { return RunLocalCommand("GetAutoExpTime", () => throw ex); }
            return RunLocalCommand("GetAutoExpTime", () =>
            {
                EnsureLocalMeasurementConnected(autoConnect: false);
                return LocalCameraSession.UseOpened(handle =>
                {
                    using LocalFlowFrame frame = LocalCameraAutoExposure.MeasureFrame(this, handle, parameters, configuration);
                    PublishLocalPreview(frame, null, forceDisplay: true);
                    return new
                    {
                        ExpTime = new[] { parameters.ExpTimeR, parameters.ExpTimeG, parameters.ExpTimeB },
                        frame.FrameId, frame.Metadata.Width, frame.Metadata.Height, frame.Metadata.SourceBpp, frame.Metadata.Channels
                    };
                });
            });
        }

        internal MsgRecord CaptureLocally(double[] exposure, CalibrationParam calibration, bool autoExposure,
            Func<LocalCameraCaptureRequest, LocalCameraCaptureResult>? captureImage = null)
        {
            MySqlConnectedEndpoint? endpoint = ResultDatabaseEndpoint;
            if (!OwnsResultDatabase(endpoint)) endpoint = null;
            bool connectedWithoutOwnership = endpoint == null && WorkstationConfiguration.ConnectedEndpoint is { IsCurrent: true };

            CameraRunParam parameters = BuildLocalCameraParameters(exposure, calibration);
            string? configuration;
            try { configuration = autoExposure ? LocalCameraAutoExposure.BuildDeviceConfiguration(DisplayConfig) : null; }
            catch (Exception ex) { return RunLocalCommand("GetData", () => throw ex); }
            LocalCameraCaptureRequest request = new()
            {
                Device = this, CameraParameters = parameters, Calibration = calibration,
                IsAutoExposure = autoExposure, AutoExposureConfiguration = configuration, SaveFiles = DisplayConfig.SaveLocalCaptureFiles,
                FlipMode = DisplayConfig.FlipMode
            };
            return RunLocalCommand("GetData", () =>
            {
                EnsureLocalMeasurementConnected(autoConnect: false);
                LocalCameraCaptureResult capture = captureImage == null ? LocalCameraCaptureService.Capture(request) : captureImage(request);
                using LocalFlowFrame frame = capture.Frame;
                MeasureResultImgModel? model = null;
                string serialNumber = DateTime.Now.ToString("yyyyMMdd'T'HHmmss.fffffff");
                try
                {
                    if (connectedWithoutOwnership)
                        throw new InvalidOperationException("本地相机未绑定当前数据库，请重新选择相机后取图。");
                    if (endpoint == null)
                        return new { MasterId = 0, MasterResultType = 100 };

                    model = LocalCameraResultService.SaveInteractiveModel(endpoint, serialNumber, capture, parameters, calibration, request.IsAutoExposure);
                    frame.MasterId = model.Id;
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"保存本地相机结果失败；已采集图像仍可预览。{ex.Message}", ex);
                }
                finally
                {
                    // Live pixels can still be shown when the capture no longer belongs to the visible history.
                    bool showHistory = model != null && OwnsResultDatabase(endpoint);
                    PublishLocalPreview(frame, showHistory ? model : null, forceDisplay: true, databaseEndpoint: showHistory ? endpoint : null);
                }
                ResultMessageBus.Default.PublishPersisted(ResultRoutes.Camera, ResultKinds.Image, Code, "GetData", serialNumber, string.Empty, -1, model.Id, 100, endpoint);
                return new { MasterId = model.Id, MasterResultType = 100 };
            });
        }
    }
}
