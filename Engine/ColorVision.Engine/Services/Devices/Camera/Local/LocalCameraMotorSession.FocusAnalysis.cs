using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using System;
using System.Collections.Generic;
using System.Threading;
using cvColorVision;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal sealed partial class LocalCameraMotorSession
{
    internal FocusAnalysis AnalyzeFocus(IntPtr camera, FocusScan scan, CancellationToken stop, Action<int, FocusSample> progress)
    {
        var settings = EnsureMotionAllowed();
        scan.Validate(settings.Minimum, settings.Maximum);
        stop.ThrowIfCancellationRequested();
        int original = ReadPosition();
        if (original < settings.Minimum || original > settings.Maximum)
            throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_Outside"));
        native.PrepareFocus(camera, scan.Exposure, scan.Gain);
        var samples = new List<FocusSample>(scan.Frames);
        (int Width, int Height, int Bits, int Channels)? format = null;
        log.Info(FormattableString.Invariant($"[FocusAnalysis] Begin Port={settings.Port} Initial={original} Range=[{scan.Start},{scan.End}] Step={scan.Step} Rounds={scan.Rounds} Exposure={scan.Exposure} Gain={scan.Gain} ROI={scan.Roi.X},{scan.Roi.Y},{scan.Roi.Width},{scan.Roi.Height} ScoreModel=FocusV1"));
        try
        {
            for (int round = 1; round <= scan.Rounds; round++)
            {
                for (int i = 0; i < scan.Points; i++)
                {
                    stop.ThrowIfCancellationRequested();
                    int target = scan.Start + i * scan.Step;
                    int actual = Move(target, absolute: true);
                    stop.ThrowIfCancellationRequested();
                    FocusSample? sample = null;
                    Check(native.CaptureFocusFrame(camera, frame =>
                    {
                        stop.ThrowIfCancellationRequested();
                        var current = (frame.Width, frame.Height, frame.Bits, frame.Channels);
                        format ??= current;
                        if (current != format || sample.HasValue)
                            throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_InvalidFrame"));
                        if ((long)scan.Roi.X + scan.Roi.Width > frame.Width || (long)scan.Roi.Y + scan.Roi.Height > frame.Height)
                            throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_InvalidRoi"));
                        // All four reductions finish before the SDK releases this one frame.
                        sample = new(round, target, actual, frame.Score(EvaFunc.Variance, scan.Roi),
                            frame.Score(EvaFunc.Tenengrad, scan.Roi), frame.Score(EvaFunc.Laplace, scan.Roi),
                            frame.Score(EvaFunc.CalResol, scan.Roi));
                    }), EngineLocalization.Get("FocusAnalysis_Title"));
                    samples.Add(sample ?? throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_InvalidFrame")));
                    progress(samples.Count, sample.Value);
                }
            }
            // A stop or hardware error must never schedule an extra move.
            stop.ThrowIfCancellationRequested();
            int restored = Move(original, absolute: true);
            stop.ThrowIfCancellationRequested();
            var result = FocusAnalysis.Calculate(scan, samples);
            string recommended = result.Recommendations.Length == 0 ? "None" : result.RecommendedMethods;
            log.Info($"[FocusAnalysis] Completed Port={settings.Port} Frames={samples.Count} ReturnTarget={original} Readback={restored} Recommended={recommended}");
            return result;
        }
        catch (OperationCanceledException) { log.Info($"[FocusAnalysis] Stopped Frames={samples.Count}"); throw; }
        catch (Exception error) { log.Error($"[FocusAnalysis] Failed Frames={samples.Count}", error); throw; }
    }
}
