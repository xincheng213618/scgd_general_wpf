extern alias HikMvsSdk;
using MyCamera = HikMvsSdk::MvCamCtrl.NET.MyCamera;
using PixelType = HikMvsSdk::MvCamCtrl.NET.MyCamera.MvGvspPixelType;
using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class HikCaptureBenchmarkTests
{
    [Theory]
    [InlineData(CameraModel.HK_USB)]
    [InlineData(CameraModel.HK_CARD)]
    public void DiagnosticLaunchSettingsPreserveCameraTransport(CameraModel model)
    {
        var settings = new HikCaptureTestSettings { CameraId = "CAMERA-SERIAL", CameraModel = model };
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(settings)));

        var parsed = HikCaptureTestSettings.Parse([HikCaptureTestSettings.LaunchArgument, payload]);

        Assert.True(HikCaptureTestSettings.SupportsModel(parsed.CameraModel));
        Assert.Equal(model, parsed.CameraModel);
        Assert.Equal(settings.CameraId, parsed.CameraId);
        Assert.False(HikCaptureTestSettings.SupportsModel((CameraModel)int.MaxValue));
    }

    [Fact]
    public void LegacyDiagnosticSettingsDefaultToUsb()
    {
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"CameraId\":\"USB-SERIAL\"}"));
        Assert.Equal(CameraModel.HK_USB, HikCaptureTestSettings.Parse([HikCaptureTestSettings.LaunchArgument, payload]).CameraModel);
    }

    [Fact]
    public void HardwareRoiCapturesAgainOnlyAfterRestoringTheOriginalRegion()
    {
        List<string> events = [];
        HikCaptureBenchmark.CompareHardwareRoi(events.Add, () => events.Add("Apply"), () => events.Add("Restore"), CancellationToken.None);

        Assert.Equal(new[] { "Before", "Apply", "Roi", "Roi", "Roi", "Restore", "Restored" }, events);
    }

    [Fact]
    public void HardwareRoiRestoresOnCancellationAfterTheFirstRoiFrame()
    {
        using var cancellation = new CancellationTokenSource();
        List<string> events = [];
        Assert.ThrowsAny<OperationCanceledException>(() => HikCaptureBenchmark.CompareHardwareRoi(phase =>
        {
            events.Add(phase);
            if (phase == "Roi") cancellation.Cancel();
        }, () => events.Add("Apply"), () => events.Add("Restore"), cancellation.Token));

        Assert.Equal(new[] { "Before", "Apply", "Roi", "Restore" }, events);
    }

    [Fact]
    public void HardwareRoiReportsBothTheSetAndRestoreFailures()
    {
        var setFailure = new InvalidOperationException("Set ROI failed after writing an offset.");
        var restoreFailure = new InvalidOperationException("Restore ROI failed.");
        List<string> captures = [];

        var error = Assert.Throws<AggregateException>(() => HikCaptureBenchmark.CompareHardwareRoi(
            captures.Add, () => throw setFailure, () => throw restoreFailure, CancellationToken.None));

        Assert.Equal(new[] { "Before" }, captures);
        Assert.Equal(new Exception[] { setFailure, restoreFailure }, error.InnerExceptions);
    }

    [Theory]
    [InlineData(18, 4, 40, null, 38)]
    [InlineData(0, 3, 8, 0L, 6)]
    [InlineData(0, 3, 8, 1L, 9)]
    public void HardwareRoiUsesTheNodeIncrementAndRetainsBayerOffsetParity(long minimum, long increment,
        long preferred, long? phaseReference, long expected)
    {
        MyCamera.MVCC_INTVALUE_EX node = new() { nMin = minimum, nMax = 100, nInc = increment };
        Assert.Equal(expected, HikCaptureBenchmark.AlignRoiNodeValue(node, minimum, 50, preferred, phaseReference));
    }

    [Fact]
    public void HardwareRoiRejectsAnOffsetGridThatCannotRetainBayerParity()
    {
        MyCamera.MVCC_INTVALUE_EX node = new() { nMin = 0, nMax = 100, nInc = 4 };
        Assert.Throws<InvalidOperationException>(() => HikCaptureBenchmark.AlignRoiNodeValue(node, 0, 50, 25, 1));
    }

    [Theory]
    [InlineData(7u, 23u)]
    [InlineData(7u, null)]
    [InlineData(23u, null)]
    public void Adc16SelectionUsesCurrentAndAdvertisedSymbolicNames(uint current, uint? supported)
    {
        MyCamera.MVCC_ENUMVALUE adc = new()
        {
            nCurValue = current, nSupportedNum = 2, nSupportValue = [7, supported ?? 16, 23]
        };

        var target = HikCaptureBenchmark.SelectAdc16(adc, value => (MyCamera.MV_OK, value == 23 ? "ADCBitDepth_16" : "ADCBitDepth_12"));

        Assert.Equal(current == 23 ? current : supported, target);
    }

    [Fact]
    public void Adc16SelectionSkipsUnavailableSymbolicsAndPropagatesUnexpectedErrors()
    {
        MyCamera.MVCC_ENUMVALUE adc = new() { nCurValue = 7, nSupportedNum = 2, nSupportValue = [7, 23] };

        Assert.Null(HikCaptureBenchmark.SelectAdc16(adc, _ => (MyCamera.MV_E_GC_ACCESS, null)));
        var failure = Assert.Throws<InvalidOperationException>(() =>
            HikCaptureBenchmark.SelectAdc16(adc, _ => (MyCamera.MV_E_GC_GENERIC, null)));
        Assert.Contains("0x80000100", failure.Message);
    }

    [Fact]
    public void AdcChangingTheCurrentPixelFormatRetainsTheOriginalColorPhase()
    {
        MyCamera.MVCC_ENUMVALUE formats = new()
        {
            nCurValue = (uint)PixelType.PixelType_Gvsp_Mono16, nSupportedNum = 3,
            nSupportValue = [(uint)PixelType.PixelType_Gvsp_Mono16, (uint)PixelType.PixelType_Gvsp_BayerRG16, (uint)PixelType.PixelType_Gvsp_BayerBG16]
        };

        var selected = HikCaptureBenchmark.SelectFormat(formats, (uint)PixelType.PixelType_Gvsp_BayerRG12);

        Assert.Equal(PixelType.PixelType_Gvsp_BayerRG16, selected.Source);
        Assert.Equal("RGB48", selected.OutputFormat);
    }

    [Theory]
    [InlineData(PixelType.PixelType_Gvsp_Mono8, PixelType.PixelType_Gvsp_Mono16, 1u, "frame.mono16.raw")]
    [InlineData(PixelType.PixelType_Gvsp_BayerRG12, PixelType.PixelType_Gvsp_BayerRG16, 3u, "frame.bayer16.raw")]
    public void OutputAndRawExportFollowTheSensorFormat(PixelType current, PixelType expected, uint channels, string rawFile)
    {
        MyCamera.MVCC_ENUMVALUE formats = new()
        {
            nCurValue = (uint)current, nSupportedNum = 4,
            nSupportValue = [(uint)expected, (uint)PixelType.PixelType_Gvsp_BayerRG12,
                (uint)PixelType.PixelType_Gvsp_BayerBG16, (uint)PixelType.PixelType_Gvsp_Mono16]
        };
        var selected = HikCaptureBenchmark.SelectFormat(formats);

        Assert.Equal(expected, selected.Source);
        Assert.Equal(channels, selected.Channels);
        Assert.Null(selected.ExpandedBayerFormat);
        Assert.Equal(rawFile, selected.RawFileName);
        Assert.Equal(channels == 1 ? "Mono16" : "RGB48", selected.OutputFormat);
        Assert.Equal(checked(4 * 2 * (int)channels * 2), HikCaptureBenchmark.OutputLength(4, 2, channels));
    }

    [Theory]
    [InlineData(PixelType.PixelType_Gvsp_BayerRG8, PixelType.PixelType_Gvsp_BayerRG12, PixelType.PixelType_Gvsp_BayerRG16, "RGGB")]
    [InlineData(PixelType.PixelType_Gvsp_BayerGR8, PixelType.PixelType_Gvsp_BayerGR12, PixelType.PixelType_Gvsp_BayerGR16, "GRBG")]
    [InlineData(PixelType.PixelType_Gvsp_BayerGB8, PixelType.PixelType_Gvsp_BayerGB12, PixelType.PixelType_Gvsp_BayerGB16, "GBRG")]
    [InlineData(PixelType.PixelType_Gvsp_BayerBG8, PixelType.PixelType_Gvsp_BayerBG12, PixelType.PixelType_Gvsp_BayerBG16, "BGGR")]
    public void AdvertisedUnpackedBayer12PreservesThePhaseAndRgb48Output(PixelType current, PixelType fallback, PixelType expanded, string phase)
    {
        MyCamera.MVCC_ENUMVALUE formats = new()
        {
            nCurValue = (uint)current, nSupportedNum = 2,
            nSupportValue = [(uint)current, (uint)fallback]
        };

        var selected = HikCaptureBenchmark.SelectFormat(formats);

        Assert.Equal(fallback, selected.Source);
        Assert.Equal(expanded, selected.ExpandedBayerFormat);
        Assert.Equal(12, selected.SourceBits);
        Assert.Equal(phase, selected.BayerPattern);
        Assert.Equal("RGB48", selected.OutputFormat);
        Assert.Equal("frame.bayer12.raw", selected.RawFileName);
    }

    [Fact]
    public void Bayer12ExpansionLeftAlignsAllSampleBits()
    {
        ushort[] source = [0xF000, 1, 0xA800, 0x0FFF];
        ushort[] output = new ushort[source.Length];

        HikCaptureBenchmark.ExpandBayer12To16(source, output);

        Assert.Equal(new ushort[] { 0, 16, 0x8000, 0xFFF0 }, output);
    }

    [Fact]
    public void Bayer12ExpansionRejectsMismatchedBufferLengths()
    {
        Assert.Throws<ArgumentException>(() => HikCaptureBenchmark.ExpandBayer12To16(new ushort[2], new ushort[1]));
    }

    [Theory]
    [InlineData(PixelType.PixelType_Gvsp_BayerRG16, PixelType.PixelType_Gvsp_BayerBG16)]
    [InlineData(PixelType.PixelType_Gvsp_BayerRG12, PixelType.PixelType_Gvsp_BayerBG12)]
    public void UnknownSensorPhaseWithMultipleBayerCandidatesIsRejected(PixelType first, PixelType second)
    {
        MyCamera.MVCC_ENUMVALUE formats = new()
        {
            nCurValue = (uint)PixelType.PixelType_Gvsp_RGB8_Packed, nSupportedNum = 2,
            nSupportValue = [(uint)first, (uint)second]
        };
        Assert.Throws<InvalidOperationException>(() => HikCaptureBenchmark.SelectFormat(formats));
    }

    [Theory]
    [InlineData(PixelType.PixelType_Gvsp_BayerRG12, PixelType.PixelType_Gvsp_BayerRG8)]
    [InlineData(PixelType.PixelType_Gvsp_RGB8_Packed, PixelType.PixelType_Gvsp_BayerRG12)]
    public void SelectsARecognizedCurrentOrUniqueAdvertisedBayer12(PixelType current, PixelType advertised)
    {
        MyCamera.MVCC_ENUMVALUE formats = new()
        {
            nCurValue = (uint)current, nSupportedNum = 1, nSupportValue = [(uint)advertised]
        };

        var selected = HikCaptureBenchmark.SelectFormat(formats);

        Assert.Equal(PixelType.PixelType_Gvsp_BayerRG12, selected.Source);
        Assert.Equal(PixelType.PixelType_Gvsp_BayerRG16, selected.ExpandedBayerFormat);
    }

    [Theory]
    [InlineData(PixelType.PixelType_Gvsp_Mono8, PixelType.PixelType_Gvsp_Mono16, 1u)]
    [InlineData(PixelType.PixelType_Gvsp_Mono12, PixelType.PixelType_Gvsp_Mono16, 1u)]
    [InlineData(PixelType.PixelType_Gvsp_BayerRG8, PixelType.PixelType_Gvsp_BayerRG16, 3u)]
    [InlineData(PixelType.PixelType_Gvsp_BayerGR8, PixelType.PixelType_Gvsp_BayerGR16, 3u)]
    [InlineData(PixelType.PixelType_Gvsp_BayerGB8, PixelType.PixelType_Gvsp_BayerGB16, 3u)]
    [InlineData(PixelType.PixelType_Gvsp_BayerBG8, PixelType.PixelType_Gvsp_BayerBG16, 3u)]
    public void KnownPhaseSelectsDepthForSdkVerificationWhenCurrentEnumerationOmitsIt(PixelType current, PixelType expected, uint channels)
    {
        MyCamera.MVCC_ENUMVALUE formats = new()
        {
            nCurValue = (uint)current, nSupportedNum = 1, nSupportValue = [(uint)current]
        };
        var selected = HikCaptureBenchmark.SelectFormat(formats);

        Assert.Equal(expected, selected.Source);
        Assert.Equal(channels, selected.Channels);
    }

    [Fact]
    public void OutputAllocationRejectsOversizedFrames()
    {
        Assert.Throws<OverflowException>(() => HikCaptureBenchmark.OutputLength(uint.MaxValue, uint.MaxValue, 3));
    }

    [Theory]
    [InlineData("frame.mono16.raw")]
    [InlineData("frame.bayer12.raw")]
    [InlineData("frame.bayer16.raw")]
    public void RawExportKeepsExactSourceBytesAndTheDeclaredEntry(string rawFile)
    {
        string path = Path.Combine(Path.GetTempPath(), $"HikRawTest-{Guid.NewGuid():N}.zip");
        bool color = rawFile != "frame.mono16.raw";
        byte[] payload = color ? new byte[512 * 512 * sizeof(ushort)] : [0, 1, 128, 255, 0, 0, 12, 34];
        byte[] reference = color ? new byte[payload.Length * 3] : [];
        if (color)
        {
            var random = new Random(31);
            random.NextBytes(payload);
            random.NextBytes(reference);
        }
        IntPtr buffer = Marshal.AllocHGlobal(payload.Length);
        try
        {
            Marshal.Copy(payload, 0, buffer, payload.Length);
            HikRawFrameExport.Save(path, buffer, payload.Length, rawFile, new { RawFile = rawFile }, reference, CancellationToken.None);
            using var zip = ZipFile.OpenRead(path);
            using var source = zip.GetEntry(rawFile)!.Open();
            using var output = new MemoryStream();
            source.CopyTo(output);
            Assert.Equal(payload, output.ToArray());
            using var metadata = new StreamReader(zip.GetEntry("metadata.json")!.Open());
            var manifest = JObject.Parse(metadata.ReadToEnd());
            Assert.Equal(rawFile, manifest.Value<string>("RawFile"));
            Assert.Equal(color ? 2 : 1, manifest.Value<int>("SchemaVersion"));
            if (color)
            {
                var sdk = Assert.IsType<JObject>(manifest["SdkReference"]);
                Assert.Equal("RGB16_Packed", sdk.Value<string>("PixelFormat"));
                Assert.Equal("little-endian", sdk.Value<string>("ByteOrder"));
                Assert.Equal(reference.Length, sdk.Value<int>("ByteLength"));
                Assert.Equal(Convert.ToHexString(SHA256.HashData(reference)), sdk.Value<string>("Sha256"));
            }
            else Assert.Null(manifest["SdkReference"]);
            Assert.Equal(2, zip.Entries.Count);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            File.Delete(path);
        }
    }
}
