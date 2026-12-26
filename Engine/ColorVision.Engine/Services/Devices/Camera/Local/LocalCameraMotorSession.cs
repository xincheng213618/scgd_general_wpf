using ColorVision.Core;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using log4net;
using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Globalization;
using Newtonsoft.Json.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal sealed class LocalMotorTravelLimitException(string message, int minimum, int maximum) : InvalidOperationException(message)
{
    internal int Minimum { get; } = minimum;
    internal int Maximum { get; } = maximum;
}

internal sealed record LocalMotorSettings(bool Enabled, bool CameraLinkage, FOCUS_COMMUN Controller, string Port, int BaudRate,
    int Speed, int Acceleration, int Deceleration, int HomeAcceleration, int HomeHighSpeed, int HomeLowSpeed,
    GoHome_WAY HomeWay, int HomeTimeout, int Timeout, int Minimum, int Maximum, FindFuncModel Search, bool UseVid, string VidFile)
{
    internal static LocalMotorSettings FromConfig(MotorConfig config) => new(config.IsUseMotor, config.IsCameraLinkage, config.eFOCUSCOMMUN,
        config.SzComName?.Trim().ToUpperInvariant() ?? string.Empty, config.BaudRate, config.RunSpeed, config.RunAcceleration,
        config.Deceleration, config.HomeAcceleration, config.HomeHightSpeed, config.HomeLowSpeed, config.GoHomeWay,
        config.HomeTimeout, config.DwTimeOut, config.MinPosition, config.MaxPosition, config.FindFuncModel,
        config.VID?.IsUseVID == true, config.VID?.MappingFileName ?? string.Empty);

    internal bool SupportsPowerControl => Controller is FOCUS_COMMUN.VID_SERIAL or FOCUS_COMMUN.SV6100;

    internal static bool IsValidTravel(FOCUS_COMMUN controller, int minimum, int maximum) =>
        minimum < maximum && (controller == FOCUS_COMMUN.VID_SERIAL || minimum >= 0);

    internal VidMotorSpeedParameters SpeedParameters => new(Speed, Acceleration, Deceleration, HomeAcceleration, HomeHighSpeed, HomeLowSpeed);

    internal void Validate()
    {
        if (!Enabled) return;
        if (!Enum.IsDefined(Controller) || !Regex.IsMatch(Port, @"^COM[1-9][0-9]*$") || !int.TryParse(Port.AsSpan(3), out _) || BaudRate <= 0)
            throw new ArgumentException("请配置有效的电机类型、COM 端口和波特率。");
        if (!IsValidTravel(Controller, Minimum, Maximum))
            throw new ArgumentException(EngineLocalization.Get("FocusAnalysis_InvalidTravel"));
        if (Timeout <= 0 || HomeTimeout <= 0 || !Enum.IsDefined(HomeWay) || !Enum.IsDefined(Search)
            || (Controller != FOCUS_COMMUN.VID_SERIAL && !SpeedParameters.IsValid))
            throw new ArgumentException("电机运行或回零参数、搜索方式或超时配置无效。");
    }
}

internal readonly record struct VidMotorSpeedParameters(int RunSpeed, int RunAcceleration, int Deceleration, int HomeAcceleration, int HomeHighSpeed, int HomeLowSpeed)
{
    internal bool IsValid => RunSpeed > 0 && RunAcceleration > 0 && Deceleration > 0 && HomeAcceleration > 0 && HomeHighSpeed > 0 && HomeLowSpeed > 0;

    public override string ToString() => FormattableString.Invariant($"RunSpeed={RunSpeed}, RunAcceleration={RunAcceleration}, Deceleration={Deceleration}, HomeAcceleration={HomeAcceleration}, HomeHighSpeed={HomeHighSpeed}, HomeLowSpeed={HomeLowSpeed}");
}

internal sealed record VidMotorSpeedSnapshot(Guid Id, string Port, VidMotorSpeedParameters Current);

// Pixels are borrowed only for the duration of the synchronous evaluation callback.
internal readonly record struct LocalAutoFocusFrame(IntPtr Pixels, int Width, int Height, int Bits, int Channels, bool SourceIsRgb = false)
{
    internal double Score(EvaFunc method, RoiRect roi = default)
    {
        if (Pixels == IntPtr.Zero || Width < 2 || Height < 2 || Bits is not (8 or 16) || Channels is not (1 or 3))
            throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_InvalidFrame"));
        // EvaFunc and FocusAlgorithm have different persisted numeric IDs.
        var algorithm = method switch
        {
            EvaFunc.Variance => FocusAlgorithm.Variance,
            EvaFunc.Tenengrad => FocusAlgorithm.Tenengrad,
            EvaFunc.Laplace => FocusAlgorithm.Laplacian,
            EvaFunc.CalResol => FocusAlgorithm.CalResol,
            _ => throw new ArgumentOutOfRangeException(nameof(method))
        };
        var image = new HImage { pData = Pixels, rows = Height, cols = Width, depth = Bits, channels = Channels,
            stride = checked(Width * Channels * (Bits / 8)), isDispose = true };
        double score = OpenCVMediaHelper.M_FocusScoreV1(image, algorithm, roi, SourceIsRgb ? 1 : 0);
        if (!double.IsFinite(score) || score < 0)
            throw new InvalidOperationException($"{method} · {EngineLocalization.Get("FocusAnalysis_InvalidFrame")}");
        return score;
    }
}

