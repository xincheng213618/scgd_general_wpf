using ColorVision.Engine.Services.Devices.Spectrum;
using cvColorVision;

namespace Spectrum;

public partial class SpectrometerManager
{
    internal async Task<SpectrumShutterCheckResult> CheckShutterDirectionAsync(IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var operation = await TryRunExclusiveAsync(
            token => Task.Run(() => CheckShutterCoreAsync(progress, token), token), cancellationToken).ConfigureAwait(false);
        return operation.Result ?? throw new InvalidOperationException(DisplayText.Get("设备忙，请等待当前操作完成。"));
    }

    private async Task<SpectrumShutterCheckResult> CheckShutterCoreAsync(IProgress<int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var shutter = ShutterController;
        var wheel = FilterWheelController;
        var handle = Handle;
        if (!IsConnected || handle == IntPtr.Zero || !shutter.IsConnected)
            throw new InvalidOperationException(DisplayText.Get("请先连接光谱仪和串口快门。"));
        if (shutter.IsBusy || wheel.IsBusy || IsMeasurementActive)
            throw new InvalidOperationException(DisplayText.Get("设备忙，请等待当前操作完成。"));

        var config = shutter.Config;
        bool reverse = config.ReverseShutter;
        string light = SpectrumShutterProtocol.Command(true, reverse);
        bool withWheel = wheel.IsConnected;
        var sync = GetDataConfig;
        (float time, int average) = (IntTime, Average);
        SpectrumSyncTiming.ValidateIntegralTime(time);
        if (average < 1) throw new InvalidOperationException(DisplayText.Get("平均次数至少为 1。"));
        if (sync.IsSyncFrequencyEnabled)
            (time, average) = SpectrumSyncTiming.Calculate(time, average, sync.Syncfreq, sync.SyncfreqFactor);

        // This diagnostic must not replace the active dark calibration or persist a measurement.
        var samples = new float[CalibrationSampleCapacity];
        int? expectedCount = null;
        int? port = null;
        bool restoreRequired = false;

        void EnsureCurrent()
        {
            token.ThrowIfCancellationRequested();
            if (!IsConnected || Handle != handle || !shutter.IsConnected || !ReferenceEquals(shutter, ShutterController)
                || !ReferenceEquals(config, shutter.Config) || config.ReverseShutter != reverse
                || !ReferenceEquals(wheel, FilterWheelController) || withWheel != wheel.IsConnected)
                throw new InvalidOperationException(DisplayText.Get("快门设置已更改，请重新检测。"));
        }

        async Task<float> MeasurePeakAsync(string command, int step)
        {
            EnsureCurrent();
            progress?.Report(step);
            // Even an unacknowledged command may have moved the blade.
            restoreRequired = true;
            if (!await shutter.SendLetterAsync(command).ConfigureAwait(false))
                throw new InvalidOperationException(DisplayText.Format($"快门指令 {command} 未确认。{shutter.LastErrorMessage}"));
            restoreRequired = command != light;
            EnsureCurrent();
            int status = Spectrometer.CaptureRawSamples(handle, time, average, samples, out int count);
            EnsureCurrent();
            if (status != 1)
                throw new InvalidOperationException(DisplayText.Format($"快门检测采样失败，错误码 {status}。"));
            if (withWheel && await wheel.ReadPositionAsync().ConfigureAwait(false) != port)
                throw new InvalidOperationException(DisplayText.Get("检测期间 ND 孔位发生变化，请保持孔位固定后重试。"));
            return SpectrumShutterProtocol.ReadPeak(samples, count, ref expectedCount);
        }

        // A stop request still waits for the original configured transmission command.
        async Task RestoreLightAsync(Exception? failure)
        {
            if (restoreRequired && !await shutter.SendLetterAsync(light).ConfigureAwait(false))
                throw new InvalidOperationException(DisplayText.Format($"快门检测后恢复通光失败，请检查光路。{shutter.LastErrorMessage}"), failure);
        }

        float a, b;
        try
        {
            if (withWheel)
            {
                port = await wheel.ReadPositionAsync().ConfigureAwait(false);
                if (!wheel.Config.IsValidPosition(port.Value))
                    throw new InvalidOperationException(DisplayText.Get("无法读取滤色轮当前孔位，请检查连接。"));
            }
            a = await MeasurePeakAsync("a", 1).ConfigureAwait(false);
            b = await MeasurePeakAsync("b", 2).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RestoreLightAsync(ex).ConfigureAwait(false);
            throw;
        }
        await RestoreLightAsync(null).ConfigureAwait(false);
        EnsureCurrent();
        log.Info($"快门方向检测 {config.SzComName} 反接={reverse} ND={port} 积分={time} ms 平均={average} 原始峰值 a={a} b={b}");
        return new SpectrumShutterCheckResult(a, b, time, average, reverse);
    }
}
