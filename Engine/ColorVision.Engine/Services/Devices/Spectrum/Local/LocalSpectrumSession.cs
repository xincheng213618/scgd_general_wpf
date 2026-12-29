using ColorVision.Engine.Services.Devices.CfwPort.Local;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using cvColorVision;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Spectrum.Local;

public sealed class LocalSpectrumParameters
{
    internal const double MinimumIntegralTime = SpectrumSyncTiming.MinimumIntegralTime;
    internal const double MaximumIntegralTime = SpectrumSyncTiming.MaximumIntegralTime;

    public float IntegralTime { get; set; } = 100;
    public int NumberOfAverage { get; set; } = 1;
    public bool AutoIntegration { get; set; }
    public bool AutoInitDark { get; set; }
    public bool SelfAdaptionInitDark { get; set; }
    public bool IsWithND { get; set; }
    public bool Eqe { get; set; }
    public double AFactor { get; set; } = 1;
    public float Voltage { get; set; }
    // Capture parameters use A. The UI, persisted settings and SMU protocol use mA.
    public double Current { get; set; }
    public FlowEngineLib.SMUResultData? SMUData { get; set; }

    internal static double ToAmperes(double milliamps) => milliamps / 1000.0;

    internal void ApplySmuData(object? value)
    {
        var data = value switch { null => null, JObject json => json, JToken => null, _ => JObject.FromObject(value) };
        if (data?["V"] == null || data["V"]!.Type == JTokenType.Null || data["I"] == null || data["I"]!.Type == JTokenType.Null)
            throw new InvalidOperationException("EQE 缺少本次流程上游源表的电压、电流。请先执行源表测量，或切换为手动输入：本地光谱节点关闭“使用上游源表电压/流”，旧 EQE 节点开启“自定义电压/流”。");
        SMUData = data.ToObject<FlowEngineLib.SMUResultData>()!;
        Voltage = (float)SMUData.V;
        Current = ToAmperes(SMUData.I);
    }

    public void Validate()
    {
        SpectrumSyncTiming.ValidateIntegralTime(IntegralTime);
        if (NumberOfAverage < 1)
            throw new InvalidOperationException("平均次数至少为 1。");
        if (Eqe && (!double.IsFinite(AFactor) || AFactor <= 0 || !float.IsFinite(Voltage) || !double.IsFinite(Current) || Current <= 0))
            throw new InvalidOperationException("EQE 系数和电流必须大于 0，电压必须为有限值。");
    }

    internal LocalSpectrumParameters WithSyncFrequencyTiming(GetDataConfig settings)
    {
        if (!settings.IsSyncFrequencyEnabled) return this;

        var timing = SpectrumSyncTiming.Calculate(IntegralTime, NumberOfAverage, settings.Syncfreq, settings.SyncfreqFactor);
        var effective = (LocalSpectrumParameters)MemberwiseClone();
        effective.IntegralTime = timing.IntegralTime;
        effective.NumberOfAverage = timing.NumberOfAverage;
        return effective;
    }
}

public sealed class LocalSpectrumCapture
{
    public int MeasurementId { get; set; }
    public DateTime CapturedAt { get; init; } = DateTime.Now;
    public string DeviceCode { get; set; } = string.Empty;
    public float IntegralTime { get; init; }
    public COLOR_PARA Data { get; init; }
    public COLOR_PARA_EQE? EqeData { get; init; }
    public double? LuminousEfficacy { get; init; }

    internal JObject? CreateFlowEqeData()
    {
        if (EqeData is not { } eqe) return null;
        var result = JObject.FromObject(eqe);
        foreach (var field in result.Properties())
            if (field.Value.Type == JTokenType.Float && !double.IsFinite(field.Value.Value<double>())) field.Value = JValue.CreateNull();
        result[nameof(COLOR_PARA_EQE.dP)] = LuminousEfficacy;
        return result;
    }
    public string? AcquisitionParametersJson { get; set; }
    public int? NDPort { get; internal set; }
    internal int? EffectiveAverageCount { get; set; }
    internal bool UsedSyncFrequency { get; set; }
    internal LocalSpectrumNd.Calibration? NdCalibration { get; set; }
}

internal interface ILocalSpectrumNative
{
    IntPtr Create(int type, Spectrometer.Emission_CallBack callback);
    int Init(IntPtr handle, int port, int baud, string? gaolitongUsbSerial);
    int SerialNumber(IntPtr handle, StringBuilder serial);
    int Close(IntPtr handle);
    int Release(IntPtr handle);
    int LoadWavelength(IntPtr handle, string path);
    int LoadMagnitude(IntPtr handle, string path);
    int Configure(IntPtr handle, SetEmissionSP100Config config);
    int ConfigureSmoothing(IntPtr handle, SpectrumSmoothingMethod method, int filterWidth);
    int AutoTime(IntPtr handle, ref float time, ConfigSpectrum config, CancellationToken cancellationToken);
    int CaptureRaw(IntPtr handle, float time, int average, float[] data, out int sampleCount);
    LocalSpectrumCapture Capture(IntPtr handle, LocalSpectrumParameters parameters, GetDataConfig settings, float[] dark);
}

internal sealed class LocalSpectrumNative : ILocalSpectrumNative
{
    public IntPtr Create(int type, Spectrometer.Emission_CallBack callback) => Spectrometer.CM_CreateEmission(type, callback);
    public int Init(IntPtr h, int port, int baud, string? gaolitongUsbSerial) => gaolitongUsbSerial == null
        ? Spectrometer.CM_Emission_Init(h, port, baud)
        : Spectrometer.CM_Emission_InitGaolitongUsb(h, gaolitongUsbSerial);
    public int SerialNumber(IntPtr h, StringBuilder serial) => Spectrometer.CM_GetSpectrSerialNumber(h, serial);
    public int Close(IntPtr h) => Spectrometer.CM_Emission_Close(h);
    public int Release(IntPtr h) => Spectrometer.CM_ReleaseEmission(h);
    public int LoadWavelength(IntPtr h, string path) => Spectrometer.CM_Emission_LoadWavaLengthFile(h, path);
    public int LoadMagnitude(IntPtr h, string path) => Spectrometer.CM_Emission_LoadMagiudeFile(h, path);
    public int Configure(IntPtr h, SetEmissionSP100Config c) => Spectrometer.CM_SetEmissionSP100(h, c.IsEnabled, c.nStartPos, c.nEndPos, c.dMeanThreshold);
    public int ConfigureSmoothing(IntPtr h, SpectrumSmoothingMethod method, int filterWidth) => SpectrumSmoothing.Configure(h, method, filterWidth);
    public int AutoTime(IntPtr h, ref float time, ConfigSpectrum c, CancellationToken cancellationToken)
        => Spectrometer.CM_Emission_GetAutoTimeCancelable(h, ref time, c.MaxIntegralTime, c.BeginIntegralTime, c.Saturation, () => cancellationToken.IsCancellationRequested ? 1 : 0);
    public int CaptureRaw(IntPtr h, float time, int average, float[] data, out int sampleCount)
        => Spectrometer.CaptureRawSamples(h, time, average, data, out sampleCount);