internal interface ILocalCameraMotorNative
{
    int Open(ref IntPtr handle, LocalMotorSettings settings);
    void Configure(IntPtr handle, LocalMotorSettings settings);
    void SetMotorScope(IntPtr handle, int minimum, int maximum);
    VidMotorSpeedParameters ReadVidSpeedParameters(IntPtr handle, int timeout);
    void WriteVidSpeedParameters(IntPtr handle, VidMotorSpeedParameters parameters);
    int PrepareVidMotor(IntPtr handle, LocalMotorSettings settings, bool requireHalt);
    int Close(IntPtr handle);
    int SetPowerEnabled(IntPtr handle, bool enabled);
    int Move(IntPtr handle, int position, int timeout);
    int PrepareVidFocusScan(IntPtr handle, int timeout, CancellationToken stop, out ulong scanId);
    int MoveVidFocusStep(IntPtr handle, ulong scanId, int position, int timeout);
    void ReleaseVidFocusScan(IntPtr handle, ulong scanId);
    int JogVid(IntPtr handle, LocalMotorSettings settings, bool towardMaximum, int speed, CancellationToken stop, Action<int?> reportSpeed);
    int? TryReadVidActualVelocity(IntPtr handle);
    int GetPosition(IntPtr handle, out int position, int timeout);
    int Home(IntPtr handle, LocalMotorSettings settings, out ushort statusWord, out int driveErrorCode);
    int Aperture(IntPtr handle, float aperture, int timeout);
    void PrepareFocus(IntPtr cameraHandle, float exposure, float gain);
    int CaptureFocusFrame(IntPtr cameraHandle, Action<LocalAutoFocusFrame> consume);
    int EvaluateFocus(IntPtr cameraHandle, EvaFunc evaluation, out double value, Action<LocalAutoFocusFrame>? preview);
}

internal sealed class LocalCameraMotorNative(Func<bool> sourceIsRgb) : ILocalCameraMotorNative
{
    // The native motor registry is process-wide and does not synchronize its map.
    private static readonly object nativeSync = new();
    public int Open(ref IntPtr handle, LocalMotorSettings settings)
    {
        lock (nativeSync) return cvCameraCSLib.CM_InitComEx(ref handle, settings.Controller, settings.Port, (uint)settings.BaudRate);
    }
    public void Configure(IntPtr handle, LocalMotorSettings settings)
    {
        lock (nativeSync)
        {
            LocalCameraMotorSession.Check(cvCameraCSLib.CM_ClearAlarm(handle), "清除电机报警");
            LocalCameraMotorSession.Check(cvCameraCSLib.CM_SetGoHomeSpeed(handle, settings.HomeAcceleration, settings.HomeHighSpeed, settings.HomeLowSpeed), "设置电机回零速度");
            LocalCameraMotorSession.Check(cvCameraCSLib.CM_SetRunSpeed(handle, settings.Speed, settings.Acceleration, settings.Deceleration), "设置电机运行速度");
            SetMotorScope(handle, settings.Minimum, settings.Maximum);
        }
    }

    public void SetMotorScope(IntPtr handle, int minimum, int maximum)
    {
        lock (nativeSync)
            LocalCameraMotorSession.Check(cvCameraCSLib.CM_SetMotorScope(handle, minimum, maximum), "设置电机行程");
    }

    public VidMotorSpeedParameters ReadVidSpeedParameters(IntPtr handle, int timeout)
    {
        lock (nativeSync)
        {
            try
            {
                LocalCameraMotorSession.Check(cvCameraCSLib.CM_GetVidMotorSpeedParameters(handle, out int runSpeed, out int runAcceleration,
                    out int deceleration, out int homeAcceleration, out int homeHighSpeed, out int homeLowSpeed, (uint)timeout), "读取 VID 电机速度参数");
                return new(runSpeed, runAcceleration, deceleration, homeAcceleration, homeHighSpeed, homeLowSpeed);
            }
            catch (EntryPointNotFoundException error)
            {
                throw new InvalidOperationException("相机驱动库缺少 VID 电机参数读取接口，请更新 ColorVision 安装。", error);
            }
        }
    }

    public void WriteVidSpeedParameters(IntPtr handle, VidMotorSpeedParameters parameters)
    {
        lock (nativeSync)
        {
            LocalCameraMotorSession.Check(cvCameraCSLib.CM_SetGoHomeSpeed(handle, parameters.HomeAcceleration, parameters.HomeHighSpeed, parameters.HomeLowSpeed), "设置电机回零速度");
            LocalCameraMotorSession.Check(cvCameraCSLib.CM_SetRunSpeed(handle, parameters.RunSpeed, parameters.RunAcceleration, parameters.Deceleration), "设置电机运行速度");
        }
    }

    public int PrepareVidMotor(IntPtr handle, LocalMotorSettings settings, bool requireHalt)
    {
        lock (nativeSync)
        {
            int result;
            try { result = cvCameraCSLib.CM_PrepareVidMotorForReconnect(handle, settings.Minimum, settings.Maximum, requireHalt); }
            catch (EntryPointNotFoundException error)
            {
                throw new InvalidOperationException("相机驱动库缺少 VID 电机安全重连接口，请更新 ColorVision 安装。", error);
            }
            return result == cvErrorDefine.CV_ERR_SUCCESS
                ? cvCameraCSLib.CM_SetMotorScope(handle, settings.Minimum, settings.Maximum)
                : result;
        }
    }

