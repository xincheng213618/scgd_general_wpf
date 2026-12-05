using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.Jsons.RingGhost;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Algorithm;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public class RingGhostCalibratedSaturationTests
{
    [Fact]
    public async Task ReplayedMonochromeLuminanceRetainsRawClipping()
    {
        const int width = 320, pixels = width * width;
        var metadata = new LocalFrameMetadata
        {
            Width = width, Height = width, Channels = 1, CieBpp = 32, SourceBpp = 16,
            PrimaryBufferKind = LocalFrameBufferKind.CvRaw
        };
        using var frame = LocalFlowFrame.Allocate(metadata, pixels * sizeof(short), 0);
        frame.ColorCalibration = new ColorCalibrationSnapshot
        {
            Width = width, Height = width, Channels = 1, RawBpp = 16,
            TransformKind = 2, CalibrationType = (int)cvColorVision.CalibrationType.Luminance,
            Exposure = [50, 50, 50], Coefficients = [2, 0, 0, 0, 0, 0, 0, 0, 0]
        };
        using var lease = frame.Acquire();
        short[] raw = new short[pixels];
        for (int y = 0; y < width; y++)
        for (int x = 0; x < width; x++)
        {
            double r = Math.Sqrt(Math.Pow(x - width / 2, 2) + Math.Pow(y - width / 2, 2));
            double band(double center) => Math.Exp(-Math.Pow((r - center) / 2.0, 2) / 2);
            double signal = 76000 * band(84) + 550 * band(53) + 220 * band(34);
            raw[y * width + x] = unchecked((short)(ushort)Math.Min(ushort.MaxValue, signal));
        }
        Marshal.Copy(raw, 0, lease.RawPointer, pixels);
        using var result = await LocalFlowImageAlgorithmAdapter.ExecuteLuminanceOrRawAsync(lease,
            AlgorithmInvocation.Create(DisplayMetrologyIds.RingGhost, new RingGhostMeasurementParameters
            { OrderMapping = RingGhostOrderMapping.OuterIsFirst }));
        var measurement = LocalRingGhostResult.FromAlgorithm(result, width, width, RingGhostOrderMapping.OuterIsFirst);
        Assert.Equal(2, measurement.CandidateCount);
        Assert.Contains("满量程", measurement.PrimarySaturationWarning);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task CalibratedFrameChecksOnlyTheSamePrimaryAnnulusInAcquisitionCoordinates(
        bool hasRaw, bool planar, bool clipPrimary)
    {
        const int width = 448, height = 320, pixels = width * height, radius = 72;
        const int cx = 118, cy = 145;
        var metadata = new LocalFrameMetadata
        {
            Width = width, Height = height, Channels = 3, CieBpp = 32, SourceBpp = 8,
            PrimaryBufferKind = LocalFrameBufferKind.CvCie, FlipMode = CVImageFlipMode.Y
        };
        using var frame = LocalFlowFrame.Allocate(metadata, hasRaw ? 3 * pixels : 0, 3 * pixels * sizeof(float));
        frame.MarkPrimaryBufferFlipApplied();
        if (planar) frame.ColorCalibration = new ColorCalibrationSnapshot { InterleavedBgr = false };
        using var lease = frame.Acquire();
        float[] luminance = new float[pixels];
        byte[] raw = new byte[3 * pixels];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double r = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
            double band(double center) => Math.Exp(-Math.Pow((r - center) / 2.0, 2) / 2);
            luminance[y * width + x] = (float)(1400 * band(radius) + 11 * band(45) + 4 * band(29));
            // Keep an equally bright decoy on the opposite side in the control case.
            int sensorX = clipPrimary ? width - 1 - x : x;
            int sensorIndex = y * width + sensorX;
            if (Math.Abs(r - radius) <= 3)
                raw[planar ? 2 * pixels + sensorIndex : sensorIndex * 3 + 2] = byte.MaxValue;
        }
        Marshal.Copy(luminance, 0, IntPtr.Add(lease.CiePointer, sizeof(float) * pixels), pixels);
        if (hasRaw) Marshal.Copy(raw, 0, lease.RawPointer, raw.Length);
        using var result = await LocalFlowImageAlgorithmAdapter.ExecuteLuminanceOrRawAsync(lease,
            AlgorithmInvocation.Create(DisplayMetrologyIds.RingGhost, new RingGhostMeasurementParameters
            { OrderMapping = RingGhostOrderMapping.OuterIsFirst }));
        var measurement = LocalRingGhostResult.FromAlgorithm(result, width, height, RingGhostOrderMapping.OuterIsFirst);
        Assert.Equal(2, measurement.CandidateCount);
        Assert.Equal(clipPrimary, measurement.PrimarySaturationWarning != null);
        var quality = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-quality")!;
        Assert.Equal(clipPrimary, quality.Rows.Any(row => row["说明"].GetString()!.Contains("满量程")));
    }
}
