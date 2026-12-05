using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.ImageEditor.Tif;
using cvColorVision;
using FlowEngineLib.Algorithm;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class LocalFlowLuminanceInputTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoundTiffPreservesMeasuredYOrReplaysTheOriginalRgb(bool alreadyY)
    {
        var pixels = alreadyY
            ? BitmapSource.Create(2, 1, 96, 96, PixelFormats.Gray32Float, null, new float[] { -0.75f, 512 }, 8)
            : BitmapSource.Create(2, 1, 96, 96, PixelFormats.Rgb48, null, new ushort[] { 4, 20, 10, 50, 2, 3 }, 12);
        pixels.Freeze();
        var snapshot = Snapshot(3) with { RawBpp = 16 };
        var record = new ColorVisionTiffParameters
        {
            Rows = 1, Cols = 2, Bpp = alreadyY ? 32 : 16, PixelChannels = alreadyY ? 1 : 3,
            PixelLayout = pixels.Format.ToString(), PixelSha256 = ColorVisionPixelBinding.ComputeSha256(pixels),
            PixelRole = alreadyY ? "xyz-channel" : "calibration-input", MeasurementChannel = alreadyY ? "Y" : null,
            Calibration = JToken.FromObject(snapshot)
        };
        string path = Path.Combine(Path.GetTempPath(), $"cv-flow-luminance-{Guid.NewGuid():N}.tif");
        try
        {
            CalibratedImageExport.Save(pixels, record, path);
            using var frame = LocalFrameFileService.Load(path);
            using var lease = frame.Acquire();
            var input = LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease);
            using var image = input.Image;
            Assert.Equal(AlgorithmInput.CieLuminance, input.ColorSpace);
            Assert.Equal(!alreadyY, frame.HasRaw);
            Assert.Equal(path, frame.ResolveResultImageFilePath());
            Assert.Equal(alreadyY ? new float[] { -0.75f, 512 } : [41f, -44.5f],
                MemoryMarshal.Cast<byte, float>(image.Data.Span).ToArray());

            record.PixelSha256 = new string('0', 64);
            TiffImageDescriptionWriter.Write(path, record.ToJson());
            Assert.Throws<InvalidDataException>(() => LocalFrameFileService.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void UntaggedGray16TiffRemainsAnUncalibratedRawImage()
    {
        var pixels = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Gray16, null, new ushort[] { 12, 6554 }, 4);
        pixels.Freeze();
        string path = Path.Combine(Path.GetTempPath(), $"cv-flow-raw-{Guid.NewGuid():N}.tif");
        try
        {
            CalibratedImageExport.Save(pixels, null, path);
            using var frame = LocalFrameFileService.Load(path);
            using var lease = frame.Acquire();
            var input = LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease);
            using var image = input.Image;
            Assert.Equal(AlgorithmImageFormat.Gray16, image.Format);
            Assert.Equal("encoded-device-values", input.ColorSpace);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RawSnapshotReplaysOnlySignedYForEitherRgbLayout(bool interleavedBgr)
    {
        using var frame = LocalFlowFrame.Allocate(Metadata(3), 6, 0);
        frame.ColorCalibration = Snapshot(3, interleavedBgr);
        using var lease = frame.Acquire();
        byte[] raw = interleavedBgr ? [10, 20, 4, 3, 2, 50] : [4, 50, 20, 2, 10, 3];
        Marshal.Copy(raw, 0, lease.RawPointer, raw.Length);
        var input = LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease);
        using var image = input.Image;
        Assert.Equal(AlgorithmInput.CieLuminance, input.ColorSpace);
        Assert.Equal(AlgorithmImageFormat.Gray32Float, image.Format);
        Assert.Equal(new float[] { 41, -44.5f }, MemoryMarshal.Cast<byte, float>(image.Data.Span).ToArray());
        Assert.Equal(raw, lease.CopyRawToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MonochromeYUsesTheResultOrientationOnce(bool rawAlreadyFlipped)
    {
        using var frame = LocalFlowFrame.Allocate(Metadata(1, CVImageFlipMode.Y), 2, 0);
        frame.ColorCalibration = Snapshot(1);
        if (rawAlreadyFlipped) frame.MarkPrimaryBufferFlipApplied();
        using var lease = frame.Acquire();
        byte[] raw = rawAlreadyFlipped ? [12, 3] : [3, 12];
        Marshal.Copy(raw, 0, lease.RawPointer, raw.Length);
        using var image = LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease).Image;
        Assert.Equal(new float[] { 24, 6 }, MemoryMarshal.Cast<byte, float>(image.Data.Span).ToArray());
        Assert.Equal(raw, lease.CopyRawToArray());
    }

    [Fact]
    public void AvailableCieWinsOverRawAndItsSnapshot()
    {
        using var frame = LocalFlowFrame.Allocate(Metadata(3), 6, 6 * sizeof(float));
        frame.ColorCalibration = Snapshot(3) with { CanReplay = false };
        using var lease = frame.Acquire();
        Marshal.Copy(new float[] { 4, 5, 812, -0.5f, 72, 80 }, 0, lease.CiePointer, 6);
        using var image = LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease).Image;
        Assert.Equal(new float[] { 812, -0.5f }, MemoryMarshal.Cast<byte, float>(image.Data.Span).ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void DoubleCieSelectsOnlyTheSignedPhysicalYPlane(int channels)
    {
        var metadata = new LocalFrameMetadata { Width = 2, Height = 1, Channels = channels, CieBpp = 64, PrimaryBufferKind = LocalFrameBufferKind.CvCie };
        using var frame = LocalFlowFrame.Allocate(metadata, 0, channels * 2 * sizeof(double));
        using var lease = frame.Acquire();
        double[] planes = channels == 1 ? [-0.5, 1600] : [double.NaN, double.NaN, -0.5, 1600, 8, 9];
        Marshal.Copy(planes, 0, lease.CiePointer, planes.Length);
        using var image = LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease).Image;
        Assert.Equal(new float[] { -0.5f, 1600 }, MemoryMarshal.Cast<byte, float>(image.Data.Span).ToArray());
        foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.MaxValue })
        {
            planes[channels == 1 ? 0 : 2] = invalid;
            Marshal.Copy(planes, 0, lease.CiePointer, planes.Length);
            Assert.Throws<InvalidOperationException>(() => LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease));
        }
    }

    [Fact]
    public void IncompleteXyzCannotSubstituteTheXPlaneOrReplayAnotherSignal()
    {
        using var frame = LocalFlowFrame.Allocate(Metadata(3), 6, 2 * sizeof(float));
        frame.ColorCalibration = Snapshot(3);
        using var lease = frame.Acquire();
        Assert.Throws<InvalidOperationException>(() => LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease));
    }

    [Fact]
    public void UncalibratedRawIsRelativeAndFailedCalibrationCannotFallBack()
    {
        using var frame = LocalFlowFrame.Allocate(Metadata(3), 6, 0);
        using (var uncalibrated = frame.Acquire())
        {
            var input = LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(uncalibrated);
            using var image = input.Image;
            Assert.Equal("encoded-device-values", input.ColorSpace);
            Assert.Equal(AlgorithmImageFormat.Bgr24, image.Format);
        }
        frame.CalibrationProvenance = Snapshot(3).ToSummary();
        using (var missing = frame.Acquire())
            Assert.Throws<InvalidOperationException>(() => LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(missing));
        frame.ColorCalibration = Snapshot(3) with { CanReplay = false };
        using (var unavailable = frame.Acquire())
            Assert.Throws<InvalidOperationException>(() => LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(unavailable));

        using var truncated = LocalFlowFrame.Allocate(Metadata(3), 2, 0);
        truncated.ColorCalibration = Snapshot(3);
        using var lease = truncated.Acquire();
        Assert.Throws<InvalidOperationException>(() => LocalFlowImageAlgorithmAdapter.CreateLuminanceOrRawInput(lease));
    }

    private static LocalFrameMetadata Metadata(int channels, CVImageFlipMode flip = CVImageFlipMode.None) => new()
    {
        Width = 2, Height = 1, SourceBpp = 8, CieBpp = 32, Channels = channels, FlipMode = flip,
        PrimaryBufferKind = LocalFrameBufferKind.CvRaw
    };

    private static ColorCalibrationSnapshot Snapshot(int channels, bool interleavedBgr = true) => new()
    {
        Width = 2, Height = 1, Channels = channels, RawBpp = 8, Exposure = [50, 50, 50], Template = "test",
        CalibrationType = (int)(channels == 1 ? CalibrationType.Luminance : CalibrationType.LumFourColor),
        InterleavedBgr = interleavedBgr, TransformKind = channels == 1 ? 2 : 0,
        Coefficients = channels == 1 ? [2, 0, 0, 0, 0, 0, 0, 0, 0] : [1, 0, 0, -1, 2, 0.5, 0, 0, 1]
    };
}