    public int Close(IntPtr handle) { lock (nativeSync) return cvCameraCSLib.CM_ShutDown(handle); }
    public int SetPowerEnabled(IntPtr handle, bool enabled) { lock (nativeSync) return cvCameraCSLib.CM_EnablePower(handle, enabled); }
    public int Move(IntPtr handle, int position, int timeout) { lock (nativeSync) return cvCameraCSLib.CM_MoveAbsPostion(handle, position, (uint)timeout); }
    public int PrepareVidFocusScan(IntPtr handle, int timeout, CancellationToken stop, out ulong scanId)
    {
        lock (nativeSync)
            return cvCameraCSLib.CM_PrepareVidFocusScan(handle, (uint)timeout, () => stop.IsCancellationRequested ? 1 : 0, out scanId);
    }
    public int MoveVidFocusStep(IntPtr handle, ulong scanId, int position, int timeout) { lock (nativeSync) return cvCameraCSLib.CM_MoveVidFocusStep(handle, scanId, position, (uint)timeout); }
    public void ReleaseVidFocusScan(IntPtr handle, ulong scanId) { lock (nativeSync) cvCameraCSLib.CM_ReleaseVidFocusScan(handle, scanId); }

    public int JogVid(IntPtr handle, LocalMotorSettings settings, bool towardMaximum, int speed, CancellationToken stop, Action<int?> reportSpeed)
    {
        lock (nativeSync)
        {
            if (stop.IsCancellationRequested) return cvErrorDefine.CV_ERR_SUCCESS;
            bool canReport = true;
            try
            {
                return cvCameraCSLib.CM_RunVidJog(handle, settings.Minimum, settings.Maximum, towardMaximum, speed,
                    (uint)settings.Timeout, () => !canReport || stop.IsCancellationRequested ? 1 : 0, velocity =>
                    {
                        if (!canReport) return;
                        try { reportSpeed(velocity); }
                        catch (Exception error)
                        {
                            canReport = false;
                            MQTTServiceBase.log.Warn("VID 实时速度回调失败，正在停止电机移动。", error);
                        }
                    });
            }
            catch (EntryPointNotFoundException error)
            {
                throw new InvalidOperationException("相机驱动库缺少 VID 连续移动接口，请更新 ColorVision 安装。", error);
            }
        }
    }

    public int? TryReadVidActualVelocity(IntPtr handle)
    {
        if (!Monitor.TryEnter(nativeSync)) return null;
        try
        {
            int result = cvCameraCSLib.CM_ReadVidActualVelocity(handle, out int velocity, 250);
            return result == cvErrorDefine.CV_ERR_SUCCESS ? velocity : null;
        }
        catch (EntryPointNotFoundException) { return null; }
        finally { Monitor.Exit(nativeSync); }
    }

    public int GetPosition(IntPtr handle, out int position, int timeout) { lock (nativeSync) return cvCameraCSLib.CM_GetPosition(handle, out position, (uint)timeout); }
    public int Home(IntPtr handle, LocalMotorSettings settings, out ushort statusWord, out int driveErrorCode)
    {
        lock (nativeSync)
        {
            try
            {
                return cvCameraCSLib.CM_GoHomeDetailed(handle, (int)settings.HomeWay, (uint)settings.HomeTimeout, out statusWord, out driveErrorCode);
            }
            catch (EntryPointNotFoundException)
            {
                statusWord = 0;
                driveErrorCode = -1;
                return cvCameraCSLib.CM_GoHomeEx(handle, (int)settings.HomeWay, (uint)settings.HomeTimeout);
            }
        }
    }
    public int Aperture(IntPtr handle, float aperture, int timeout) { lock (nativeSync) return cvCameraCSLib.CM_MoveDiaphragm(handle, aperture, (uint)timeout); }
    public void PrepareFocus(IntPtr cameraHandle, float exposure, float gain)
    {
        LocalCameraMotorSession.Check(cvCameraCSLib.CM_SetGain(cameraHandle, gain), "设置对焦增益");
        LocalCameraMotorSession.Check(cvCameraCSLib.CM_SetExpTime(cameraHandle, exposure), "设置对焦曝光");
    }
    public int EvaluateFocus(IntPtr cameraHandle, EvaFunc evaluation, out double value, Action<LocalAutoFocusFrame>? preview)
    {
        double score = 0;
        int result = CaptureFocusFrame(cameraHandle, frame =>
        {
            score = frame.Score(evaluation);
            try { preview?.Invoke(frame); }
            catch (Exception error) { MQTTServiceBase.log.Error("自动对焦过程预览失败，清晰度评价结果仍有效。", error); }
        });
        value = score;
        return result;
    }

    public int CaptureFocusFrame(IntPtr cameraHandle, Action<LocalAutoFocusFrame> consume)
    {
        Exception? failure = null;
        bool captured = false;
        cvCameraCSLib.AutoFocusFrameCallBack callback = (_, width, height, bits, channels, pixels) =>
        {
            try
            {
                consume(new(pixels, width, height, bits, channels, sourceIsRgb()));
                captured = true;
            }
            catch (Exception error) { failure = error; }
            return 1;
        };
        LocalCameraMotorSession.Check(cvCameraCSLib.CM_AutoFocusCallBackEx(cameraHandle, callback, cameraHandle), "注册自动对焦过程预览");
        try
        {
            // The camera SDK delivers one borrowed full-depth frame synchronously. Discard its legacy score.
            int result = cvCameraCSLib.CM_EvaluateFocus(cameraHandle, EvaFunc.Variance, out _);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            if (result == cvErrorDefine.CV_ERR_SUCCESS && !captured)
                throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_InvalidFrame"));
            return result;
        }
        finally
        {
            LocalCameraMotorSession.Check(cvCameraCSLib.CM_AutoFocusCallBackEx(cameraHandle, null, IntPtr.Zero), "注销自动对焦过程预览");
            GC.KeepAlive(callback);
        }
    }
}

