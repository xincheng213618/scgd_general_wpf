using log4net;
using Spectrum.Data;
using Spectrum.Models;
using System.Diagnostics;

namespace Spectrum
{
    internal sealed class MeasurementAdmissionPause : IDisposable
    {
        private SpectrometerManager? manager;

        internal Task WhenDrained { get; }

        internal MeasurementAdmissionPause(SpectrometerManager manager, Task whenDrained)
        {
            this.manager = manager;
            WhenDrained = whenDrained;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref manager, null)?.ReleaseMeasurementPause();
        }
    }

    public sealed record SpectrumMeasurementResult(
        ViewResultSpectrum? Result,
        int? ErrorCode = null,
        string? ErrorMessage = null,
        bool IsBusy = false)
    {
        public bool IsSuccess => Result != null;
        internal (float IntegralTime, int Average) Timing { get; init; }
    }

    /// <summary>One operation for the UI, scheduler and socket. Persistence never holds the device gate.</summary>
    internal static class SpectrumMeasurement
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(SpectrumMeasurement));

        internal static async Task<SpectrumMeasurementResult> RunAsync(SpectrometerManager device, CancellationToken cancellationToken)
        {
            Stopwatch totalStopwatch = Stopwatch.StartNew();
            SpectrumMeasurementProfile profile = new() { CreateTime = DateTime.Now, CaptureGeneration = ViewResultManager.DatabaseGeneration };
            bool operationStarted = false;
            bool profilePersisted = false;

            SpectrumMeasurementResult Failure(int? code, string message)
            {
                profile.ErrorCode = code;
                profile.ErrorMessage = message;
                profile.IsSuccess = false;
                log.Warn(message);
                return new SpectrumMeasurementResult(null, code, message);
            }

            try
            {
                var config = MainWindowConfig.Instance;
                var operation = await device.TryRunExclusiveAsync(token =>
                {
                    // Freeze before dispatch, while this request owns the device.
                    var request = new SpectrumMeasurementRequest(device, config.Electrical);
                    return Task.Run(async () =>
                    {
                        operationStarted = true;
                        var capture = await device.CaptureMeasurementCoreAsync(request, profile, token).ConfigureAwait(false);
                        if (capture.SmuReading is { } actual)
                            config.ApplySmuReading(request.Electrical, actual);
                        return capture;
                    }, CancellationToken.None);
                }, cancellationToken).ConfigureAwait(false);

                if (!operation.Entered)
                    return new SpectrumMeasurementResult(null, ErrorMessage: "光谱仪正在执行其他操作", IsBusy: true);

                SpectrometerManager.MeasurementCapture capture = operation.Result
                    ?? new SpectrometerManager.MeasurementCapture(null, null, null, null, "测量未返回结果");
                if (!capture.ColorParam.HasValue)
                    return Failure(capture.ErrorCode, capture.ErrorMessage ?? "测量失败");

                cancellationToken.ThrowIfCancellationRequested();
                SprectrumModel model = new()
                {
                    ColorParam = capture.ColorParam.Value,
                    TotalDurationMs = totalStopwatch.ElapsedMilliseconds
                };
                totalStopwatch.Stop();
                profile.TotalDurationMs = totalStopwatch.ElapsedMilliseconds;
                ViewResultSpectrum viewResult = SpectrometerManager.ViewResultManager.SaveMeasurement(model, capture.EqeVoltage, capture.EqeCurrent, profile);
                profilePersisted = true;
                if (capture.Input is { Calibration: { } calibration } input && viewResult.RecordKey is { } key)
                {
                    viewResult.Measurement = new(key, input.ConnectionId, input.SerialNumber, calibration);
                    viewResult.AcquisitionDeviceCode = input.SerialNumber;
                }
                return new SpectrumMeasurementResult(viewResult) { Timing = capture.Timing };
            }
            catch (OperationCanceledException)
            {
                profile.ErrorMessage = "测量已取消";
                throw;
            }
            catch (Exception ex)
            {
                log.Error("光谱测量异常", ex);
                return Failure(null, ex.GetBaseException().Message);
            }
            finally
            {
                if (totalStopwatch.IsRunning)
                    totalStopwatch.Stop();
                if (!profilePersisted)
                    profile.TotalDurationMs = totalStopwatch.ElapsedMilliseconds;
                if (operationStarted && !profilePersisted)
                {
                    try
                    {
                        SpectrometerManager.ViewResultManager.SaveMeasurementProfile(profile);
                    }
                    catch (Exception ex)
                    {
                        log.Error("保存测量耗时记录失败", ex);
                    }
                }
                if (operationStarted)
                    log.Info($"测量耗时: total={profile.TotalDurationMs}ms, autoDark={profile.AutoDarkDurationMs ?? 0}ms, autoIntegration={profile.AutoIntegrationDurationMs ?? 0}ms, adaptiveDark={profile.AdaptiveAutoDarkDurationMs ?? 0}ms, acquire={profile.AcquireDurationMs ?? 0}ms, persist={profile.PersistDurationMs ?? 0}ms, success={profile.IsSuccess}, spectrumId={profile.SpectrumId?.ToString() ?? "-"}");
            }
        }
    }
}