    public LocalSpectrumCapture Capture(IntPtr h, LocalSpectrumParameters p, GetDataConfig settings, float[] dark)
    {
        float start = p.Eqe ? SpectrumCalibrationGrid.Start : settings.SetWL1;
        float end = p.Eqe ? SpectrumCalibrationGrid.End : settings.SetWL2;
        COLOR_PARA result = new() { fPL = new float[10000], fRi = new float[15] };
        int code = Spectrometer.CM_Emission_GetData(h, TRIGGER_MODE.SOFTWARE_SYNCHRONOUS, p.IntegralTime, p.NumberOfAverage, settings.FilterBW, dark, 0, 0, start, end, ref result);
        LocalSpectrumSession.Check(code, p.Eqe ? "EQE 采集" : "光谱采集");
        return p.Eqe ? CreateEqeCapture(result, p) : new() { IntegralTime = p.IntegralTime, Data = SpectrumColorRendering.Apply(result) };
    }

    internal static LocalSpectrumCapture CreateEqeCapture(COLOR_PARA data, LocalSpectrumParameters parameters)
    {
        const double planckTimesLightSpeed = 6.62607015e-34 * 299792458.0;
        const double elementaryCharge = 1.602176634e-19;
        const double stepNm = SpectrumCalibrationGrid.Interval;

        // Apply the optical factor to the measured Y and spectral coefficient as in the former EQE result.
        data.fPlambda = (float)(data.fPlambda * parameters.AFactor);
        data.fPL = data.fPL.AsSpan(0, SpectrumCalibrationGrid.Count).ToArray();
        float luminousFlux = (float)(data.fCIEy * parameters.AFactor);
        double radiantFlux = 0;
        double photonsPerSecond = 0;
        for (int i = 0; i < data.fPL.Length; i++)
        {
            double wavelengthMetres = (SpectrumCalibrationGrid.Start + stepNm * i) * 1e-9;
            double spectralPower = data.fPlambda * data.fPL[i];
            double power = spectralPower * stepNm;
            radiantFlux += power;
            photonsPerSecond += power / (planckTimesLightSpeed / wavelengthMetres);
        }

        double? efficacy = SpectrumLuminousEfficacy.Calculate(luminousFlux, parameters.Voltage, parameters.Current);
        var eqe = new COLOR_PARA_EQE
        {
            fx = data.fx, fy = data.fy, fu = data.fu, fv = data.fv,
            fCCT = data.fCCT, dC = data.dC, fLd = data.fLd, fPur = data.fPur,
            fLp = data.fLp, fHW = data.fHW, fLav = data.fLav, fRa = data.fRa,
            fRR = data.fRR, fGR = data.fGR, fBR = data.fBR, fIp = data.fIp,
            fPh = data.fPh, fPhe = data.fPhe, fPlambda = data.fPlambda,
            fSpect1 = data.fSpect1, fSpect2 = data.fSpect2, fInterval = data.fInterval, fPL = data.fPL.ToArray(),
            dIm = luminousFlux, dW = radiantFlux,
            dEqe = parameters.Current == 0 ? 0 : photonsPerSecond / (parameters.Current / elementaryCharge),
            dVoltage = parameters.Voltage, dCurrent = parameters.Current,
            dP = efficacy ?? 0 // Compatibility projection for the published struct.
        };

        // These fields were absent from the EQE capture structure and defaulted to zero in the common result.
        data.fCIEx = data.fCIEy = data.fCIEz = 0;
        data.fCIEx_2015 = data.fCIEy_2015 = data.fCIEz_2015 = 0;
        data.fx_2015 = data.fy_2015 = data.fu_2015 = data.fv_2015 = 0;
        return new() { IntegralTime = parameters.IntegralTime, Data = SpectrumColorRendering.Apply(data), EqeData = eqe, LuminousEfficacy = efficacy };
    }
}

internal sealed class LocalSpectrumSession : IDisposable
{
    private const int AlreadyClosedErrorCode = -13006;
    // A driver which failed release may still invoke its callback; retain its managed target until process exit.
    private static readonly List<LocalSpectrumSession> QuarantinedSessions = [];
    private static readonly ILog Log = LogManager.GetLogger(typeof(LocalSpectrumSession));
    private readonly object gate = new();
    private readonly ILocalSpectrumNative native;
    private readonly LocalSpectrumShutter shutter;
    private readonly LocalSpectrumNd nd;
    private SpectrumAdaptiveDarkStore? adaptiveDarkStore;
    private SpectrumAdaptiveDarkStore DarkStore => adaptiveDarkStore ??= new();
    private readonly Action<ConfigSpectrum> ensureLicenseAvailable;
    private readonly Spectrometer.Emission_CallBack callback = (_, _) => 1;
    private IntPtr handle;
    private SpectrometerDriverLease? lease;
    private ConfigSpectrum? openedConfig;
    private sealed record DarkSpectrum(float[] Samples, int? Count, float IntegralTime, int NumberOfAverage)
    {
        public static DarkSpectrum Empty() => new(new float[10000], null, 0, 0);
        public SpectrumMeasuredDark AsMeasured(int deviceType) => new(deviceType, IntegralTime, NumberOfAverage, Samples.AsMemory(0, Count!.Value));
    }
    private DarkSpectrum measuredDark = DarkSpectrum.Empty();
    private string? measuredDarkLoadFailure;
    private bool disposed;
    private bool quarantined;
    private SpectrumAdaptiveDarkTable? adaptiveDarkTable;
    private string? adaptiveDarkLoadFailure;
    public bool IsOpen { get { lock (gate) return handle != IntPtr.Zero && !quarantined; } }
    public bool IsQuarantined { get { lock (gate) return quarantined; } }

    internal LocalSpectrumSession(ILocalSpectrumNative? native = null, Action<ConfigSpectrum>? ensureLicenseAvailable = null,
        LocalSpectrumShutter? shutter = null, LocalSpectrumNd? nd = null, SpectrumAdaptiveDarkStore? adaptiveDarkStore = null)
    {
        this.native = native ?? new LocalSpectrumNative();
        this.shutter = shutter ?? new LocalSpectrumShutter();
        this.nd = nd ?? new LocalSpectrumNd();
        this.adaptiveDarkStore = adaptiveDarkStore;
        this.ensureLicenseAvailable = ensureLicenseAvailable ?? (_ => { });
    }