internal enum LocalMotorState { Disabled, Disconnected, Connecting, Connected, ReadFailed, Unconfirmed, Failed, Reconnect, Unavailable, Outside }

internal readonly record struct LocalMotorStatus(LocalMotorState State, string Port, string? Detail = null)
{
    internal bool CanRead => State is LocalMotorState.Connected or LocalMotorState.ReadFailed or LocalMotorState.Unconfirmed or LocalMotorState.Outside;
}

// Commands run under the owning LocalCameraSession.SyncRoot. UI status never waits for a native call.
internal sealed partial class LocalCameraMotorSession(ILocalCameraMotorNative native)
{
    private enum PowerState { Unavailable, Enabled, Released }

    private const string VidMappingError = "读取电机 VID 映射失败，请检查映射文件和系数。";
    private static readonly ILog log = LogManager.GetLogger(typeof(LocalCameraMotorSession));
    private static readonly object ownersSync = new();
    private static readonly Dictionary<string, LocalCameraMotorSession> owners = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (int Code, string Reason)> lockedVidPorts = new(StringComparer.OrdinalIgnoreCase);
    private IntPtr handle;
    private volatile LocalMotorSettings? connection;
    private volatile bool ready;
    private volatile PowerState powerState;
    private volatile string? openError;
    private sealed record PositionIssue(LocalMotorState State, string Message);
    private volatile PositionIssue? positionIssue;

    internal bool IsReady => ready;
    internal bool PositionUnknown => positionIssue != null;

    internal LocalMotorStatus GetStatus(MotorConfig config)
    {
        string port = connection?.Port ?? config.SzComName;
        if (!config.IsUseMotor) return new(LocalMotorState.Disabled, port);
        if (openError is { } failure) return new(LocalMotorState.Unavailable, port, failure);
        if (!ready) return new(LocalMotorState.Disconnected, port);
        if (!MatchesConfiguration(config)) return new(LocalMotorState.Reconnect, port);
        return positionIssue is { } issue ? new(issue.State, port, issue.Message) : new(LocalMotorState.Connected, port);
    }

    private VidMotorSpeedSnapshot? activeVidSpeedSnapshot;

    internal bool CanEditVidMotorSpeedParameters => powerState != PowerState.Unavailable && connection?.Controller == FOCUS_COMMUN.VID_SERIAL;

    internal bool? PowerEnabled => powerState switch
    {
        PowerState.Enabled => true,
        PowerState.Released => false,
        _ => null
    };

    internal void Open(MotorConfig config)
    {
        var settings = LocalMotorSettings.FromConfig(config);
        if (connection != null) { EnsureConfiguration(config); return; }
        connection = settings;
        try
        {
            settings.Validate();
            if (!settings.Enabled) return;
            bool requireHalt = false;
            lock (ownersSync)
            {
                if (lockedVidPorts.TryGetValue(settings.Port, out var lockout))
                {
                    if (settings.Controller != FOCUS_COMMUN.VID_SERIAL || lockout.Code != cvErrorDefine.CV_ERR_MOTOR_STOP_UNCONFIRMED)
                        throw new InvalidOperationException(lockout.Reason);
                    requireHalt = true;
                }
                if (owners.TryGetValue(settings.Port, out var owner) && !ReferenceEquals(owner, this))
                    throw new InvalidOperationException($"电机端口 {settings.Port} 已由另一台本地相机占用，请先关闭该相机。");
                owners[settings.Port] = this;
            }
            Check(native.Open(ref handle, settings), "打开本地相机电机");
            if (handle == IntPtr.Zero) throw new InvalidOperationException("电机返回打开成功，但未建立句柄。");
            if (settings.Controller == FOCUS_COMMUN.VID_SERIAL)
            {
                int result = native.PrepareVidMotor(handle, settings, requireHalt);
                if (result == cvErrorDefine.CV_ERR_MOTOR_STOP_UNCONFIRMED)
                {
                    const string message = "VID 电机重连时未能确认停稳及旧目标已清除，电机保持锁定。";
                    lock (ownersSync) lockedVidPorts[settings.Port] = (result, message);
                    throw new InvalidOperationException(message);
                }
                Check(result, "初始化 VID 电机");
                if (requireHalt)
                    lock (ownersSync) lockedVidPorts.Remove(settings.Port);
            }
            else
            {
                native.Configure(handle, settings);
            }
            ready = true;
            openError = null;
            powerState = settings.SupportsPowerControl ? PowerState.Enabled : PowerState.Unavailable;
        }
        catch (Exception error)
        {
            ready = false;
            openError = error.Message;
            try { Close(); }
            catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
            connection = settings;
            openError = error.Message;
            throw;
        }
    }

    internal VidMotorSpeedSnapshot ReadVidMotorSpeedParameters()
    {
        LocalMotorSettings settings = RequireVidSpeedController();
        activeVidSpeedSnapshot = null;
        Guid id = Guid.NewGuid();
        VidMotorSpeedParameters current = ReadVidSpeedParameters(id, settings, "InitialRead");
        return activeVidSpeedSnapshot = new VidMotorSpeedSnapshot(id, settings.Port, current);
    }

