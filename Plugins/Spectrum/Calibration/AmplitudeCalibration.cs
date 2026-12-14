using Spectrum.Calibration.Correction;
using System.IO;

namespace Spectrum.Calibration;

/// <summary>One amplitude preview. Pin the starting dark, then only accept replacements made here.</summary>
internal sealed class AmplitudeCalibration
{
    private readonly SpectrometerManager device;
    private readonly SpectrumMeasurementSession session;

    internal AmplitudeCalibration(SpectrometerManager device, SpectrumMeasurementSession session)
    {
        this.device = device;
        this.session = session;
        Dark = session.Dark;
    }

    internal SpectrumSamples Dark { get; private set; }
    internal SpectrumSamples Light { get; private set; } = new([], 0);

    private bool CanCapture()
    {
        if (device.IsConnected && device.Handle != IntPtr.Zero && session == device.Session) return true;
        device.LastOperationError = "光谱仪未连接或连接已更换，请连接后重新打开幅值标定。";
        return false;
    }

    private int Capture(bool dark, float time, int average, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanCapture()) return SpectrometerManager.CalibrationUnavailable;
        float[] values = new float[SpectrumMeasurementSession.Capacity];
        int result = device.CaptureRaw(device.Handle, time, average, values, out int count);
        if (result != 1) return result;
        token.ThrowIfCancellationRequested();
        if (count <= 0 || count > values.Length)
        {
            device.LastOperationError = $"标定采样有效点数 {count} 无效";
            return SpectrometerManager.CalibrationUnavailable;
        }
        var samples = new SpectrumSamples(values, count, Source: "Preview", IntegralTime: time, Average: average);
        if (dark) Dark = samples;
        else Light = samples;
        device.LastOperationError = string.Empty;
        return 1;
    }

    internal async Task<int> CaptureAsync(bool dark, CancellationToken cancellationToken = default)
    {
        // The operator sets the optical path for this preview. No automatic shutter operation.
        float time = device.IntTime;
        int average = device.Average;
        int result = await device.RunExclusiveAsync(
            token => Task.Run(() => Capture(dark, time, average, token), token), cancellationToken).ConfigureAwait(false);
        if (result == 1) device.NotifyCalibrationPreview();
        return result;
    }

    internal async Task<(int CaptureResult, int GenerateResult)> GenerateAsync(string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        float time = device.IntTime;
        int average = device.Average;
        string wavelengthPath = device.WavelengthFile;
        string sourcePath = device.CSFile;
        var dark = Dark;
        var result = await device.RunExclusiveAsync(token => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(dark, Dark))
            {
                device.LastOperationError = "标定预览的暗数据已更新，请确认后重新生成。";
                return (Capture: SpectrometerManager.CalibrationUnavailable, Generate: -1);
            }
            int capture = Capture(false, time, average, token);
            if (capture != 1) return (Capture: capture, Generate: -1);

            int count = Light.SampleCount;
            int darkCount = dark.HasKnownSampleCount ? dark.SampleCount : count;
            if (darkCount > 0 && darkCount != count)
            {
                device.LastOperationError = $"暗数据有效点数 {darkCount} 与亮数据有效点数 {count} 不一致";
                return (Capture: capture, Generate: SpectrometerManager.CalibrationUnavailable);
            }
            try
            {
                MagnitudeCalibrationGenerator.Generate(time, dark.Values.AsSpan(0, darkCount),
                    Light.Values.AsSpan(0, count), sourcePath, wavelengthPath, outputPath, token);
                return (Capture: capture, Generate: 1);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                device.LastOperationError = ex.Message;
                return (Capture: capture, Generate: SpectrometerManager.CalibrationUnavailable);
            }
        }, token), cancellationToken).ConfigureAwait(false);
        if (result.Capture == 1) device.NotifyCalibrationPreview();
        return result;
    }
}