    public void Open(ConfigSpectrum config, LocalSpectrumOpticalScope? opticalScope = null, LocalSpectrumLicenseSource? licenseSource = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (quarantined) throw new InvalidOperationException("光谱仪释放失败，请重启程序后再连接。");
            if (handle != IntPtr.Zero) return;
            if (licenseSource != null) LocalSpectrumLicense.ValidateSerialNumber(config.SN);
            else if (string.IsNullOrWhiteSpace(config.SN)) throw new InvalidOperationException("请先选择物理光谱仪的 SN。");
            ConfigSpectrum snapshot = JsonConvert.DeserializeObject<ConfigSpectrum>(JsonConvert.SerializeObject(config))!;
            opticalScope?.EnsureCurrent();
            lease = SpectrometerDriverLease.TryAcquire() ?? throw new InvalidOperationException("本机光谱仪驱动正在被其他光谱窗口或设备占用，请先断开该连接。");
            DateTime? licenseExpiry;
            try
            {
                opticalScope?.EnsureCurrent();
                licenseExpiry = licenseSource?.Prepare(snapshot.SN);
                opticalScope?.EnsureCurrent();
                licenseSource?.EnsureCurrent();
            }
            catch
            {
                // Licence preparation takes place before opening any native connection.
                lease.Dispose();
                lease = null;
                throw;
            }

            try
            {
                handle = native.Create((int)snapshot.SpectrometerType, callback);
                if (handle == IntPtr.Zero) throw new InvalidOperationException("创建本地光谱仪失败，请检查驱动和许可证。");
                _ = int.TryParse(snapshot.ComPort, out int port);
                string? usbSerial = snapshot.SpectrometerType == Configs.SpectrometerType.Gaolitong && port <= 0 ? snapshot.SN.Trim() : null;
                Check(native.Init(handle, port, snapshot.BaudRate, usbSerial), "连接光谱仪");
                var serial = new StringBuilder(1024);
                Check(native.SerialNumber(handle, serial), "读取光谱仪 SN");
                if (!string.Equals(serial.ToString().Trim(), snapshot.SN.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"实际连接的光谱仪 SN 为 {serial}，与所选 {snapshot.SN} 不一致。");
                if (snapshot.SpectrometerType == Configs.SpectrometerType.CMvSpectra && snapshot.SetEmissionSP100Config.IsEnabled)
                    Check(native.Configure(handle, snapshot.SetEmissionSP100Config), "设置 SP100");
                openedConfig = snapshot;
                if (licenseSource == null) ensureLicenseAvailable(snapshot);
                else
                {
                    licenseSource.EnsureCurrent();
                    LocalSpectrumLicense.EnsureNotExpired(licenseExpiry, licenseSource.SkipValidation, DateTime.Now);
                }
                // Only the direct wheel belongs to this connection. A bound wheel is read by the operation that uses it.
                if (snapshot.NDConfig.HasDirectWheel)
                {
                    using var operation = nd.Acquire(snapshot.NDConfig, opticalScope);
                    operation.GetPort();
                }
                try
                {
                    if (DarkStore.LoadMeasured(snapshot.SN.Trim()) is { } restored && restored.DeviceType == (int)snapshot.SpectrometerType)
                    {
                        float[] buffer = new float[10000];
                        restored.Samples.Span.CopyTo(buffer);
                        measuredDark = new(buffer, restored.Samples.Length, restored.IntegralTime, restored.NumberOfAverage);
                        Log.Info($"本地光谱仪 {snapshot.SN} 恢复实采暗谱，积分时间={restored.IntegralTime} ms，平均={restored.NumberOfAverage}，点数={restored.Samples.Length}");
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or FormatException)
                {
                    measuredDarkLoadFailure = $"读取光谱仪 {snapshot.SN} 的暗谱失败，请重新校零或重置。{ex.Message}";
                    Log.Warn(measuredDarkLoadFailure, ex);
                }
                try
                {
                    adaptiveDarkTable = DarkStore.Load(snapshot.SN.Trim());
                    if (adaptiveDarkTable == null && !measuredDark.Count.HasValue && measuredDarkLoadFailure == null)
                        Log.Info($"本地光谱仪 {snapshot.SN} 无已保存的暗谱，首次使用请遮光校零。");
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or FormatException)
                {
                    adaptiveDarkLoadFailure = $"读取光谱仪 {snapshot.SN} 的自适应暗表失败，请重新校零或重置。";
                    Log.Warn(adaptiveDarkLoadFailure, ex);
                }
                opticalScope?.EnsureCurrent();
                licenseSource?.EnsureCurrent();
            }
            catch (Exception failure)
            {
                try { Close(); }
                catch (Exception cleanup) { throw new AggregateException("打开光谱仪失败，清理连接时也遇到错误。", failure, cleanup); }
                throw;
            }
        }
    }

    public LocalSpectrumCapture Capture(LocalSpectrumParameters parameters, ConfigSpectrum config, CancellationToken cancellationToken = default,
        LocalSpectrumOpticalScope? opticalScope = null, bool singleMeasurement = false)
    {
        lock (gate)
        {
            EnsureOpen(config);
            cancellationToken.ThrowIfCancellationRequested();
            parameters.Validate();
            if (parameters.SelfAdaptionInitDark && adaptiveDarkTable == null)
                throw new InvalidOperationException(EngineLocalization.Get(adaptiveDarkLoadFailure != null
                    ? "自适应暗表加载失败。请重新执行“自适应校零”。"
                    : "尚未建立自适应暗表。请先执行“自适应校零”。"));
            // Legacy flows can set both flags. Forced adaptive correction never acquires a dark frame.
            bool captureDark = parameters.AutoInitDark && !parameters.SelfAdaptionInitDark;
            if (!captureDark && adaptiveDarkTable == null && !measuredDark.Count.HasValue
                && (measuredDarkLoadFailure ?? adaptiveDarkLoadFailure) is string loadError)
                throw new InvalidOperationException(loadError);
            opticalScope?.EnsureCurrent();
            // Freeze the selection and width together while native calls run; the UI can edit the live config.
            var configured = config.GetDataConfig;
            var settings = new GetDataConfig
            {
                SmoothingMethod = configured.SmoothingMethod,
                FilterBW = configured.FilterBW,
                IsSyncFrequencyEnabled = configured.IsSyncFrequencyEnabled,
                Syncfreq = configured.Syncfreq,
                SyncfreqFactor = configured.SyncfreqFactor,
                SetWL1 = configured.SetWL1,
                SetWL2 = configured.SetWL2
            };
            if (parameters.Eqe && settings.IsSyncFrequencyEnabled) throw new NotSupportedException("本地 EQE 采集暂不支持同步频率模式。");
            if (!parameters.Eqe && SpectrumCalibrationGrid.ValidateRange(settings.SetWL1, settings.SetWL2) is string rangeError)
                throw new InvalidOperationException(rangeError);
            SpectrumSmoothing.Validate(settings.SmoothingMethod, settings.FilterBW);
            var effective = parameters.AutoIntegration ? parameters : parameters.WithSyncFrequencyTiming(settings);
            // A bound wheel opens on the first read. Never skip a wheel needed to physically block the light.
            bool needsNdForDark = captureDark && (!config.IsShutterEnable || SharesNdShutter(config, opticalScope))
                && UsesNdDarkPath(config, opticalScope);
            using var ndOperation = AcquireMeasurementNd(config, opticalScope, singleMeasurement && !needsNdForDark, cancellationToken, out int? observed);
            var dual = observed.HasValue ? opticalScope?.DualWheel : null;
            bool autoNd = observed.HasValue && parameters.AutoIntegration && parameters.IsWithND && config.NDConfig.IsNDPort;
            int? confirmedNd = dual == null ? observed : dual.ConfirmedNdPort(observed!.Value);
            int[]? autoPorts = autoNd ? GetAutoNdPorts(config, opticalScope) : null;
            int? ndPort = confirmedNd ?? dual?.InitialNdTarget(config, autoPorts);
            LocalSpectrumNd.Calibration? calibration = ndPort.HasValue ? LocalSpectrumNd.ResolveCalibration(config, ndPort.Value,
                allowUnassociated: dual == null && config.NDConfig.HasBoundWheel && !autoNd) : null;
            if (confirmedNd == null && ndPort is int target)
            {
                cancellationToken.ThrowIfCancellationRequested();
                opticalScope!.EnsureCurrent();
                observed = ndOperation!.SetPort(target);
                if (observed != target) throw new InvalidOperationException($"ND 未确认到达初始孔位 {target}，实际孔位为 {observed}。");
                Log.Info($"本地光谱仪 {config.Code} 本次连接首次确认 ND 孔位 {target}，标定分组 {calibration!.GroupName}。");
                cancellationToken.ThrowIfCancellationRequested();
            }
            string wave = calibration?.WavelengthFile ?? ResolvePath(config.WavelengthFile), magnitude = calibration?.MagnitudeFile ?? ResolvePath(config.MaguideFile);
            int wavelengthCount = calibration?.WavelengthCount ?? 0;
            if (calibration == null && DeviceSpectrum.ValidateMeasurementCalibrationFiles(wave, magnitude, out wavelengthCount) is string error)
                throw new InvalidOperationException(error);
            using var lightPathOperation = config.IsShutterEnable && !SharesNdShutter(config, opticalScope)
                ? shutter.AcquireOperation(config.ShutterCfg, opticalScope) : null;
            opticalScope?.EnsureCurrent();
            Check(native.ConfigureSmoothing(handle, settings.SmoothingMethod, settings.FilterBW), "设置光谱平滑算法");
            if (openedConfig!.SpectrometerType == Configs.SpectrometerType.CMvSpectra &&
                (config.SetEmissionSP100Config.IsEnabled || openedConfig.SetEmissionSP100Config.IsEnabled))
            {
                // Remember what the driver received, independent of subsequent edits to the live object.
                var sp100 = config.SetEmissionSP100Config;
                var applied = new SetEmissionSP100Config
                {
                    IsEnabled = sp100.IsEnabled,
                    nStartPos = sp100.nStartPos,
                    nEndPos = sp100.nEndPos,
                    dMeanThreshold = sp100.dMeanThreshold
                };
                Check(native.Configure(handle, applied), "设置 SP100");
                openedConfig.SetEmissionSP100Config = applied;
            }
            Check(native.LoadWavelength(handle, wave), "加载波长校正");
            Check(native.LoadMagnitude(handle, magnitude), "加载幅度校正");
            int? initialNdPort = ndPort;
            // Keep a newly captured zero provisional until the light capture and optical checks succeed.
            DarkSpectrum? capturedDark = null;
            bool ndMoveAttempted = false;
            bool confirmSerialLight = parameters.AutoIntegration && captureDark && config.IsShutterEnable && !config.ShutterCfg.UseFilterWheel;
            try
            {
                if (parameters.AutoIntegration)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    opticalScope?.EnsureCurrent();
                    // The blade may still be blocking light after a direction change.
                    if (confirmSerialLight)
                        shutter.SetTransmitting(true, config.ShutterCfg, opticalScope);
                    else if (dual != null && captureDark && observed != dual.MeasurementPort)
                        ndOperation!.SetPort(dual.MeasurementPort);

                    float time = autoPorts != null
                        ? FindNdAutoTime(ndOperation!, initialNdPort!.Value, autoPorts, config, cancellationToken, ref ndMoveAttempted, opticalScope)
                        : FindAutoTime(config, cancellationToken, opticalScope);
                    if (autoPorts != null)
                    {
                        int confirmed = ndOperation!.GetPort();
                        ndPort = dual == null ? confirmed : dual.ConfirmedNdPort(confirmed)
                            ?? throw new InvalidOperationException("自动换档后无法确认 ND 轮档位，请检查滤色轮连接。");
                        calibration = LocalSpectrumNd.ResolveCalibration(config, ndPort.Value)!;
                        wave = calibration.WavelengthFile;
                        magnitude = calibration.MagnitudeFile;
                        wavelengthCount = calibration.WavelengthCount;
                        Check(native.LoadWavelength(handle, wave), "加载 ND 波长校正");
                        Check(native.LoadMagnitude(handle, magnitude), "加载 ND 幅度校正");
                    }
                    parameters.IntegralTime = time;
                    parameters.Validate();
                    effective = parameters.WithSyncFrequencyTiming(settings);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (captureDark)
                    capturedDark = CaptureDark(effective, config, needsNdForDark ? ndOperation : null, opticalScope, cancellationToken);
                var (measurementDark, darkSource) = ResolveMeasurementDark(effective, wavelengthCount, capturedDark, singleMeasurement);
                cancellationToken.ThrowIfCancellationRequested();
                opticalScope?.EnsureCurrent();
                var result = native.Capture(handle, effective, settings, measurementDark.Samples);
                if (confirmSerialLight)
                    Log.Info($"本地光谱仪 {config.Code} 自动积分后校零，正式采集积分时间={effective.IntegralTime} ms，峰值={result.Data.fIp}");
                result.EffectiveAverageCount = effective.NumberOfAverage;
                result.UsedSyncFrequency = settings.IsSyncFrequencyEnabled;
                result.NDPort = ndPort;
                result.NdCalibration = calibration;
                result.AcquisitionParametersJson = JsonConvert.SerializeObject(new
                {
                    Parameters = parameters, Acquisition = settings,
                    Dark = new { Source = darkSource, measurementDark.IntegralTime, measurementDark.Count },
                    config.SN, NDPort = ndPort, WavelengthFile = wave, MagnitudeFile = magnitude
                });
                if (capturedDark != null)
                {
                    opticalScope?.EnsureCurrent();
                    // Stopping during the final exposure keeps the completed result and the previous zero.
                    try { SaveMeasuredDark(capturedDark, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                }
                if (Log.IsInfoEnabled && result.EqeData is { } eqe)
                    Log.Info($"本地光谱仪 {config.SN} EQE，积分时间={effective.IntegralTime} ms，平均={effective.NumberOfAverage}，峰值={eqe.fIp}，暗谱={darkSource}，暗谱积分时间={measurementDark.IntegralTime} ms，AFactor={effective.AFactor}，dIm={eqe.dIm} lm");
                return result;
            }
            catch (Exception failure) when (ndMoveAttempted)
            {
                if (initialNdPort is not int port) throw;
                try
                {
                    if (ndOperation!.RestorePort(port) != port)
                        throw new InvalidOperationException("ND 未确认到达初始孔位。");
                }
                catch (Exception restoreFailure)
                {
                    throw new InvalidOperationException($"ND 自动积分后恢复初始孔位 {port} 失败，请检查光路。", new AggregateException(failure, restoreFailure));
                }
                throw;
            }
        }
    }

    private ILocalSpectrumNdOperation? AcquireMeasurementNd(ConfigSpectrum config, LocalSpectrumOpticalScope? scope,
        bool optional, CancellationToken cancellation, out int? observed)
    {
        observed = null;
        if (!config.NDConfig.HasConfiguredWheel) return null;
        ILocalSpectrumNdOperation? operation = null;
        try
        {
            // Acquiring a lease can also wait for a local connection that is already opening.
            operation = nd.Acquire(config.NDConfig, scope);
            observed = operation.GetPort();
            return operation;
        }
        catch (InvalidOperationException failure) when (optional && config.NDConfig is { HasBoundWheel: true, IgnoreBoundWheelOpenFailure: true }
            && failure is LocalCfwPortOpenException or { InnerException: LocalCfwPortOpenException })
        {
            cancellation.ThrowIfCancellationRequested();
            scope?.EnsureCurrent();
            Log.Warn($"本地光谱仪 {config.Code} 单次采集沿用当前标定，跳过 ND 孔位确认和换档。{failure.Message}");
            return null;
        }
        finally
        {
            if (!observed.HasValue) operation?.Dispose();
        }
    }

    public void Dark(LocalSpectrumParameters p, ConfigSpectrum c, LocalSpectrumOpticalScope? opticalScope = null,
        CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureOpen(c);
            p.Validate();
            var settings = c.GetDataConfig;
            var effective = p.WithSyncFrequencyTiming(settings);
            opticalScope?.EnsureCurrent();
            using var ndOperation = UsesNdDarkPath(c, opticalScope) ? nd.Acquire(c.NDConfig, opticalScope) : null;
            var captured = CaptureDark(effective, c, ndOperation, opticalScope, cancellationToken);
            SaveMeasuredDark(captured, cancellationToken);
        }
    }

    private (DarkSpectrum Dark, string Source) ResolveMeasurementDark(LocalSpectrumParameters p, int wavelengthCount,
        DarkSpectrum? capturedDark, bool singleMeasurement)
    {
        // A new measurement will also be saved, even when the adaptive table supplies this exposure.
        if (capturedDark != null && SpectrumCalibrationFileValidator.ValidateDarkSampleCount(capturedDark.Count, wavelengthCount) is string error)
            throw new InvalidOperationException(error);
        string? reason = null;
        if (adaptiveDarkTable != null)
        {
            var buffer = new float[10000];
            int code = adaptiveDarkTable.Read(p.IntegralTime, buffer, out int sampleCount);
            if (code == 0)
            {
                if (p.SelfAdaptionInitDark)
                    throw new InvalidOperationException(EngineLocalization.Format($"本次积分时间 {p.IntegralTime} ms 超出自适应暗表范围 {adaptiveDarkTable.MinimumIntegrationTimeMs}–{adaptiveDarkTable.MaximumIntegrationTimeMs} ms。请调整积分时间，或扩大范围后重新执行“自适应校零”。"));
                if (singleMeasurement && capturedDark == null && !measuredDark.Count.HasValue && measuredDarkLoadFailure == null)
                    return (measuredDark, "None");
                reason = "当前积分时间超出自适应暗表范围。";
            }
            else
            {
                Check(code, "光谱校零");
                if (SpectrumCalibrationFileValidator.ValidateDarkSampleCount(sampleCount, wavelengthCount) is not string mismatch)
                    return (new(buffer, sampleCount, p.IntegralTime, p.NumberOfAverage), "Adaptive");
                if (p.SelfAdaptionInitDark)
                    throw new InvalidOperationException(EngineLocalization.Format($"自适应暗表有 {sampleCount} 个采样点，当前波长标定有 {wavelengthCount} 个点。请核对标定后重新执行“自适应校零”。"));
                reason = mismatch;
            }
        }
        // Use the measured samples as recorded, without scaling them to the current exposure.
        if (capturedDark == null)
        {
            if (measuredDarkLoadFailure != null) throw new InvalidOperationException(measuredDarkLoadFailure);
            if (SpectrumCalibrationFileValidator.ValidateDarkSampleCount(measuredDark.Count, wavelengthCount) is string countError)
                throw new InvalidOperationException(countError);
        }
        var measured = capturedDark ?? measuredDark;
        if (reason == null) return (measured, measured.Count.HasValue ? "Measured" : "None");
        if (!measured.Count.HasValue)
            throw new InvalidOperationException(reason + "没有可用的实采暗谱，请先遮光校零。");
        Log.Warn($"本地光谱仪 {openedConfig!.SN} {reason} 使用实采暗谱，暗谱积分时间={measured.IntegralTime} ms，测量积分时间={p.IntegralTime} ms。");
        return (measured, "MeasuredFallback");
    }

    private DarkSpectrum CaptureDark(LocalSpectrumParameters p, ConfigSpectrum c, ILocalSpectrumNdOperation? ndOperation,
        LocalSpectrumOpticalScope? opticalScope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var buffer = new float[10000];
        int count = 0;
        using var lightPathOperation = c.IsShutterEnable && !SharesNdShutter(c, opticalScope)
            ? shutter.AcquireOperation(c.ShutterCfg, opticalScope) : null;
        WithDarkPath(c, ndOperation, () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            opticalScope?.EnsureCurrent();
            Check(native.CaptureRaw(handle, p.IntegralTime, p.NumberOfAverage, buffer, out count), "光谱校零");
            if (Log.IsInfoEnabled && count > 0 && c.IsShutterEnable && !c.ShutterCfg.UseFilterWheel)
                Log.Info($"本地光谱仪 {c.Code} 采暗，积分时间={p.IntegralTime} ms，暗谱峰值={buffer.Take(count).Max()}");
        }, opticalScope);
        cancellationToken.ThrowIfCancellationRequested();
        opticalScope?.EnsureCurrent();
        return new(buffer, count, p.IntegralTime, p.NumberOfAverage);
    }

    private void SaveMeasuredDark(DarkSpectrum captured, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = openedConfig!;
        try
        {
            DarkStore.SaveMeasured(config.SN.Trim(), captured.AsMeasured((int)config.SpectrometerType), cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException($"保存暗谱失败，保留上一次校零数据。{ex.Message}", ex);
        }
        measuredDark = captured;
        measuredDarkLoadFailure = null;
        Log.Info($"本地光谱仪 {config.SN} 保存实采暗谱，积分时间={captured.IntegralTime} ms，平均={captured.NumberOfAverage}，点数={captured.Count}");
    }

    internal sealed record DarkTableSnapshot(string SerialNumber, SpectrumMeasuredDark? Measured,
        SpectrumAdaptiveDarkTable? Table, bool LoadFailed, bool TableLoadFailed);

    internal DarkTableSnapshot GetDarkTable(ConfigSpectrum config)
    {
        if (!Monitor.TryEnter(gate))
            throw new InvalidOperationException(EngineLocalization.Get("本地光谱仪正在操作，请完成或停止当前采集后再试。"));
        try
        {
            EnsureOpen(config);
            return new(openedConfig!.SN.Trim(), measuredDark.Count.HasValue ? measuredDark.AsMeasured((int)openedConfig.SpectrometerType) : null,
                adaptiveDarkTable, measuredDarkLoadFailure != null, adaptiveDarkLoadFailure != null);
        }
        finally { Monitor.Exit(gate); }
    }

    public void ResetDark(ConfigSpectrum config, DarkTableSnapshot expected)
    {
        lock (gate)
        {
            // Calibration replaces the sample buffer or table. Do not clear a newer calibration after confirmation.
            if (GetDarkTable(config) != expected)
                throw new InvalidOperationException(EngineLocalization.Get("校零数据已更改，请重新打开暗表管理。"));
            try { DarkStore.Clear(openedConfig!.SN.Trim()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new InvalidOperationException($"清除已保存的校零数据失败。{ex.Message}", ex);
            }
            measuredDark = DarkSpectrum.Empty();
            measuredDarkLoadFailure = null;
            adaptiveDarkTable = null;
            adaptiveDarkLoadFailure = null;
            Log.Info($"本地光谱仪 {openedConfig!.SN} 已重置暗谱和自适应暗表。");
        }
    }

    public void InitAutoDark(ConfigSpectrum c, LocalSpectrumOpticalScope? opticalScope = null, CancellationToken cancellationToken = default,
        LocalAdaptiveDarkRun? run = null)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureOpen(c);
            var configured = c.SelfAdaptionInitDark;
            var settings = new SelfAdaptionInitDark
            {
                BeginIntegralTime = configured.BeginIntegralTime,
                StepTime = configured.StepTime,
                StepCount = configured.StepCount,
                NumberOfAverage = configured.NumberOfAverage,
            };
            if (settings.StepCount < 1) throw new InvalidOperationException("自适应校零步数至少为 1。");
            if (settings.StepTime < 1) throw new InvalidOperationException("自适应校零积分间隔至少为 1 ms。");
            if (settings.NumberOfAverage < 1) throw new InvalidOperationException("自适应校零平均次数至少为 1。");
            SpectrumSyncTiming.ValidateIntegralTime(settings.BeginIntegralTime);
            float lastTime = settings.BeginIntegralTime + (long)settings.StepCount * settings.StepTime;
            SpectrumSyncTiming.ValidateIntegralTime(lastTime);

            opticalScope?.EnsureCurrent();
            using var ndOperation = UsesNdDarkPath(c, opticalScope) ? nd.Acquire(c.NDConfig, opticalScope) : null;
            using var lightPathOperation = c.IsShutterEnable && !SharesNdShutter(c, opticalScope)
                ? shutter.AcquireOperation(c.ShutterCfg, opticalScope) : null;
            SpectrumAdaptiveDarkTable? newTable = null;
            WithDarkPath(c, ndOperation, () =>
            {
                int code = SpectrumAdaptiveDarkTable.CaptureUntilStopped(settings.BeginIntegralTime, settings.StepTime, settings.StepCount,
                    settings.NumberOfAverage, CaptureStep, out newTable, cancellationToken,
                    (count, time) => run?.BeginSample(count, time, cancellationToken) ?? true);
                Check(code, "自适应校零");
                run?.BeginRestoring();
            }, opticalScope);
            cancellationToken.ThrowIfCancellationRequested();
            opticalScope?.EnsureCurrent();
            run?.BeginSaving();
            try
            {
                // A deliberate stop replaces the previous run, even if stopped before its first exposure.
                string serial = openedConfig!.SN.Trim();
                if (newTable == null) DarkStore.ClearAdaptive(serial, cancellationToken);
                else DarkStore.Save(serial, newTable, cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new InvalidOperationException($"保存自适应暗表失败。{ex.Message}", ex);
            }
            adaptiveDarkTable = newTable;
            adaptiveDarkLoadFailure = null;

            int CaptureStep(float time, int average, float[] data, out int sampleCount)
            {
                opticalScope?.EnsureCurrent();
                return native.CaptureRaw(handle, time, average, data, out sampleCount);
            }
        }
    }

    internal int ControlNd(ConfigSpectrum config, int port, CancellationToken token = default, LocalSpectrumOpticalScope? opticalScope = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token.ThrowIfCancellationRequested();
            opticalScope?.EnsureCurrent();
            using var operation = nd.Acquire(config.NDConfig, opticalScope);
            int actual = operation.SetPort(port);
            if (actual != port) throw new InvalidOperationException($"ND 未确认到达孔位 {port}，实际孔位为 {actual}。");
            token.ThrowIfCancellationRequested();
            opticalScope?.EnsureCurrent();
            return actual;
        }
    }

    internal float CalculateIntegrationTime(ConfigSpectrum config, CancellationToken token, LocalSpectrumOpticalScope? opticalScope = null)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            EnsureOpen(config);
            opticalScope?.EnsureCurrent();
            // Hold the current light path steady without moving the shutter or selecting another ND.
            using var wheel = config.NDConfig.HasConfiguredWheel ? nd.Acquire(config.NDConfig, opticalScope) : null;
            using var lightPath = config.IsShutterEnable && !SharesNdShutter(config, opticalScope)
                ? shutter.AcquireOperation(config.ShutterCfg, opticalScope) : null;
            return FindAutoTime(config, token, opticalScope);
        }
    }

    private float FindAutoTime(ConfigSpectrum config, CancellationToken token, LocalSpectrumOpticalScope? opticalScope)
    {
        token.ThrowIfCancellationRequested();
        opticalScope?.EnsureCurrent();
        float time = config.BeginIntegralTime;
        int code = native.AutoTime(handle, ref time, config, token);
        if (code == Spectrometer.AutoExposureCancelledErrorCode) throw new OperationCanceledException("光谱仪自动曝光已停止。", token);
        Check(code, "自动积分");
        token.ThrowIfCancellationRequested();
        SpectrumSyncTiming.ValidateIntegralTime(time);
        return time;
    }

    private static int[] GetAutoNdPorts(ConfigSpectrum config, LocalSpectrumOpticalScope? opticalScope)
    {
        NDConfig settings = config.NDConfig;
        var rates = settings.LocalNDRates;
        if (rates == null || rates.Count == 0 || rates.Values.Any(rate => rate < 0) || rates.Values.Distinct().Count() != rates.Count)
            throw new InvalidOperationException("请为自动换档配置非负且不重复的 ND 孔位倍率。");

        int portCount = opticalScope?.Nd?.Connection.Ports ?? opticalScope?.DirectNdConnection?.Ports ?? LocalSpectrumNd.GetDirectPortCount(settings);
        if (rates.Keys.Any(port => port < 0 || port >= portCount))
            throw new InvalidOperationException($"ND 自动换档孔位超出滤光轮范围（0–{portCount - 1}）。");

        int darkPort = GetDarkNdPort(config, SharesNdShutter(config, opticalScope));
        if (rates.ContainsKey(darkPort))
            throw new InvalidOperationException($"ND 校零孔位 {darkPort} 不能参与自动换档。");
        if (opticalScope?.DualWheel is { } dual && rates.Keys.Any(port => !dual.IsNdPort(port)))
            throw new InvalidOperationException("光路轮孔位不能参与 ND 自动换档，请检查倍率配置。");

        int[] ports = rates.OrderBy(entry => entry.Value).Select(entry => entry.Key).ToArray();
        // Validate every candidate before moving the filter wheel.
        foreach (int candidate in ports) LocalSpectrumNd.ResolveCalibration(config, candidate);
        return ports;
    }

    private float FindNdAutoTime(ILocalSpectrumNdOperation operation, int current, int[] ports, ConfigSpectrum config,
        CancellationToken token, ref bool moveAttempted, LocalSpectrumOpticalScope? opticalScope)
    {
        if (config.NDConfig.EnableResetND && current != ports[0])
        {
            token.ThrowIfCancellationRequested();
            opticalScope?.EnsureCurrent();
            moveAttempted = true;
            current = operation.SetPort(ports[0]);
        }
        var visited = new System.Collections.Generic.HashSet<int>();
        while (visited.Add(current))
        {
            int index = Array.IndexOf(ports, current);
            if (index < 0) throw new InvalidOperationException($"当前 ND 孔位 {current} 未配置倍率。");
            float time = FindAutoTime(config, token, opticalScope);
            int next = time < NDConfig.AutoIntegrationMinimumMs ? index + 1 : time > NDConfig.AutoIntegrationMaximumMs ? index - 1 : index;
            if (next == index) return time;
            if (next < 0 || next >= ports.Length || visited.Contains(ports[next]))
                throw new InvalidOperationException("ND 自动积分无法在配置的孔位及积分范围内收敛，请检查光路和 ND 参数。");
            token.ThrowIfCancellationRequested();
            opticalScope?.EnsureCurrent();
            // A command without confirmed readback may still have moved the wheel.
            moveAttempted = true;
            current = operation.SetPort(ports[next]);
        }
        throw new InvalidOperationException("ND 自动积分无法收敛。");
    }

    private void WithDarkPath(ConfigSpectrum config, ILocalSpectrumNdOperation? operation, Action acquireDark, LocalSpectrumOpticalScope? opticalScope)
    {
        bool sharesNdShutter = SharesNdShutter(config, opticalScope);
        if ((config.IsShutterEnable && !sharesNdShutter) || operation == null) { WithShutterBlocked(config, acquireDark, opticalScope); return; }
        int darkPort = GetDarkNdPort(config, sharesNdShutter);
        if (darkPort < 0) throw new InvalidOperationException("请配置 ND 校零孔位或启用外部快门后再校零。");
        // A shared dual controller must always reopen the configured light path, even when
        // the last command selected an attenuator or the shutter was already closed.
        int measurement = opticalScope?.DualWheel?.MeasurementPort ?? operation.GetPort();
        if (measurement == darkPort) throw new InvalidOperationException("当前 ND 位于校零孔，请先切到测量孔位。");
        opticalScope?.EnsureCurrent();
        Exception? failure = null;
        try { operation.SetPort(darkPort); acquireDark(); }
        catch (Exception ex) { failure = ex; }
        try
        {
            if (operation.RestorePort(measurement) != measurement)
                throw new InvalidOperationException("ND 未确认到达测量孔位。");
        }
        catch (Exception ex) { throw new InvalidOperationException($"校零后恢复 ND 测量位 {measurement} 失败，请检查光路。", failure == null ? ex : new AggregateException(failure, ex)); }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static int GetDarkNdPort(ConfigSpectrum config, bool sharesNdShutter)
        => config.NDConfig.DarkNDPort >= 0 ? config.NDConfig.DarkNDPort : sharesNdShutter ? config.ShutterCfg.DarkPort : -1;

    private static bool UsesNdDarkPath(ConfigSpectrum config, LocalSpectrumOpticalScope? opticalScope) => config.NDConfig.HasConfiguredWheel
        && (!config.NDConfig.HasBoundWheel || GetDarkNdPort(config, SharesNdShutter(config, opticalScope)) >= 0);

    private static bool SharesNdShutter(ConfigSpectrum config, LocalSpectrumOpticalScope? opticalScope) => opticalScope?.SharesNdShutter
        ?? (config.IsShutterEnable && config.ShutterCfg.UseFilterWheel
        && config.NDConfig.HasBoundWheel
        && string.Equals(config.ShutterCfg.FilterWheelDeviceCode, config.NDConfig.NDBindDeviceCode, StringComparison.Ordinal));

    public void ControlShutter(string eventName, ConfigSpectrum config, LocalSpectrumOpticalScope? opticalScope = null)
    {
        lock (gate)
        {
            EnsureOpen(config);
            if (eventName == "ShutterDisconnect") { shutter.Disconnect(); return; }
            if (!config.IsShutterEnable) throw new InvalidOperationException("请先在光谱仪配置中启用快门。");
            opticalScope?.EnsureCurrent();
            using var lightPathOperation = shutter.AcquireOperation(config.ShutterCfg, opticalScope);
            switch (eventName)
            {
                case "ShutterConnect": shutter.Connect(config.ShutterCfg, opticalScope); break;
                case "ShutterDoOpen": shutter.SetTransmitting(true, config.ShutterCfg, opticalScope); break;
                case "ShutterDoClose": shutter.SetTransmitting(false, config.ShutterCfg, opticalScope); break;
                default: throw new NotSupportedException($"未知快门操作：{eventName}。");
            }
            opticalScope?.EnsureCurrent();
        }
    }

    internal SpectrumShutterCheckResult CheckShutterDirection(LocalSpectrumParameters parameters, ConfigSpectrum config,
        LocalSpectrumOpticalScope? opticalScope = null, CancellationToken cancellationToken = default, IProgress<int>? progress = null)
    {
        lock (gate)
        {
            var settings = config.ShutterCfg;
            if (!config.IsShutterEnable || settings.UseFilterWheel)
                throw new InvalidOperationException("快门方向检测仅适用于已启用的串口快门。");
            EnsureOpen(config);
            var timing = new LocalSpectrumParameters { IntegralTime = parameters.IntegralTime, NumberOfAverage = parameters.NumberOfAverage };
            timing.Validate();
            timing = timing.WithSyncFrequencyTiming(config.GetDataConfig);
            EnsureCurrent();
            using var wheel = config.NDConfig.HasConfiguredWheel ? nd.Acquire(config.NDConfig, opticalScope) : null;
            int? port = wheel?.GetPort();
            var buffer = new float[10000];
            int? expectedCount = null;

            void EnsureCurrent()
            {
                cancellationToken.ThrowIfCancellationRequested();
                opticalScope?.EnsureCurrent();
            }

            float ReadPeak()
            {
                EnsureCurrent();
                Check(native.CaptureRaw(handle, timing.IntegralTime, timing.NumberOfAverage, buffer, out int count), "快门检测采样");
                EnsureCurrent();
                if (wheel?.GetPort() != port) throw new InvalidOperationException("检测期间 ND 孔位发生变化，请保持孔位固定后重试。");
                return SpectrumShutterProtocol.ReadPeak(buffer, count, ref expectedCount);
            }

            EnsureCurrent();
            progress?.Report(1);
            // Measure literal a then b, independent of which command currently means "transmit".
            float a = 0, b = 0;
            if (settings.ReverseLocalShutter)
            {
                shutter.SetTransmitting(true, settings, opticalScope);
                a = ReadPeak();
                EnsureCurrent();
                progress?.Report(2);
                WithShutterBlocked(config, () => b = ReadPeak(), opticalScope, "快门检测");
            }
            else
            {
                WithShutterBlocked(config, () =>
                {
                    a = ReadPeak();
                    progress?.Report(2);
                }, opticalScope, "快门检测");
                b = ReadPeak();
            }
            EnsureCurrent();
            var result = new SpectrumShutterCheckResult(a, b, timing.IntegralTime, timing.NumberOfAverage, settings.ReverseLocalShutter);
            Log.Info($"本地光谱仪 {config.Code} 快门方向检测，串口={settings.Addr}，反接={settings.ReverseLocalShutter}，ND={port}，积分={timing.IntegralTime} ms，平均={timing.NumberOfAverage}，原始峰值 a={a}，b={b}，建议反接={result.RecommendedReverse?.ToString() ?? "无法判断"}");
            return result;
        }
    }

    private void WithShutterBlocked(ConfigSpectrum config, Action operation, LocalSpectrumOpticalScope? opticalScope, string operationName = "校零")
    {
        if (!config.IsShutterEnable) { operation(); return; }
        opticalScope?.EnsureCurrent();
        Exception? failure = null;
        try
        {
            shutter.SetTransmitting(false, config.ShutterCfg, opticalScope);
            operation();
        }
        catch (Exception ex) { failure = ex; }
        // Even an unconfirmed blocking command may have moved the shutter. Always attempt to restore light.
        try { shutter.RestoreTransmitting(config.ShutterCfg); }
        catch (Exception ex)
        {
            string restore = config.ShutterCfg.UseFilterWheel ? "恢复滤色轮测量位失败" : "恢复光闸通光状态失败";
            throw new InvalidOperationException($"{failure?.Message} {operationName}后{restore}：{ex.Message} 请检查光路。".Trim(),
                failure == null ? ex : new AggregateException(failure, ex));
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void EnsureOpen(ConfigSpectrum config)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (handle == IntPtr.Zero || quarantined) throw new InvalidOperationException("请先打开本地光谱仪。");
        if (openedConfig!.SN != config.SN || openedConfig.SpectrometerType != config.SpectrometerType || openedConfig.ComPort != config.ComPort || openedConfig.BaudRate != config.BaudRate)
            throw new InvalidOperationException("光谱仪连接配置已改变，请关闭后重新打开。");
    }

    internal static string ResolvePath(string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path));
    internal static void Check(int code, string operation)
    {
        if (code != 1) throw new InvalidOperationException($"{operation}失败（{code}）：{Spectrometer.GetErrorMessage(code)}");
    }

    public void Close()
    {
        lock (gate)
        {
            if (quarantined) throw new InvalidOperationException("光谱仪释放失败，请重启程序。");
            List<Exception> failures = [];
            if (handle != IntPtr.Zero)
            {
                Attempt(() =>
                {
                    int code = native.Close(handle);
                    if (code != AlreadyClosedErrorCode) Check(code, "关闭光谱仪");
                });
                Attempt(() => Check(native.Release(handle), "释放光谱仪"));
                if (failures.Count != 0)
                {
                    quarantined = true;
                    lease?.Quarantine();
                    lock (QuarantinedSessions) QuarantinedSessions.Add(this);
                }
            }

            handle = IntPtr.Zero;
            openedConfig = null;
            measuredDark = DarkSpectrum.Empty();
            measuredDarkLoadFailure = null;
            adaptiveDarkTable = null;
            adaptiveDarkLoadFailure = null;
            lease?.Dispose();
            if (!quarantined) lease = null;
            Attempt(shutter.Disconnect);
            Attempt(nd.Disconnect);
            if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1) throw new AggregateException("断开光谱仪时遇到多项错误。", failures);

            void Attempt(Action release)
            {
                try { release(); }
                catch (Exception failure) { failures.Add(failure); }
            }
        }
    }

    public void Dispose() { lock (gate) { if (disposed) return; try { Close(); } finally { disposed = true; } } }
}