    internal void CompleteVidMotorSpeedChange(VidMotorSpeedSnapshot snapshot, VidMotorSpeedParameters requested, bool approved, TimeSpan confirmationElapsed)
    {
        LocalMotorSettings settings = RequireVidSpeedController();
        if (!ReferenceEquals(activeVidSpeedSnapshot, snapshot))
            throw new InvalidOperationException("VID 电机连接或参数读取已更新，请重新读取当前值。");

        LogVidSpeedStage(snapshot.Id, settings.Port, "Confirm", approved ? "Approved" : "Declined", confirmationElapsed);
        if (!approved || requested == snapshot.Current) return;
        if (!requested.IsValid) throw new ArgumentException("电机速度和加减速度必须为正整数。", nameof(requested));

        activeVidSpeedSnapshot = null;
        long started = Stopwatch.GetTimestamp();
        bool writeAttempted = false;
        try
        {
            VidMotorSpeedParameters current = ReadVidSpeedParameters(snapshot.Id, settings, "PreWriteRead");
            if (current != snapshot.Current)
                throw new InvalidOperationException("驱动器当前速度参数在确认期间发生变化，请重新读取后再确认。");

            long writeStarted = Stopwatch.GetTimestamp();
            writeAttempted = true;
            try
            {
                native.WriteVidSpeedParameters(handle, requested);
                LogVidSpeedStage(snapshot.Id, settings.Port, "Write", "Success", Stopwatch.GetElapsedTime(writeStarted), $"Requested=[{requested}]");
            }
            catch (Exception error)
            {
                LogVidSpeedStage(snapshot.Id, settings.Port, "Write", "Failed", Stopwatch.GetElapsedTime(writeStarted), error.Message);
                throw;
            }

            VidMotorSpeedParameters readBack = ReadVidSpeedParameters(snapshot.Id, settings, "ReadBack");
            if (readBack != requested)
                throw new InvalidOperationException($"VID 电机速度参数读回不一致。下发 [{requested}]，读回 [{readBack}]。请关闭并重新连接相机。");

            LogVidSpeedStage(snapshot.Id, settings.Port, "Complete", "Verified", Stopwatch.GetElapsedTime(started));
        }
        catch (Exception error)
        {
            if (writeAttempted)
            {
                ready = false;
                openError = error.Message;
                powerState = PowerState.Unavailable;
            }
            LogVidSpeedStage(snapshot.Id, settings.Port, "Complete", "Failed", Stopwatch.GetElapsedTime(started), error.Message);
            throw;
        }
    }

    private LocalMotorSettings RequireVidSpeedController()
    {
        LocalMotorSettings settings = RequireOpen();
        if (settings.Controller != FOCUS_COMMUN.VID_SERIAL)
            throw new InvalidOperationException("当前电机不支持在线读取和设置速度参数。");
        return settings;
    }

