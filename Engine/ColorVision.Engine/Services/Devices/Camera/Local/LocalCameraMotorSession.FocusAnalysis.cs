using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using cvColorVision;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal sealed partial class LocalCameraMotorSession
{
    internal FocusAnalysis AnalyzeFocus(IntPtr camera, FocusScan scan, CancellationToken stop, Action<int, FocusSample> progress,
        Action<int?> publishReadback)
    {
        var settings = EnsureMotionAllowed();
        string context = FormattableString.Invariant($"Port={settings.Port} Controller={settings.Controller} MotorRange=[{settings.Minimum},{settings.Maximum}] Range=[{scan.Start},{scan.End}] Step={scan.Step} Rounds={scan.Rounds}");
        string stage = "Validate";
        int round = 0;
        int? target = null, lastReadback = null, currentPosition = null;
        var samples = new List<FocusSample>();
        string State() => FormattableString.Invariant($"{context} Stage={stage} Round={round} Target={target?.ToString(CultureInfo.InvariantCulture) ?? "NA"} LastReadback={lastReadback?.ToString(CultureInfo.InvariantCulture) ?? "NA"} Frames={samples.Count}");

        void CheckNedTarget(int position)
        {
            // CNEDCom narrows an absolute target to a signed 16-bit coordinate before sending it.
            if (settings.Controller != FOCUS_COMMUN.NED_SERIAL || position is >= short.MinValue and <= short.MaxValue) return;
            target = position;
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("FocusAnalysis_NedTarget"), position));
        }

        int ReadCheckedPosition()
        {
            int position = ReadPosition();
            currentPosition = lastReadback = position;
            if (position < settings.Minimum || position > settings.Maximum)
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("FocusAnalysis_Outside"), position, settings.Minimum, settings.Maximum));
            return position;
        }

        int MoveAndRead(int position, bool returning)
        {
            stop.ThrowIfCancellationRequested();
            target = position;
            stage = returning ? "ReturnMove" : "SampleMove";
            currentPosition = null;
            SendMove(position, absolute: true);
            stage = returning ? "ReturnReadback" : "SampleReadback";
            int actual = ReadCheckedPosition();
            stop.ThrowIfCancellationRequested();
            return actual;
        }

        try
        {
            scan.Validate(settings.Minimum, settings.Maximum);
            stop.ThrowIfCancellationRequested();
            // The validated grid is non-negative and ascending. The upper bound need not be sampled.
            CheckNedTarget(scan.LastTarget);
            stage = "InitialReadback";
            int original = ReadCheckedPosition();
            stage = "ValidateReturn";
            CheckNedTarget(original);
            stop.ThrowIfCancellationRequested();
            stage = "Prepare";
            log.Info(FormattableString.Invariant($"[FocusAnalysis] Begin {context} Initial={original} LastTarget={scan.LastTarget} Exposure={scan.Exposure} Gain={scan.Gain} ROI={scan.Roi.X},{scan.Roi.Y},{scan.Roi.Width},{scan.Roi.Height} ScoreModel=FocusV1"));
            native.PrepareFocus(camera, scan.Exposure, scan.Gain);
            samples.EnsureCapacity(scan.Frames);
            (int Width, int Height, int Bits, int Channels)? format = null;
            for (int pass = 1; pass <= scan.Rounds; pass++)
            {
                round = pass;
                for (int i = 0; i < scan.Points; i++)
                {
                    int position = scan.Start + i * scan.Step;
                    int actual = MoveAndRead(position, returning: false);
                    stage = "Capture";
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
                        sample = new(round, position, actual, frame.Score(EvaFunc.Variance, scan.Roi),
                            frame.Score(EvaFunc.Tenengrad, scan.Roi), frame.Score(EvaFunc.Laplace, scan.Roi),
                            frame.Score(EvaFunc.CalResol, scan.Roi));
                    }), EngineLocalization.Get("FocusAnalysis_Title"));
                    samples.Add(sample ?? throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_InvalidFrame")));
                    stage = "Progress";
                    progress(samples.Count, sample.Value);
                }
            }
            stop.ThrowIfCancellationRequested();
            stage = "Calculate";
            var result = FocusAnalysis.Calculate(scan, samples);
            // Only a complete, valid scan may schedule the return move.
            int restored = MoveAndRead(original, returning: true);
            string recommended = result.Recommendations.Length == 0 ? "None" : result.RecommendedMethods;
            log.Info($"[FocusAnalysis] Completed {context} Frames={samples.Count} ReturnTarget={original} Readback={restored} Recommended={recommended}");
            return result;
        }
        catch (OperationCanceledException) { log.Info($"[FocusAnalysis] Stopped {State()}"); throw; }
        catch (Exception error) { log.Error($"[FocusAnalysis] Failed {State()}", error); throw; }
        finally
        {
            // Keep the last confirmed sample on stop. After an unconfirmed move it is historical only.
            if (lastReadback.HasValue) publishReadback(currentPosition);
        }
    }
}
