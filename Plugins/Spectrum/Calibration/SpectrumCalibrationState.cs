using cvColorVision;
using log4net;
using Spectrum.Configs;

namespace Spectrum;

/// <summary>
/// A configuration is published only after both native files and the per-device save succeed.
/// The device gate covers load, commit and rollback. The state lock orders selections and disconnects.
/// </summary>
internal sealed class SpectrumCalibrationState(SpectrometerManager device)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(SpectrumCalibrationState));
    private static readonly SpectrumCalibrationApplyResult Superseded = new(false, "标定加载请求已被更新的选择替代");
    private readonly object sync = new();
    private int version;
    private bool loading;
    private CalibrationGroupConfig? pending;
    private SpectrumCalibrationSnapshot? loaded;
    private string status = "标定文件尚未加载";

    internal Func<IntPtr, SpectrumCalibrationSnapshot, SpectrumCalibrationApplyResult> LoadFiles { get; set; } = LoadNative;
    internal Func<CalibrationGroupConfig, string, SpectrumCalibrationApplyResult> SaveGroups { get; set; } =
        (config, sn) => config.TrySave(sn, out string error)
            ? SpectrumCalibrationApplyResult.Success : new(false, $"保存标定配置失败：{error}");

    internal SpectrumCalibrationSnapshot? Loaded { get { lock (sync) return loaded; } }
    internal bool IsPending { get { lock (sync) return pending != null; } }
    private string? WheelError => !loading && loaded != null ? device.WheelCalibrationError(loaded.GroupName) : null;
    internal string Status { get { lock (sync) return WheelError ?? status; } }
    internal string SelectedGroup
    {
        get { lock (sync) return pending?.ActiveGroupName ?? device.CalibrationGroupConfig.ActiveGroupName; }
    }

    internal bool IsReady
    {
        get
        {
            lock (sync)
                return device.IsConnected && !loading && loaded?.MatchesConfigured(
                    device.CalibrationGroupConfig.ActiveGroupName, device.WavelengthFile, device.MaguideFile) == true && WheelError == null;
        }
    }

    internal bool CheckReady(SpectrumCalibrationSnapshot? expected, out string error)
    {
        lock (sync)
        {
            if (!IsReady || expected == null || loaded != expected)
            {
                error = loading ? "标定文件正在加载，请稍候" : loaded != expected ? "标定已切换，请重新测量" : Status;
                return false;
            }
        }
        try
        {
            expected.WithVerifiedFiles(static () => true);
        }
        catch (Exception ex) when (SpectrumCalibrationSnapshot.IsFileError(ex))
        {
            error = $"无法验证已加载的标定文件：{ex.Message}";
            lock (sync)
            {
                if (loaded == expected)
                {
                    loaded = null;
                    if (!loading) status = error;
                    device.NotifyCalibrationChanged();
                }
            }
            return false;
        }
        lock (sync)
        {
            error = IsReady && loaded == expected ? string.Empty : WheelError ?? "标定已切换，请重新测量";
            return error.Length == 0;
        }
    }

    internal void Reset()
    {
        lock (sync)
        {
            ++version;
            pending = null;
            loading = false;
            loaded = null;
            status = "标定文件尚未加载";
            device.NotifyCalibrationChanged();
        }
    }

    internal void PathsChanged()
    {
        lock (sync)
        {
            if (loading)
            {
                ++version;
                loading = false;
                pending = null;
            }
            status = !device.IsConnected ? "连接光谱仪后加载标定文件" :
                IsReady ? $"标定已加载：{loaded!.GroupName}" : "标定配置已改变，等待重新加载";
            device.NotifyCalibrationChanged();
        }
    }

    internal void LoadOnConnect()
    {
        // Connect already owns the device gate.
        lock (sync)
        {
            var result = SpectrumCalibrationSnapshot.TryCreate(device.CalibrationGroupConfig.ActiveGroupName,
                device.WavelengthFile, device.MaguideFile, out var initial, out string error)
                ? Load(initial) : new SpectrumCalibrationApplyResult(false, error);
            loaded = result.IsSuccess ? initial : null;
            Finish(result);
        }
    }

    internal bool SaveCurrent()
    {
        lock (sync)
        {
            if (loading) return false;
            var result = Save(device.CalibrationGroupConfig.Clone());
            device.LastOperationError = result.ErrorMessage;
            return result.IsSuccess;
        }
    }

    private SpectrumCalibrationApplyResult Save(CalibrationGroupConfig candidate)
    {
        if (string.IsNullOrEmpty(device.SerialNumber)) return new(false, "设备序列号未知，无法保存标定配置");
        return SaveGroups(candidate, device.SerialNumber);
    }

    internal void Select(string name, bool force = false)
    {
        lock (sync)
        {
            if (!force && SelectedGroup == name) return;
            var candidate = device.CalibrationGroupConfig.Clone();
            candidate.ActiveGroupName = name;
            if (candidate.ActiveGroup == null) return;
            if (!device.IsConnected)
            {
                device.PublishCalibrationGroup(candidate);
                PathsChanged();
                if (!force) SaveCurrent();
                return;
            }
            _ = ApplyAsync(candidate, device.Session.Id);
        }
    }

    internal async Task<SpectrumCalibrationApplyResult> ApplyAsync(CalibrationGroupConfig? configuration,
        Guid connection, CancellationToken cancellationToken = default)
    {
        int request;
        string group, wavelength, magnitude;
        lock (sync)
        {
            if (device.Session.Id != connection || !device.IsConnected)
                return new(false, "光谱仪连接已更换，请重新打开标定分组");
            if (configuration == null && pending != null) return new(false, "标定配置正在提交，请稍候");
            configuration = configuration?.Clone();
            var active = configuration?.ActiveGroup;
            if (configuration != null && active == null) return new(false, "标定配置中没有活动分组");
            group = active?.GroupName ?? device.CalibrationGroupConfig.ActiveGroupName;
            wavelength = active?.WavelengthFile ?? device.WavelengthFile;
            magnitude = active?.MaguideFile ?? device.MaguideFile;
            request = ++version;
            loading = true;
            pending = configuration;
            status = "正在加载标定文件…";
            device.LastOperationError = string.Empty;
            device.NotifyCalibrationChanged();
        }

        try
        {
            return await device.RunExclusiveAsync(token => Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!SpectrumCalibrationSnapshot.TryCreate(group, wavelength, magnitude, out var candidate, out string error))
                    return Complete(request, new(false, error));
                token.ThrowIfCancellationRequested();
                return ApplyWithinGate(request, connection, candidate, configuration);
            }, CancellationToken.None), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Complete(request, new(false, "标定文件加载已取消"));
            throw;
        }
        catch (Exception ex)
        {
            log.Warn("切换标定组失败", ex);
            return Complete(request, new(false, ex.GetBaseException().Message));
        }
    }

    private SpectrumCalibrationApplyResult ApplyWithinGate(int request, Guid connection,
        SpectrumCalibrationSnapshot candidate, CalibrationGroupConfig? configuration)
    {
        SpectrumCalibrationSnapshot? previous;
        lock (sync)
        {
            if (request != version) return Superseded;
            if (device.Session.Id != connection || !device.IsConnected || device.Handle == IntPtr.Zero)
                return Finish(new(false, "光谱仪连接已更换，请重新加载标定"));
            previous = loaded;
        }
        var result = Load(candidate);
        lock (sync)
        {
            if (version != request) result = Superseded;
            if (result.IsSuccess && configuration != null)
            {
                try { result = Save(configuration); }
                catch (Exception ex) { result = new(false, $"保存标定配置失败：{ex.GetBaseException().Message}"); }
            }
            if (result.IsSuccess)
            {
                loaded = candidate;
                if (configuration != null) device.PublishCalibrationGroup(configuration);
                return Finish(result);
            }
        }

        // A failed second file, a failed save or a superseded load may have modified the native handle.
        if (previous != null)
        {
            var restore = Load(previous);
            if (!restore.IsSuccess)
            {
                lock (sync)
                {
                    if (loaded == previous)
                    {
                        loaded = null;
                        if (!loading) status = $"原标定恢复失败：{restore.ErrorMessage}";
                        device.NotifyCalibrationChanged();
                    }
                }
                result = new(false, $"{result.ErrorMessage}；恢复原标定失败：{restore.ErrorMessage}");
            }
            else result = new(false, $"{result.ErrorMessage}；已恢复上一组标定");
        }
        return Complete(request, result);
    }

    private SpectrumCalibrationApplyResult Complete(int request, SpectrumCalibrationApplyResult result)
    {
        lock (sync) return request == version ? Finish(result) : Superseded;
    }

    private SpectrumCalibrationApplyResult Finish(SpectrumCalibrationApplyResult result)
    {
        loading = false;
        pending = null;
        device.LastOperationError = result.ErrorMessage;
        status = result.IsSuccess ? $"标定已加载：{loaded!.GroupName}"
            : loaded != null ? $"标定切换失败，保留原标定：{loaded.GroupName}（{result.ErrorMessage}）"
            : $"标定不可用：{result.ErrorMessage}";
        if (!result.IsSuccess) log.Warn(status);
        device.NotifyCalibrationChanged();
        return result;
    }

    private SpectrumCalibrationApplyResult Load(SpectrumCalibrationSnapshot snapshot)
    {
        try { return snapshot.WithVerifiedFiles(() => LoadFiles(device.Handle, snapshot)); }
        catch (Exception ex)
        {
            log.Warn($"无法加载标定组 {snapshot.GroupName}", ex);
            return new(false, ex.GetBaseException().Message);
        }
    }

    private static SpectrumCalibrationApplyResult LoadNative(IntPtr handle, SpectrumCalibrationSnapshot snapshot)
    {
        int wave = Spectrometer.CM_Emission_LoadWavaLengthFile(handle, snapshot.WavelengthPath);
        if (wave != 1) return new(false, $"加载波长文件失败：{Spectrometer.GetErrorMessage(wave)}");
        int mag = Spectrometer.CM_Emission_LoadMagiudeFile(handle, snapshot.MagnitudePath);
        if (mag != 1) return new(false, $"加载幅值文件失败：{Spectrometer.GetErrorMessage(mag)}");
        log.Info($"已加载标定组 {snapshot.GroupName}，波长文件 {snapshot.WavelengthPath}，幅值文件 {snapshot.MagnitudePath}");
        return SpectrumCalibrationApplyResult.Success;
    }
}