    private VidMotorSpeedParameters ReadVidSpeedParameters(Guid id, LocalMotorSettings settings, string stage)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            VidMotorSpeedParameters result = native.ReadVidSpeedParameters(handle, settings.Timeout);
            LogVidSpeedStage(id, settings.Port, stage, "Success", Stopwatch.GetElapsedTime(started), $"Values=[{result}]");
            return result;
        }
        catch (Exception error)
        {
            LogVidSpeedStage(id, settings.Port, stage, "Failed", Stopwatch.GetElapsedTime(started), error.Message);
            throw;
        }
    }

    private static void LogVidSpeedStage(Guid id, string port, string stage, string result, TimeSpan elapsed, string? details = null)
    {
        string message = FormattableString.Invariant($"[VidMotorSpeed] Id={id:N} Port={port} Timestamp={DateTimeOffset.Now:O} Stage={stage} Result={result} ElapsedMs={elapsed.TotalMilliseconds:F1}");
        if (details != null) message += " " + details;
        if (result == "Failed") log.Warn(message);
        else log.Info(message);
    }

    internal void EnsureConfiguration(MotorConfig config, bool useTemplateTravel = false)
    {
        if (!MatchesConfiguration(config, useTemplateTravel)) throw new InvalidOperationException("电机配置已更改，请先关闭本地相机后重新连接。");
    }

    private bool MatchesConfiguration(MotorConfig config, bool useTemplateTravel = false)
    {
        LocalMotorSettings next = LocalMotorSettings.FromConfig(config);
        if (useTemplateTravel && connection is { } connected)
            next = next with { Minimum = connected.Minimum, Maximum = connected.Maximum };
        if (connection is { Controller: FOCUS_COMMUN.VID_SERIAL } running && next.Controller == FOCUS_COMMUN.VID_SERIAL)
        {
            // The live VID controller owns these six values. Saving a database copy does not replace the session.
            next = next with { Speed = running.Speed, Acceleration = running.Acceleration, Deceleration = running.Deceleration,
                HomeAcceleration = running.HomeAcceleration, HomeHighSpeed = running.HomeHighSpeed, HomeLowSpeed = running.HomeLowSpeed };
        }
        return connection == next;
    }

    private LocalMotorSettings RequireOpen()
    {
        if (handle == IntPtr.Zero || connection?.Enabled != true || !ready)
            throw new InvalidOperationException(openError == null ? "本地相机未启用或未连接电机，请配置后重新连接相机。" : $"本地电机连接失败：{openError}。请关闭相机后重新连接。");
        return connection;
    }

    internal void SetPowerEnabled(bool enabled)
    {
        var settings = RequireOpen();
        if (!settings.SupportsPowerControl) throw new InvalidOperationException(EngineLocalization.Get("此电机类型不支持切换使能。"));
        var requestedState = enabled ? PowerState.Enabled : PowerState.Released;
        if (powerState == requestedState) return;
        Check(native.SetPowerEnabled(handle, enabled), enabled ? EngineLocalization.Get("使能本地电机") : EngineLocalization.Get("解除本地电机使能"));
        powerState = requestedState;
    }

    internal LocalMotorSettings EnsureMotionAllowed()
    {
        var settings = RequireOpen();
        if (powerState == PowerState.Released) throw new InvalidOperationException(EngineLocalization.Get("本地电机已解除使能，请先恢复使能再执行电机操作。"));
        return settings;
    }

    internal int ReadPosition() => ReadPosition(RequireOpen().Timeout, "读取本地电机位置");

    private int ReadPosition(int timeout, string operation, Action? checkCompletion = null)
    {
        try
        {
            int code = native.GetPosition(handle, out int position, timeout);
            checkCompletion?.Invoke();
            Check(code, operation);
            positionIssue = null;
            return position;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            positionIssue = new(LocalMotorState.ReadFailed, error.Message);
            throw;
        }
    }

    internal int Move(int position, bool absolute)
    {
        SendMove(position, absolute);
        return ReadPosition();
    }

    private void SendMove(int position, bool absolute)
    {
        var settings = EnsureMotionAllowed();
        long target = absolute ? position : (long)ReadPosition() + position;
        if (target < int.MinValue || target > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(position), "目标位置超出电机位置接口的整数范围。");
        const string operation = "移动本地电机";
        int code = native.Move(handle, (int)target, settings.Timeout);
        if (code == cvErrorDefine.CV_ERR_MOTOR_OUT_SCOPO)
            throw new LocalMotorTravelLimitException(LocalCameraCaptureService.CreateNativeException(operation, code).Message, settings.Minimum, settings.Maximum);
        CheckMove(code, operation, settings, (int)target);
    }

    private void CheckMove(int code, string operation, LocalMotorSettings settings, int target)
    {
        // VID returns FALSE for several reasons, including a missing in-position confirmation.
        // A generic failure alone cannot establish that a travel limit was hit.
        if (code == 0 && settings.Controller == FOCUS_COMMUN.VID_SERIAL)
        {
            string message = string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("LocalMotor_MoveUnconfirmed"), target, settings.Minimum, settings.Maximum);
            positionIssue = new(LocalMotorState.Unconfirmed, message);
            throw new InvalidOperationException(message);
        }
        Check(code, operation);
    }

    internal int JogVid(bool towardMaximum, int speed, CancellationToken stop, Action<int?> reportSpeed)
    {
        var settings = EnsureMotionAllowed();
        if (settings.Controller != FOCUS_COMMUN.VID_SERIAL)
            throw new InvalidOperationException("当前电机不支持 VID 连续移动。");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(speed);

        int result = native.JogVid(handle, settings, towardMaximum, speed, stop, reportSpeed);
        if (result is cvErrorDefine.CV_ERR_MOTOR_STOP_UNCONFIRMED or cvErrorDefine.CV_ERR_MOTOR_JOG_SPEED_RESTORE_FAILED)
        {
            ready = false;
            powerState = PowerState.Unavailable;
            openError = result == cvErrorDefine.CV_ERR_MOTOR_STOP_UNCONFIRMED
                ? "无法确认 VID 电机已安全停止并清除移动指令。请在设备侧确认停止后关闭相机，再重新连接电机。"
                : "VID 电机已停止，但未能确认原运行速度已恢复。请在设备侧检查速度设置后再重启软件。";
            lock (ownersSync) lockedVidPorts[settings.Port] = (result, openError);
            log.Error($"[VidMotorHold] Port={settings.Port} Code={result} {openError}");
            throw new InvalidOperationException(openError);
        }

        Check(result, "连续移动 VID 电机");
        return ReadPosition();
    }

    internal int? TryReadVidActualVelocity() => handle != IntPtr.Zero && connection?.Controller == FOCUS_COMMUN.VID_SERIAL
        ? native.TryReadVidActualVelocity(handle)
        : null;

    internal (int Position, double? VidPosition) MoveToVid(double targetMm)
    {
        if (!double.IsFinite(targetMm)) throw new ArgumentException(EngineLocalization.Get("CameraPanel_VidMoveInvalid"), nameof(targetMm));
        var settings = EnsureMotionAllowed();
        var mapping = ReadVidMapping(settings) ?? throw new InvalidOperationException(EngineLocalization.Get("CameraPanel_VidMoveDisabled"));
        int? position;
        try { position = VidMappingCoefficients.FindFirstPosition(mapping, targetMm, settings.Minimum, settings.Maximum); }
        catch (FormatException error) { throw new InvalidOperationException(VidMappingError, error); }
        MQTTServiceBase.log.Info(FormattableString.Invariant($"[LocalMotor] Port={settings.Port} TargetVidMm={targetMm:R} MotorRange=[{settings.Minimum},{settings.Maximum}] TargetPosition={position}"));
        if (position is not int targetPosition)
            throw new LocalMotorTravelLimitException(string.Format(CultureInfo.CurrentCulture,
                EngineLocalization.Get("CameraPanel_VidMoveUnreachable"), settings.Minimum, settings.Maximum), settings.Minimum, settings.Maximum);
        int actualPosition = Move(targetPosition, absolute: true);
        return (actualPosition, ConvertVid(mapping, actualPosition));
    }

    internal int Home()
    {
        var settings = EnsureMotionAllowed();
        int code = native.Home(handle, settings, out ushort statusWord, out int driveErrorCode);
        if (code == cvErrorDefine.CV_ERR_MOTOR_GOHOME_DRIVE_FAULT)
        {
            string message = driveErrorCode >= 0
                ? string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("LocalMotor_HomingDriveFault"), driveErrorCode, statusWord)
                : string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("LocalMotor_HomingDriveFaultCodeUnavailable"), statusWord);
            throw new InvalidOperationException(message);
        }
        if (code == cvErrorDefine.CV_ERR_MOTOR_GOHOME_TIMEOUT)
        {
            throw new TimeoutException(string.Format(CultureInfo.CurrentCulture,
                EngineLocalization.Get("LocalMotor_HomingTimedOut"), settings.HomeTimeout, code));
        }
        if (code == cvErrorDefine.CV_ERR_MOTOR_GOHOME)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                EngineLocalization.Get("LocalMotor_HomingFailed"), code));
        }

        Check(code, EngineLocalization.Get("本地电机回零"));
        return ReadPosition();
    }

    internal void Aperture(double aperture)
    {
        var settings = EnsureMotionAllowed();
        if (!double.IsFinite(aperture) || aperture <= 0 || aperture > float.MaxValue) throw new ArgumentOutOfRangeException(nameof(aperture), "光圈必须为大于 0 的有限值。");
        Check(native.Aperture(handle, (float)aperture, settings.Timeout), "设置本地镜头光圈");
    }

    internal LocalAutoFocusResult AutoFocus(IntPtr cameraHandle, LocalFocusSettings focus, float exposure, float gain, CancellationToken token, out JObject? mappingSnapshot,
        Action<LocalAutoFocusFrame>? preview = null, Action<int, double?, double?>? progress = null, bool includeVid = true,
        bool previewBestPosition = false)
    {
        var settings = EnsureMotionAllowed();
        focus.Validate();
        if (!float.IsFinite(exposure) || exposure <= 0 || !float.IsFinite(gain) || gain < 0)
            throw new ArgumentException("对焦曝光须为正有限值，增益须为非负有限值。");
        token.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        var range = focus as VidRangeFocusPlan;
        if (range != null && (!includeVid || !settings.UseVid || range.VidFile != settings.VidFile ||
            range.Minimum < settings.Minimum || range.Maximum > settings.Maximum))
            throw new InvalidOperationException(EngineLocalization.Get("VidRange_Changed"));
        var vidMapping = range?.Mapping ?? (includeVid ? ReadVidMapping(settings) : null);
        // Only the original full autofocus uses the historical VID allocation after ROI restoration.
        mappingSnapshot = focus is LocalAutoFocusSettings { FineOnly: false } ? vidMapping : null;
        focus.Remaining(watch.ElapsedMilliseconds, token, "准备自动对焦");
        native.PrepareFocus(cameraHandle, exposure, gain);
        // Record the start position and let searches that depend on it plan their first move.
        int ReadFocusPosition(string operation)
        {
            int timeout = Math.Min(settings.Timeout, focus.Remaining(watch.ElapsedMilliseconds, token, operation));
            return ReadPosition(timeout, operation, () => focus.Remaining(watch.ElapsedMilliseconds, token, operation));
        }
        int initialPosition = ReadFocusPosition("读取本地电机位置");
        int sampleIndex = 0;
        double movementMs = 0, evaluationMs = 0;
        bool vidMotor = settings.Controller == FOCUS_COMMUN.VID_SERIAL;
        ulong scanId = 0;

        void MoveForFocus(int position, string operation)
        {
            long started = Stopwatch.GetTimestamp();
            int remaining = focus.Remaining(watch.ElapsedMilliseconds, token, operation);
            int timeout = Math.Min(settings.Timeout, remaining);
            int code = vidMotor ? native.MoveVidFocusStep(handle, scanId, position, timeout) : native.Move(handle, position, timeout);
            if (code == 0 && vidMotor)
            {
                int retryTimeout = Math.Min(settings.Timeout, focus.Remaining(watch.ElapsedMilliseconds, token, operation));
                MQTTServiceBase.log.Warn($"[LocalAutoFocus] {operation}失败，端口 {settings.Port}，驱动返回 {code}，重试一次（超时 {retryTimeout} ms）。");
                code = native.MoveVidFocusStep(handle, scanId, position, retryTimeout);
            }
            focus.Remaining(watch.ElapsedMilliseconds, token, operation);
            CheckMove(code, operation, settings, position);
            movementMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        double Sample(int position, int _)
        {
            if (focus is not LocalAutoFocusSettings { FineOnly: true } || position != initialPosition)
                MoveForFocus(position, $"自动对焦移动电机至 {position}");
            double? vid = progress == null ? null : ConvertVid(vidMapping, position);
            progress?.Invoke(position, vid, null);
            focus.Remaining(watch.ElapsedMilliseconds, token, "自动对焦取图评价");
            long started = Stopwatch.GetTimestamp();
            CheckFocusOperation(native.EvaluateFocus(cameraHandle, focus.Evaluation, out double value, preview), focus, watch.ElapsedMilliseconds, "自动对焦取图评价", token);
            evaluationMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            log.Info(FormattableString.Invariant($"[LocalAutoFocus] Sample Port={settings.Port} Index={++sampleIndex} TargetPosition={position} Score={value:R}"));
            progress?.Invoke(position, vid, value);
            return value;
        }

        void MoveToBest(int position, int _) => MoveForFocus(position, $"移动至最佳对焦位置 {position}");
        LocalAutoFocusResult RunSearch() => range != null
            ? VidRangeFocusSearch.Run(range, Sample, MoveToBest, token, () => watch.ElapsedMilliseconds)
            : LocalAutoFocusSearch.Run((LocalAutoFocusSettings)focus, Sample, MoveToBest, token, () => watch.ElapsedMilliseconds, initialPosition);

        LocalAutoFocusResult Search()
        {
            if (!vidMotor) return RunSearch();
            const string operation = "准备 VID 自动对焦";
            long started = Stopwatch.GetTimestamp();
            int timeout = Math.Min(settings.Timeout, focus.Remaining(watch.ElapsedMilliseconds, token, operation));
            int code = native.PrepareVidFocusScan(handle, timeout, token, out scanId);
            try
            {
                focus.Remaining(watch.ElapsedMilliseconds, token, operation);
                Check(code, operation);
                if (scanId == 0) throw new InvalidOperationException("VID 自动对焦准备失败。");
                movementMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                return RunSearch();
            }
            finally
            {
                if (scanId != 0) native.ReleaseVidFocusScan(handle, scanId);
            }
        }

        LocalAutoFocusResult SearchWithTemplateScope()
        {
            focus.Remaining(watch.ElapsedMilliseconds, token, "设置自动对焦行程");
            ExceptionDispatchInfo? focusError = null;
            LocalAutoFocusResult? result = null;
            try
            {
                native.SetMotorScope(handle, focus.Minimum, focus.Maximum);
                log.Info($"[LocalAutoFocus] Port={settings.Port} ConfiguredMotorRange=[{settings.Minimum},{settings.Maximum}] TemplateRange=[{focus.Minimum},{focus.Maximum}]");
                result = Search();
            }
            catch (Exception error)
            {
                focusError = ExceptionDispatchInfo.Capture(error);
            }
            try { native.SetMotorScope(handle, settings.Minimum, settings.Maximum); }
            catch (Exception restoreError)
            {
                ready = false;
                powerState = PowerState.Unavailable;
                openError = "恢复电机行程失败，请关闭相机后重新连接。";
                if (focusError != null) throw new AggregateException(openError, focusError.SourceException, restoreError);
                throw new InvalidOperationException(openError, restoreError);
            }
            focusError?.Throw();
            return result!;
        }

        // The template determines every focus target. Change the native software scope only if it would reject one.
        var result = focus.Minimum < settings.Minimum || focus.Maximum > settings.Maximum
            ? SearchWithTemplateScope() : Search();
        if (result.Verification is { } fit)
            log.Info(FormattableString.Invariant($"[LocalAutoFocus] Port={settings.Port} FitPosition={fit.Position} PredictedScore={fit.PredictedScore:R} MeasuredScore={fit.MeasuredScore:R} ScanBestPosition={fit.ScanBestPosition} ScanBestScore={fit.ScanBestScore:R} SelectedPosition={result.Position} ScanBestStage=Fine"));

        if (vidMapping != null && focus is not LocalAutoFocusSettings { UseMotorReadbackForVid: false })
            result = result with { ActualPosition = ReadFocusPosition("读取对焦完成后的电机实际位置") };
        if (mappingSnapshot == null)
        {
            result = result with { VidPosition = ConvertVid(vidMapping, result.MotorPosition) };
            progress?.Invoke(result.MotorPosition, result.VidPosition, null);
        }
        long totalMs = watch.ElapsedMilliseconds;
        MQTTServiceBase.log.Info(FormattableString.Invariant($"[LocalAutoFocusTiming] Port={settings.Port} HardwareRoiTest={focus.UseHardwareFocusRoiTest} StartPosition={initialPosition} Samples={result.Samples} MovementMs={movementMs:F3} EvaluationWithPreviewMs={evaluationMs:F3} TotalMs={totalMs}"));
        if (previewBestPosition && preview != null)
        {
            token.ThrowIfCancellationRequested();
            // The final search sample may come from a different position than the selected focus.
            try { Check(native.EvaluateFocus(cameraHandle, focus.Evaluation, out _, preview), "采集最佳对焦位置预览"); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                MQTTServiceBase.log.Warn("最佳对焦位置预览失败，自动对焦结果仍有效。", error);
            }
            token.ThrowIfCancellationRequested();
        }
        return result with { TotalTime = totalMs };
    }

    internal static void CheckFocusOperation(int code, LocalFocusSettings focus, long elapsedMilliseconds, string operation, CancellationToken token)
    {
        focus.Remaining(elapsedMilliseconds, token, operation);
        Check(code, operation);
    }

    internal double? ConvertVid(int position) => ConvertVid(ReadVidMapping(RequireOpen()), position);

    internal static JObject? ReadVidMapping(LocalMotorSettings settings)
    {
        if (!settings.UseVid) return null;
        try { return JObject.Parse(File.ReadAllText(settings.VidFile)); }
        catch (Exception error) { throw new InvalidOperationException(VidMappingError, error); }
    }

    internal static double? ConvertVid(JObject? mapping, int position)
    {
        if (mapping == null) return null;
        try { return VidMappingCoefficients.Evaluate(mapping, position); }
        catch (Exception error) { throw new InvalidOperationException(VidMappingError, error); }
    }

    internal void Close()
    {
        activeVidSpeedSnapshot = null;
        if (handle != IntPtr.Zero)
        {
            // On failure retain the handle and port reservation for an explicit retry.
            Check(native.Close(handle), "关闭本地相机电机");
            handle = IntPtr.Zero;
        }
        lock (ownersSync)
        {
            if (connection != null && owners.TryGetValue(connection.Port, out var owner) && ReferenceEquals(owner, this)) owners.Remove(connection.Port);
        }
        connection = null;
        ready = false;
        openError = null;
        positionIssue = null;
        powerState = PowerState.Unavailable;
    }

    internal static void Check(int code, string operation)
    {
        if (code != cvErrorDefine.CV_ERR_SUCCESS) throw LocalCameraCaptureService.CreateNativeException(operation, code);
    }
}
