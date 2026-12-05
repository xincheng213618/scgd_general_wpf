using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Algorithms;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.BatchProcessing;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImagingCorrection;
using OpenCvSharp;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImagingCorrectionV1Tests
{
    public static TheoryData<AlgorithmImageFormat> CanonicalFormats => new()
    {
        AlgorithmImageFormat.Gray8, AlgorithmImageFormat.Gray16, AlgorithmImageFormat.Gray32Float,
        AlgorithmImageFormat.Bgr24, AlgorithmImageFormat.Bgr48, AlgorithmImageFormat.Bgr96Float,
        AlgorithmImageFormat.Bgra32, AlgorithmImageFormat.Bgra64, AlgorithmImageFormat.Bgra128Float,
    };

    [Fact]
    public void ValidationRejectsThresholdGainEnumRadiusAndProvenanceDrift()
    {
        ImagingCorrectionParameters parameters = new()
        {
            ReferenceZeroThresholdNormalized = 0.8,
            ReferenceSaturationThresholdNormalized = 0.7,
            MinimumValidReferenceFraction = 1.1,
            MinimumGain = 5,
            MaximumGain = 4,
            BadPixelRadius = 8,
            InvalidReferencePolicy = (InvalidReferencePixelPolicy)999,
            OutputRangePolicy = (ImagingCorrectionOutputRangePolicy)999,
            CalibrationSource = string.Empty,
            CalibrationVersion = string.Empty,
            CalibrationChecksum = null!,
        };
        AlgorithmValidationResult validation = parameters.Validate();
        Assert.Contains(validation.Issues, value => value.Code == "reference_threshold_order");
        Assert.Contains(validation.Issues, value => value.Code == "gain_order");
        Assert.Contains(validation.Issues, value => value.Path == nameof(ImagingCorrectionParameters.BadPixelRadius));
        Assert.Contains(validation.Issues, value => value.Path == nameof(ImagingCorrectionParameters.InvalidReferencePolicy));
        Assert.Contains(validation.Issues, value => value.Path == nameof(ImagingCorrectionParameters.OutputRangePolicy));
        Assert.Contains(validation.Issues, value => value.Path == nameof(ImagingCorrectionParameters.CalibrationSource));
        Assert.Contains(validation.Issues, value => value.Path == nameof(ImagingCorrectionParameters.CalibrationChecksum));
    }

    [Theory]
    [MemberData(nameof(CanonicalFormats))]
    public async Task DisabledPipelineIsPixelExactAndInputReadonlyForEveryCanonicalFormat(AlgorithmImageFormat format)
    {
        using AlgorithmImageBuffer source = Pattern(7, 5, format, 123, 117);
        byte[] before = source.Data.ToArray();
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters());
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        AlgorithmImageBuffer output = Image(result, "corrected-image");
        Assert.Equal(format, output.Format);
        Assert.Equal(123, output.DpiX);
        Assert.Equal(117, output.DpiY);
        Assert.Equal(before, output.Data.ToArray());
        Assert.Equal(before, source.Data.ToArray());
        Assert.All(Image(result, "correction-validity-mask").Data.ToArray(), value => Assert.Equal(byte.MaxValue, value));
        Assert.Contains(result.Diagnostics.Messages, value => value.Code == "imaging_correction_identity");
    }

    [Fact]
    public async Task DarkFlatAndResidualShadingHaveDeterministicFloatGoldenAndProvenance()
    {
        using AlgorithmImageBuffer source = FloatBuffer(2, 1, [0.5f, 0.5f]);
        using AlgorithmImageBuffer dark = FloatBuffer(2, 1, [0.1f, 0.1f]);
        using AlgorithmImageBuffer flat = FloatBuffer(2, 1, [0.5f, 0.5f]);
        using AlgorithmImageBuffer shading = FloatBuffer(2, 1, [0.3f, 0.5f]);
        ImagingCorrectionParameters parameters = new()
        {
            EnableDarkFrame = true,
            EnableFlatField = true,
            EnableShading = true,
            OutputRangePolicy = ImagingCorrectionOutputRangePolicy.PreserveFloatingPoint,
            CalibrationSource = "numeric-fixture",
            CalibrationVersion = "v4",
            CalibrationChecksum = "sha256:set",
        };
        using AlgorithmResult result = await RunAsync(source, parameters,
        [
            Input("dark-frame", dark, "dark.tif", "sha256:dark"),
            Input("flat-field", flat, "flat.tif", "sha256:flat"),
            Input("shading-reference", shading, "shading.tif", "sha256:shading"),
        ], presetId: "fixture-preset");
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        ReadOnlySpan<byte> bytes = Image(result, "corrected-image").Data.Span;
        Assert.Equal(0.6f, BinaryPrimitives.ReadSingleLittleEndian(bytes[..4]), 5);
        Assert.Equal(0.3f, BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(4, 4)), 5);
        AlgorithmStructuredDataArtifact structured = result.GetArtifact<AlgorithmStructuredDataArtifact>("imaging-correction")!;
        Assert.Equal(ImagingCorrectionAlgorithmProvider.ResultSchema, structured.Schema);
        Assert.Equal("fixture-preset", structured.Data.GetProperty("presetId").GetString());
        Assert.Equal("numeric-fixture", structured.Data.GetProperty("calibration").GetProperty("source").GetString());
        Assert.Equal(4, result.GetArtifact<AlgorithmTableArtifact>("imaging-correction-provenance")!.Rows.Count);
        Assert.Equal(new[] { 0.5f, 0.5f }, ReadFloats(source));
    }

    [Fact]
    public async Task Gray16DarkGoldenAndBgraAlphaPolicyPreserveBitDepthAndChannelSemantics()
    {
        using AlgorithmImageBuffer graySource = UShortBuffer(2, 1, [32768, 50000]);
        using AlgorithmImageBuffer grayDark = UShortBuffer(2, 1, [8192, 1000]);
        using AlgorithmResult gray = await RunAsync(graySource, new ImagingCorrectionParameters { EnableDarkFrame = true }, [Input("dark-frame", grayDark)]);
        Assert.Equal(AlgorithmImageFormat.Gray16, Image(gray, "corrected-image").Format);
        Assert.Equal(new ushort[] { 24576, 49000 }, ReadUShorts(Image(gray, "corrected-image")));

        const int width = 13;
        byte[] sourceColors = RepeatColor([100, 110, 120, 77]);
        using AlgorithmImageBuffer colorSource = new(width, 1, width * 4, AlgorithmImageFormat.Bgra32, sourceColors);
        using AlgorithmImageBuffer colorDark = new(width, 1, width * 4, AlgorithmImageFormat.Bgra32, RepeatColor([125, 10, 10, 255]));
        using AlgorithmResult color = await RunAsync(colorSource, new ImagingCorrectionParameters { EnableDarkFrame = true }, [Input("dark-frame", colorDark)]);
        Assert.Equal(RepeatColor([0, 100, 110, 77]), Image(color, "corrected-image").Data.ToArray());
        Assert.Equal(RepeatColor([100, 110, 120, 77]), colorSource.Data.ToArray());
        Assert.Equal(width, Measurement(color, "imaging-correction.clipped_low_samples"));

        using AlgorithmImageBuffer floatingSource = FloatBuffer(1, 1, [0.1f]);
        using AlgorithmImageBuffer floatingDark = FloatBuffer(1, 1, [0.2f]);
        using AlgorithmResult preserved = await RunAsync(floatingSource, new ImagingCorrectionParameters
        {
            EnableDarkFrame = true,
            OutputRangePolicy = ImagingCorrectionOutputRangePolicy.PreserveFloatingPoint,
        }, [Input("dark-frame", floatingDark)]);
        Assert.Equal(-0.1f, ReadFloats(Image(preserved, "corrected-image"))[0], 5);

        static byte[] RepeatColor(byte[] pixel) => Enumerable.Repeat(pixel, width).SelectMany(value => value).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargePaddedGray16CorrectionPreservesAllRowsAndDiagnosticCounts(bool includeSaturation)
    {
        const int width = 1051, height = 1001, sourceStride = width * 2 + 3, darkStride = width * 2 + 7;
        byte[] sourceBytes = new byte[sourceStride * height], darkBytes = new byte[darkStride * height];
        byte[] expectedPixels = new byte[width * height * 2], expectedMask = new byte[width * height];
        int invalidPixels = 0, clippedSamples = 0;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int pattern = (x + y * 3) % 17;
                bool invalid = includeSaturation && pattern == 0, clips = pattern == 1;
                ushort raw = clips ? (ushort)1500 : (ushort)6000;
                ushort darkValue = invalid ? ushort.MaxValue : (ushort)2500;
                ushort expected = invalid ? (ushort)16384 : clips ? (ushort)0 : (ushort)3500;
                int index = y * width + x;
                BinaryPrimitives.WriteUInt16LittleEndian(sourceBytes.AsSpan(y * sourceStride + x * 2), raw);
                BinaryPrimitives.WriteUInt16LittleEndian(darkBytes.AsSpan(y * darkStride + x * 2), darkValue);
                BinaryPrimitives.WriteUInt16LittleEndian(expectedPixels.AsSpan(index * 2), expected);
                expectedMask[index] = invalid ? (byte)0 : byte.MaxValue;
                if (invalid) invalidPixels++;
                if (clips) clippedSamples++;
            }

        using var source = new AlgorithmImageBuffer(width, height, sourceStride, AlgorithmImageFormat.Gray16, sourceBytes);
        using var dark = new AlgorithmImageBuffer(width, height, darkStride, AlgorithmImageFormat.Gray16, darkBytes);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableDarkFrame = true,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.FillConstant,
            InvalidReferenceFillNormalized = 0.25,
        }, [Input("dark-frame", dark)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(expectedPixels, Image(result, "corrected-image").Data.ToArray());
        Assert.Equal(expectedMask, Image(result, "correction-validity-mask").Data.ToArray());
        Assert.Equal(invalidPixels, Measurement(result, "imaging-correction.invalid_pixel_count"));
        Assert.Equal(clippedSamples, Measurement(result, "imaging-correction.clipped_low_samples"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DarkReferenceRejectsTheExactSaturationCodeUnlessThresholdIsHigher(bool thresholdAboveCode)
    {
        using AlgorithmImageBuffer source = UShortBuffer(3, 1, [60000, 60000, 60000]);
        using AlgorithmImageBuffer dark = UShortBuffer(3, 1, [30000, 30001, 30002]);
        double boundary = 30001 / 65535d;
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableDarkFrame = true,
            ReferenceSaturationThresholdNormalized = thresholdAboveCode ? Math.BitIncrement(boundary) : boundary,
            MinimumValidReferenceFraction = 0,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
        }, [Input("dark-frame", dark)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(new ushort[] { 30000, thresholdAboveCode ? (ushort)29999 : (ushort)60000, 60000 },
            ReadUShorts(Image(result, "corrected-image")));
        Assert.Equal(new byte[] { 255, thresholdAboveCode ? (byte)255 : (byte)0, 0 },
            Image(result, "correction-validity-mask").Data.ToArray());
        var stage = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("imaging-correction-stages")!.Rows,
            row => row["Stage"].GetString() == "dark-frame");
        Assert.Equal(thresholdAboveCode ? 2 : 1, stage["ValidSamples"].GetInt64());
        double lower = 30000 / 65535d;
        Assert.Equal(thresholdAboveCode ? (lower + boundary) / 2 : lower, stage["Target0"].GetDouble());
    }

    [Fact]
    public async Task PaddedBgra64DarkKeepsPerChannelCountsAndRasterOrderMeans()
    {
        const int width = 3, height = 2, packedStride = width * 8, darkStride = packedStride + 1;
        const int boundary = 30001;
        ushort[] darkCodes =
        [
            30000, 13, 101, 65535,   1, boundary, 209, 65535,  boundary, 774, 30000, 65535,
            923, 21, 30002, 65535,   30002, 881, 23, 65535,   83, 16385, 11, 65535,
        ];
        byte[] sourcePixels = new byte[height * packedStride], darkPixels = new byte[height * darkStride];
        Array.Fill(darkPixels, byte.MaxValue);
        for (int index = 0; index < darkCodes.Length; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(sourcePixels.AsSpan(index * 2), index % 4 == 3 ? (ushort)77 : (ushort)40000);
            BinaryPrimitives.WriteUInt16LittleEndian(darkPixels.AsSpan(index / (width * 4) * darkStride + index % (width * 4) * 2), darkCodes[index]);
        }
        using var source = new AlgorithmImageBuffer(width, height, packedStride, AlgorithmImageFormat.Bgra64, sourcePixels);
        using var dark = new AlgorithmImageBuffer(width, height, darkStride, AlgorithmImageFormat.Bgra64, darkPixels);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableDarkFrame = true,
            ReferenceSaturationThresholdNormalized = Normalize(boundary),
            MinimumValidReferenceFraction = 0,
        }, [Input("dark-frame", dark)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(new byte[] { 255, 0, 0, 0, 0, 255 }, Image(result, "correction-validity-mask").Data.ToArray());
        var stage = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("imaging-correction-stages")!.Rows,
            row => row["Stage"].GetString() == "dark-frame");
        Assert.Equal(2, stage["ValidPixels"].GetInt64());
        Assert.Equal(14, stage["ValidSamples"].GetInt64());
        Assert.Equal(4, stage["InvalidSamples"].GetInt64());
        Assert.Equal((Normalize(30000) + Normalize(1) + Normalize(923) + Normalize(83)) / 4, stage["Target0"].GetDouble());
        Assert.Equal((Normalize(13) + Normalize(774) + Normalize(21) + Normalize(881) + Normalize(16385)) / 5, stage["Target1"].GetDouble());
        Assert.Equal((Normalize(101) + Normalize(209) + Normalize(30000) + Normalize(23) + Normalize(11)) / 5, stage["Target2"].GetDouble());

        static double Normalize(ushort sample) => sample / 65535d;
    }

    [Fact]
    public async Task PaddedGray16FlatFieldKeepsStrictBoundsAndRasterOrderTargets()
    {
        using AlgorithmImageBuffer source = UShortBuffer(3, 2, [9000, 9000, 9000, 9000, 9000, 9000]);
        using AlgorithmImageBuffer dark = UShortBuffer(3, 2, [1000, 1000, 1000, 1000, 2000, 2200]);
        byte[] paddedFlat = new byte[14];
        Array.Fill(paddedFlat, byte.MaxValue);
        ushort[] flatCodes = [3000, 3001, 5000, 8000, 5000, 8001];
        for (int index = 0; index < flatCodes.Length; index++)
            BinaryPrimitives.WriteUInt16LittleEndian(paddedFlat.AsSpan(index / 3 * 7 + index % 3 * 2), flatCodes[index]);
        using AlgorithmImageBuffer flat = new(3, 2, 7, AlgorithmImageFormat.Gray16, paddedFlat);

        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableDarkFrame = true,
            EnableFlatField = true,
            ReferenceZeroThresholdNormalized = Response(3000, 1000),
            ReferenceSaturationThresholdNormalized = 8000 / 65535d,
        }, [Input("dark-frame", dark), Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(new byte[] { 0, 255, 255, 0, 255, 0 }, Image(result, "correction-validity-mask").Data.ToArray());
        var stage = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("imaging-correction-stages")!.Rows,
            row => row["Stage"].GetString() == "flat-field");
        Assert.Equal(3, stage["ValidPixels"].GetInt64());
        Assert.Equal(3, stage["ValidSamples"].GetInt64());
        Assert.Equal((Response(3001, 1000) + Response(5000, 1000) + Response(5000, 2000)) / 3,
            stage["Target0"].GetDouble());

        static double Response(ushort flat, ushort dark) => flat / 65535d - dark / 65535d;
    }


    [Theory]
    [InlineData(AlgorithmImageFormat.Bgra64, InvalidReferencePixelPolicy.FillConstant)]
    [InlineData(AlgorithmImageFormat.Bgr48, InvalidReferencePixelPolicy.FillConstant)]
    [InlineData(AlgorithmImageFormat.Bgr48, InvalidReferencePixelPolicy.PreserveSource)]
    public async Task LargePaddedUInt16ColorFlatFieldPreservesExactClampsAndValidity(
        AlgorithmImageFormat format, InvalidReferencePixelPolicy invalidPolicy)
    {
        int width = format == AlgorithmImageFormat.Bgr48 ? 1051 : 521;
        int height = format == AlgorithmImageFormat.Bgr48 ? 1001 : 513;
        int channels = format.Channels(), pixelBytes = format.BytesPerPixel();
        int packedBytes = width * pixelBytes, sourceStride = packedBytes + 3, flatStride = packedBytes + 5;
        const double peak = ushort.MaxValue, zero = 1000 / peak, fill = 0.5;
        double saturation = Math.BitIncrement(64512 / peak);
        ushort[] referenceCodes = [1000, 1001, 8000, 27000, 42021, 64512, 64513, 19005, 47111, 2000];
        byte[] sourceBytes = new byte[sourceStride * height], flatBytes = new byte[flatStride * height];
        byte[] expected = new byte[packedBytes * height], expectedMask = new byte[width * height];
        double[] targets = new double[3];
        int[] counts = new int[3];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                for (int channel = 0; channel < channels; channel++)
                {
                    int offset = x * pixelBytes + channel * sizeof(ushort);
                    ushort sample = (ushort)((179 * x + 251 * y + 5119 * channel) & ushort.MaxValue);
                    ushort reference = channel == 3 ? ushort.MaxValue : referenceCodes[(x + 3 * y + channel) % referenceCodes.Length];
                    BinaryPrimitives.WriteUInt16LittleEndian(sourceBytes.AsSpan(y * sourceStride + offset), sample);
                    BinaryPrimitives.WriteUInt16LittleEndian(flatBytes.AsSpan(y * flatStride + offset), reference);
                    double normalized = reference / peak;
                    if (channel < 3 && normalized > zero && normalized < saturation)
                    {
                        counts[channel]++;
                        targets[channel] += normalized;
                    }
                }
        for (int channel = 0; channel < 3; channel++) targets[channel] /= counts[channel];

        int invalid = 0, clipped = 0;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                bool valid = true;
                for (int channel = 0; channel < channels; channel++)
                {
                    int offset = x * pixelBytes + channel * sizeof(ushort);
                    ushort sample = BinaryPrimitives.ReadUInt16LittleEndian(sourceBytes.AsSpan(y * sourceStride + offset));
                    if (channel < 3)
                    {
                        double response = BinaryPrimitives.ReadUInt16LittleEndian(flatBytes.AsSpan(y * flatStride + offset)) / peak;
                        bool included = response > zero && response < saturation;
                        valid &= included;
                        double value = included ? (sample / peak) * Math.Clamp(targets[channel] / response, 0.25, 3) : fill;
                        if (value > 1) clipped++;
                        if (included || invalidPolicy == InvalidReferencePixelPolicy.FillConstant)
                            sample = (ushort)Math.Round(Math.Clamp(value, 0, 1) * peak, MidpointRounding.AwayFromZero);
                    }
                    BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan(y * packedBytes + offset), sample);
                }
                expectedMask[y * width + x] = valid ? byte.MaxValue : (byte)0;
                if (!valid) invalid++;
            }

        using AlgorithmImageBuffer source = new(width, height, sourceStride, format, sourceBytes);
        using AlgorithmImageBuffer flat = new(width, height, flatStride, format, flatBytes);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true, ReferenceZeroThresholdNormalized = zero, ReferenceSaturationThresholdNormalized = saturation,
            MinimumValidReferenceFraction = 0.3, MinimumGain = 0.25, MaximumGain = 3,
            InvalidReferencePolicy = invalidPolicy, InvalidReferenceFillNormalized = fill,
        }, [Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(expected, Image(result, "corrected-image").Data.ToArray());
        Assert.Equal(expectedMask, Image(result, "correction-validity-mask").Data.ToArray());
        Assert.Equal(invalid, Measurement(result, "imaging-correction.invalid_pixel_count"));
        Assert.Equal(clipped, Measurement(result, "imaging-correction.clipped_high_samples"));
        var stage = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("imaging-correction-stages")!.Rows,
            row => row["Stage"].GetString() == "flat-field");
        Assert.Equal(width * height - invalid, stage["ValidPixels"].GetInt64());
        Assert.Equal(counts.Sum(), stage["ValidSamples"].GetInt64());
        Assert.Equal(width * height * 3 - counts.Sum(), stage["InvalidSamples"].GetInt64());
        Assert.Equal(targets[0], stage["Target0"].GetDouble());
        Assert.Equal(targets[1], stage["Target1"].GetDouble());
        Assert.Equal(targets[2], stage["Target2"].GetDouble());
    }

    [Fact]
    public async Task ZeroAndSaturatedReferencesFollowStructuredPoliciesAndRangeRules()
    {
        using AlgorithmImageBuffer source = ByteBuffer(2, 1, [100, 100]);
        using AlgorithmImageBuffer flat = ByteBuffer(2, 1, [0, 128]);
        ImagingCorrectionParameters preserve = new()
        {
            EnableFlatField = true,
            MinimumValidReferenceFraction = 0.5,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
        };
        using AlgorithmResult result = await RunAsync(source, preserve, [Input("flat-field", flat)]);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(new byte[] { 100, 100 }, Image(result, "corrected-image").Data.ToArray());
        Assert.Equal(new byte[] { 0, 255 }, Image(result, "correction-validity-mask").Data.ToArray());

        using AlgorithmImageBuffer rejectSource = ByteBuffer(2, 1, [100, 100]);
        using AlgorithmImageBuffer rejectFlat = ByteBuffer(2, 1, [0, 255]);
        using AlgorithmResult rejected = await RunAsync(rejectSource, WithPolicy(InvalidReferencePixelPolicy.RejectInvocation), [Input("flat-field", rejectFlat)]);
        Assert.Equal(AlgorithmResultStatus.Failed, rejected.Status);
        Assert.Contains(rejected.Failures, value => value.Code == "reference_valid_fraction_too_low" || value.Code == "invalid_reference_pixel");

        using AlgorithmImageBuffer darkSource = ByteBuffer(2, 1, [100, 100]);
        using AlgorithmImageBuffer saturatedDark = ByteBuffer(2, 1, [255, 10]);
        using AlgorithmResult darkResult = await RunAsync(darkSource, new ImagingCorrectionParameters
        {
            EnableDarkFrame = true,
            MinimumValidReferenceFraction = 0.5,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
        }, [Input("dark-frame", saturatedDark)]);
        Assert.Equal(new byte[] { 100, 90 }, Image(darkResult, "corrected-image").Data.ToArray());
        Assert.Equal(new byte[] { 0, 255 }, Image(darkResult, "correction-validity-mask").Data.ToArray());

        static ImagingCorrectionParameters WithPolicy(InvalidReferencePixelPolicy policy) => new()
        {
            EnableFlatField = true,
            MinimumValidReferenceFraction = 0,
            InvalidReferencePolicy = policy,
        };
    }

    [Fact]
    public async Task ColorReferenceValidityRequiresEveryCorrectedChannelAtTheSamePixel()
    {
        using AlgorithmImageBuffer source = new(1, 1, 3, AlgorithmImageFormat.Bgr24, [100, 100, 100]);
        using AlgorithmImageBuffer flat = new(1, 1, 3, AlgorithmImageFormat.Bgr24, [0, 128, 128]);

        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            MinimumValidReferenceFraction = 0.5,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
        }, [Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
        Assert.Contains(result.Failures, failure => failure.Code == "reference_valid_fraction_too_low");
        Assert.Empty(result.Artifacts);
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Gray8)]
    [InlineData(AlgorithmImageFormat.Gray16)]
    [InlineData(AlgorithmImageFormat.Gray32Float)]
    public async Task SingleChannelAllInvalidReferenceFailsEvenWhenMinimumFractionIsZero(AlgorithmImageFormat format)
    {
        using AlgorithmImageBuffer source = format switch
        {
            AlgorithmImageFormat.Gray8 => ByteBuffer(1, 1, [100]),
            AlgorithmImageFormat.Gray16 => UShortBuffer(1, 1, [30_000]),
            _ => FloatBuffer(1, 1, [0.5f]),
        };
        using AlgorithmImageBuffer flat = format switch
        {
            AlgorithmImageFormat.Gray8 => ByteBuffer(1, 1, [0]),
            AlgorithmImageFormat.Gray16 => UShortBuffer(1, 1, [0]),
            _ => FloatBuffer(1, 1, [0]),
        };

        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            MinimumValidReferenceFraction = 0,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
        }, [Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
        Assert.Contains(result.Failures, failure => failure.Code == "reference_valid_fraction_too_low");
    }

    [Fact]
    public async Task BgraAlphaParticipatesInPixelValidityOnlyWhenCorrectionIsEnabled()
    {
        using AlgorithmImageBuffer source = new(1, 1, 4, AlgorithmImageFormat.Bgra32, [100, 100, 100, 200]);
        using AlgorithmImageBuffer flat = new(1, 1, 4, AlgorithmImageFormat.Bgra32, [128, 128, 128, 0]);
        using AlgorithmResult alphaPreserved = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            CorrectAlpha = false,
            MinimumValidReferenceFraction = 1,
        }, [Input("flat-field", flat)]);
        Assert.Equal(AlgorithmResultStatus.Succeeded, alphaPreserved.Status);
        Assert.Equal(byte.MaxValue, Assert.Single(Image(alphaPreserved, "correction-validity-mask").Data.ToArray()));

        using AlgorithmImageBuffer correctedSource = new(1, 1, 4, AlgorithmImageFormat.Bgra32, [100, 100, 100, 200]);
        using AlgorithmImageBuffer correctedFlat = new(1, 1, 4, AlgorithmImageFormat.Bgra32, [128, 128, 128, 0]);
        using AlgorithmResult alphaCorrected = await RunAsync(correctedSource, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            CorrectAlpha = true,
            MinimumValidReferenceFraction = 0.5,
        }, [Input("flat-field", correctedFlat)]);
        Assert.Equal(AlgorithmResultStatus.Failed, alphaCorrected.Status);
        Assert.Contains(alphaCorrected.Failures, failure => failure.Code == "reference_valid_fraction_too_low");
    }

    [Fact]
    public async Task StageValidityMetricsAndMaskUseTheSameAllChannelsPixelRuleAtTheBoundary()
    {
        using AlgorithmImageBuffer source = new(2, 1, 6, AlgorithmImageFormat.Bgr24, [100, 100, 100, 100, 100, 100]);
        using AlgorithmImageBuffer flat = new(2, 1, 6, AlgorithmImageFormat.Bgr24, [0, 128, 128, 128, 128, 128]);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            MinimumValidReferenceFraction = 0.5,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
        }, [Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(new byte[] { 0, 255 }, Image(result, "correction-validity-mask").Data.ToArray());
        Assert.Equal(0.5, Measurement(result, "imaging-correction.valid_fraction"), 12);
        Assert.Equal(1, result.GetArtifact<AlgorithmStructuredDataArtifact>("imaging-correction")!
            .Data.GetProperty("output").GetProperty("validPixels").GetInt64());
        Assert.Equal(0.5, Measurement(result, "imaging-correction.flat_valid_fraction"), 12);
        IReadOnlyDictionary<string, JsonElement> flatStage = Assert.Single(
            result.GetArtifact<AlgorithmTableArtifact>("imaging-correction-stages")!.Rows,
            row => row["Stage"].GetString() == "flat-field");
        Assert.Equal(1, flatStage["ValidPixels"].GetInt64());
        Assert.Equal(1, flatStage["InvalidPixels"].GetInt64());
        Assert.Equal(0.5, flatStage["ValidFraction"].GetDouble(), 12);
    }

    [Fact]
    public async Task PreserveFloatingPointRejectsGainOverflowBeforePublishingInfinityAsValid()
    {
        using AlgorithmImageBuffer source = FloatBuffer(2, 1, [float.MaxValue, 0.5f]);
        using AlgorithmImageBuffer flat = FloatBuffer(2, 1, [0.00001f, 0.5f]);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            MaximumGain = 1_000_000,
            MinimumValidReferenceFraction = 0.5,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
            OutputRangePolicy = ImagingCorrectionOutputRangePolicy.PreserveFloatingPoint,
        }, [Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        float[] output = ReadFloats(Image(result, "corrected-image"));
        Assert.Equal(float.MaxValue, output[0]);
        Assert.True(float.IsFinite(output[1]));
        Assert.Equal(new byte[] { 0, 255 }, Image(result, "correction-validity-mask").Data.ToArray());
        Assert.Equal(1, Measurement(result, "imaging-correction.non_finite_output_sample_count"));
    }

    [Fact]
    public async Task NonFiniteFloatInputsAreInvalidAndNeverCopiedIntoSuccessfulOutput()
    {
        using AlgorithmImageBuffer source = FloatBuffer(4, 1, [float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.5f]);
        using AlgorithmImageBuffer flat = FloatBuffer(4, 1, [0.5f, 0.5f, 0.5f, 0.5f]);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            MinimumValidReferenceFraction = 0.25,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
            OutputRangePolicy = ImagingCorrectionOutputRangePolicy.PreserveFloatingPoint,
        }, [Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.All(ReadFloats(Image(result, "corrected-image")), value => Assert.True(float.IsFinite(value)));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Image(result, "correction-validity-mask").Data.ToArray());
        Assert.Equal(3, Measurement(result, "imaging-correction.non_finite_output_sample_count"));
    }

    [Fact]
    public async Task AllFloatOutputsOutsideTheTargetRangeFailAndReleaseArtifacts()
    {
        using AlgorithmImageBuffer source = FloatBuffer(2, 1, [float.MaxValue, float.MaxValue]);
        using AlgorithmImageBuffer flat = FloatBuffer(2, 1, [0.25f, 0.75f]);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            MinimumGain = 2,
            MaximumGain = 2,
            MinimumValidReferenceFraction = 0,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
            OutputRangePolicy = ImagingCorrectionOutputRangePolicy.PreserveFloatingPoint,
        }, [Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
        Assert.Contains(result.Failures, failure => failure.Code == "correction_no_valid_pixels");
        Assert.Empty(result.Artifacts);
    }

    [Fact]
    public async Task FloatAlphaRemainsFiniteAndUnchangedWhenColorGainOverflows()
    {
        using AlgorithmImageBuffer source = FloatBuffer(2, 1,
        [
            float.MaxValue, 0.25f, 0.5f, 0.75f,
            0.25f, 0.25f, 0.5f, 0.5f,
        ], AlgorithmImageFormat.Bgra128Float);
        using AlgorithmImageBuffer flat = FloatBuffer(2, 1,
        [
            0.00001f, 0.5f, 0.5f, float.NaN,
            0.5f, 0.5f, 0.5f, float.NaN,
        ], AlgorithmImageFormat.Bgra128Float);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableFlatField = true,
            CorrectAlpha = false,
            MaximumGain = 1_000_000,
            MinimumValidReferenceFraction = 0.5,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.PreserveSource,
            OutputRangePolicy = ImagingCorrectionOutputRangePolicy.PreserveFloatingPoint,
        }, [Input("flat-field", flat)]);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        float[] output = ReadFloats(Image(result, "corrected-image"));
        Assert.Equal(0.75f, output[3]);
        Assert.Equal(0.5f, output[7]);
        Assert.All(output, value => Assert.True(float.IsFinite(value)));
        Assert.Equal(new byte[] { 0, 255 }, Image(result, "correction-validity-mask").Data.ToArray());
    }

    [Fact]
    public async Task BadPixelMapUsesGoodNeighborMedianAndReportsUnresolvedPixels()
    {
        using AlgorithmImageBuffer source = ByteBuffer(5, 1, [10, 20, 255, 40, 50]);
        using AlgorithmImageBuffer map = ByteBuffer(5, 1, [0, 0, 255, 0, 0]);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            EnableBadPixelCorrection = true,
            BadPixelRadius = 1,
        }, [Input("bad-pixel-map", map)]);
        Assert.Equal(new byte[] { 10, 20, 30, 40, 50 }, Image(result, "corrected-image").Data.ToArray());
        Assert.Equal(1, Measurement(result, "imaging-correction.bad_pixels_marked"));
        Assert.Equal(1, Measurement(result, "imaging-correction.bad_pixels_corrected"));

        using AlgorithmImageBuffer unresolvedSource = ByteBuffer(3, 1, [1, 2, 3]);
        using AlgorithmImageBuffer unresolvedMap = ByteBuffer(3, 1, [255, 255, 255]);
        using AlgorithmResult unresolved = await RunAsync(unresolvedSource, new ImagingCorrectionParameters
        {
            EnableBadPixelCorrection = true,
            InvalidReferencePolicy = InvalidReferencePixelPolicy.FillConstant,
            InvalidReferenceFillNormalized = 0.25,
        }, [Input("bad-pixel-map", unresolvedMap)]);
        Assert.Equal(new byte[] { 64, 64, 64 }, Image(unresolved, "corrected-image").Data.ToArray());
        Assert.Equal(3, Measurement(unresolved, "imaging-correction.bad_pixels_unresolved"));
        Assert.Equal(0, Measurement(unresolved, "imaging-correction.valid_pixel_count"));
    }

    [Fact]
    public async Task NamedInputShapeFormatColorSpaceAndRoiFailuresAreStructured()
    {
        using AlgorithmImageBuffer source = ByteBuffer(2, 2, [1, 2, 3, 4]);
        using AlgorithmResult missing = await RunAsync(source, new ImagingCorrectionParameters { EnableDarkFrame = true });
        Assert.Contains(missing.Failures, value => value.Code == "reference_input_missing");

        using AlgorithmImageBuffer wrongSizeSource = ByteBuffer(2, 2, [1, 2, 3, 4]);
        using AlgorithmImageBuffer wrongSize = ByteBuffer(1, 1, [1]);
        using AlgorithmResult size = await RunAsync(wrongSizeSource, new ImagingCorrectionParameters { EnableDarkFrame = true }, [Input("dark-frame", wrongSize)]);
        Assert.Contains(size.Failures, value => value.Code == "reference_size_mismatch");

        using AlgorithmImageBuffer colorSource = ByteBuffer(2, 2, [1, 2, 3, 4]);
        using AlgorithmImageBuffer colorDark = ByteBuffer(2, 2, [1, 1, 1, 1]);
        using AlgorithmResult color = await RunAsync(colorSource, new ImagingCorrectionParameters { EnableDarkFrame = true },
            [new AlgorithmInput { Name = "dark-frame", Image = colorDark, Ownership = AlgorithmInputOwnership.Borrowed, ColorSpace = "linear" }]);
        Assert.Contains(color.Failures, value => value.Code == "reference_color_space_mismatch");

        using AlgorithmImageBuffer formatSource = ByteBuffer(2, 2, [1, 2, 3, 4]);
        using AlgorithmImageBuffer wrongFormat = UShortBuffer(2, 2, [1, 1, 1, 1]);
        using AlgorithmResult format = await RunAsync(formatSource, new ImagingCorrectionParameters { EnableDarkFrame = true }, [Input("dark-frame", wrongFormat)]);
        Assert.Contains(format.Failures, value => value.Code == "reference_format_mismatch");

        using AlgorithmImageBuffer mapSource = ByteBuffer(2, 2, [1, 2, 3, 4]);
        using AlgorithmImageBuffer wrongMap = UShortBuffer(2, 2, [0, 0, 0, 0]);
        using AlgorithmResult mapFormat = await RunAsync(mapSource, new ImagingCorrectionParameters { EnableBadPixelCorrection = true }, [Input("bad-pixel-map", wrongMap)]);
        Assert.Contains(mapFormat.Failures, value => value.Code == "bad_pixel_map_format_mismatch");

        using AlgorithmImageBuffer roiSource = ByteBuffer(2, 2, [1, 2, 3, 4]);
        using AlgorithmResult roi = await RunAsync(roiSource, new ImagingCorrectionParameters(), roi: new RectangleAlgorithmRoi(0, 0, 1, 1));
        Assert.Contains(roi.Failures, value => value.Code == "roi_kind_unsupported");
    }

    [Fact]
    public async Task SuccessFailureCancellationAndResultDisposalReleaseTransferredOwnership()
    {
        AlgorithmImageBuffer successSource = Pattern(64, 48, AlgorithmImageFormat.Gray16);
        AlgorithmResult success = await RunTransferredAsync(successSource, new ImagingCorrectionParameters(), []);
        AlgorithmImageBuffer[] outputs = success.Artifacts.OfType<AlgorithmImageArtifact>().Select(value => value.Image).ToArray();
        Assert.True(successSource.IsDisposed);
        Assert.All(outputs, value => Assert.False(value.IsDisposed));
        success.Dispose();
        Assert.All(outputs, value => Assert.True(value.IsDisposed));

        AlgorithmImageBuffer failedSource = ByteBuffer(2, 2, [1, 2, 3, 4]);
        AlgorithmImageBuffer failedReference = ByteBuffer(1, 1, [1]);
        using AlgorithmResult failed = await RunTransferredAsync(failedSource, new ImagingCorrectionParameters { EnableDarkFrame = true },
            [new AlgorithmInput { Name = "dark-frame", Image = failedReference, Ownership = AlgorithmInputOwnership.Transferred, ColorSpace = "encoded-device-values" }]);
        Assert.True(failedSource.IsDisposed);
        Assert.True(failedReference.IsDisposed);

        AlgorithmImageBuffer cancelledSource = Pattern(1024, 512, AlgorithmImageFormat.Bgra32);
        AlgorithmImageBuffer cancelledDark = Pattern(1024, 512, AlgorithmImageFormat.Bgra32);
        using CancellationTokenSource cancellation = new();
        InlineProgress progress = new(value => { if (value.Stage == "imaging-correction.apply") cancellation.Cancel(); });
        using AlgorithmResult cancelled = await RunTransferredAsync(cancelledSource, new ImagingCorrectionParameters { EnableDarkFrame = true },
            [new AlgorithmInput { Name = "dark-frame", Image = cancelledDark, Ownership = AlgorithmInputOwnership.Transferred, ColorSpace = "encoded-device-values" }], progress, cancellation.Token);
        Assert.Equal(AlgorithmResultStatus.Cancelled, cancelled.Status);
        Assert.True(cancelledSource.IsDisposed);
        Assert.True(cancelledDark.IsDisposed);
    }

    [Fact]
    public void ReferenceImageLoadingRejectsActiveWritersAndRecoversAfterClose()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"colorvision-reference-lock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "reference.png");
        try
        {
            WpfTestHost.Invoke(() => SaveGray8Png(path, 2, 2, [1, 2, 3, 4]));
            using (FileStream writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                Assert.Throws<IOException>(() => WpfTestHost.Invoke(() =>
                {
                    AlgorithmInput unexpected = AlgorithmReferenceImageLoader.LoadTransferred("dark-frame", path);
                    unexpected.Image.Dispose();
                }));
            }
            AlgorithmInput recovered = WpfTestHost.Invoke(() => AlgorithmReferenceImageLoader.LoadTransferred("dark-frame", path));
            using (recovered.Image) Assert.Equal(new byte[] { 1, 2, 3, 4 }, recovered.Image.Data.ToArray());
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReferenceImageLoadingSharesReadersAndReturnsAnIndependentIdentifiedSnapshot(bool largeTiff)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"colorvision-reference-snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, largeTiff ? "reference.tiff" : "reference.png");
        byte[] pixels = [10, 20, 30, 40];
        try
        {
            WpfTestHost.Invoke(() =>
            {
                if (!largeTiff)
                {
                    SaveGray8Png(path, 2, 2, pixels);
                    return;
                }

                BitmapSource source = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray8, null, pixels, 2);
                var encoder = new TiffBitmapEncoder { Compression = TiffCompressOption.None };
                encoder.Frames.Add(BitmapFrame.Create(source));
                using FileStream stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                encoder.Save(stream);
                stream.SetLength(64L * 1024 * 1024 + 7);
                stream.Position = stream.Length - 1;
                stream.WriteByte(43);
            });
            AlgorithmInput input;
            string checksum;
            using (FileStream reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                checksum = "sha256:" + Convert.ToHexString(SHA256.HashData(reader)).ToLowerInvariant();
                input = WpfTestHost.Invoke(() => AlgorithmReferenceImageLoader.LoadTransferred("flat-field", path));
            }
            using (input.Image)
            {
                Assert.Equal("flat-field", input.Name);
                Assert.Equal(Path.GetFullPath(path), input.SourceUri);
                Assert.Equal(AlgorithmInputOwnership.Transferred, input.Ownership);
                Assert.Equal("encoded-device-values", input.ColorSpace);
                Assert.Equal(AlgorithmImageFormat.Gray8, input.Image.Format);
                Assert.Equal(2, input.Image.Width);
                Assert.Equal(2, input.Image.Height);
                Assert.InRange(input.Image.DpiX, 95.9, 96.1);
                Assert.InRange(input.Image.DpiY, 95.9, 96.1);
                Assert.Equal(checksum, input.Checksum);
                using (FileStream writer = File.Open(path, FileMode.Truncate, FileAccess.Write, FileShare.None))
                    writer.Write(new byte[] { 0, 1, 2 });
                Assert.Equal(pixels, input.Image.Data.ToArray());
                Assert.Equal(checksum, input.Checksum);
            }
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void ReferenceImageLoadingReleasesReadHandleAfterDecodeFailure()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"colorvision-reference-failure-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "broken.png");
        try
        {
            File.WriteAllBytes(path, [0, 1, 2]);
            Assert.NotNull(Record.Exception(() => WpfTestHost.Invoke(() =>
                AlgorithmReferenceImageLoader.LoadTransferred("dark-frame", path))));
            using FileStream writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
            writer.WriteByte(3);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void BatchCorrectionRereadsChangedReferenceWithTheSameLengthAndTimestamp()
    {
        string directory = Directory.CreateTempSubdirectory("ColorVision-CorrectionReference-").FullName;
        try
        {
            string sourcePath = Path.Combine(directory, "source.png");
            string referencePath = Path.Combine(directory, "dark.tiff");
            string replacement = Path.Combine(directory, "replacement.tiff");
            WpfTestHost.Invoke(() =>
            {
                SaveGray8Png(sourcePath, 2, 2, [100, 100, 100, 100]);
                SaveDark(referencePath, 10);
                SaveDark(replacement, 20);
            });
            var reference = new FileInfo(referencePath);
            Assert.Equal(reference.Length, new FileInfo(replacement).Length);
            DateTime stamp = reference.LastWriteTimeUtc;

            BatchImageAlgorithmDefinition algorithm = BatchImageAlgorithms.CreateAll()
                .Single(value => value.Descriptor?.Id == StandardAlgorithmIds.ImagingCorrection);
            var parameters = (ImagingCorrectionParameters)algorithm.Options;
            parameters.EnableDarkFrame = true;
            parameters.DarkFramePath = referencePath;
            BatchImageItem[] items = [new(sourcePath), new(sourcePath), new(sourcePath)];
            var processor = new BatchImageProcessor([new StandardBatchImageLoader()]);
            BatchImageRunResult result = processor.Process(new BatchImageProcessingRequest
            {
                Algorithm = algorithm,
                Items = items,
                Suffix = "_corrected",
            }, progress =>
            {
                if (progress.Item != items[2] || progress.Completed != 2) return;
                File.Copy(replacement, referencePath, overwrite: true);
                File.SetLastWriteTimeUtc(referencePath, stamp);
            });

            Assert.Equal(3, result.Succeeded);
            byte[] values = result.Files.Select(file =>
            {
                using Mat pixels = Cv2.ImRead(file.OutputPath, ImreadModes.Unchanged);
                return pixels.At<byte>(0, 0);
            }).ToArray();
            Assert.Equal(new byte[] { 90, 90, 80 }, values);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        static void SaveDark(string path, byte value)
        {
            BitmapSource source = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray8, null, new[] { value, value, value, value }, 2);
            var encoder = new TiffBitmapEncoder { Compression = TiffCompressOption.None };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using FileStream stream = File.Create(path);
            encoder.Save(stream);
        }
    }

    [Fact]
    public async Task BatchAndNamedFlowFramesUseTheSameParametersAndArtifacts()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"colorvision-imaging-correction-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string darkPath = Path.Combine(directory, "dark.png");
        try
        {
            WpfTestHost.Invoke(() => SaveGray8Png(darkPath, 4, 3, Enumerable.Repeat((byte)10, 12).ToArray()));
            BatchImageAlgorithmDefinition batch = BatchImageAlgorithms.CreateAll().Single(value => value.Descriptor?.Id == StandardAlgorithmIds.ImagingCorrection);
            ImagingCorrectionParameters parameters = Assert.IsType<ImagingCorrectionParameters>(batch.Options);
            parameters.EnableDarkFrame = true;
            parameters.DarkFramePath = darkPath;
            using Mat source = new(3, 4, MatType.CV_8UC1, Scalar.All(100));
            using Mat output = batch.Apply(source);
            Assert.Equal(90, output.At<byte>(0, 0));

            LocalFrameMetadata metadata = new() { Width = 4, Height = 3, SourceBpp = 8, Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw };
            using LocalFlowFrame sourceFrame = LocalFlowFrame.Allocate(metadata, 12, 0);
            using LocalFlowFrame darkFrame = LocalFlowFrame.Allocate(metadata, 12, 0);
            using LocalFlowFrameLease sourceLease = sourceFrame.Acquire();
            using LocalFlowFrameLease darkLease = darkFrame.Acquire();
            Marshal.Copy(Enumerable.Repeat((byte)100, 12).ToArray(), 0, sourceLease.RawPointer, 12);
            Marshal.Copy(Enumerable.Repeat((byte)10, 12).ToArray(), 0, darkLease.RawPointer, 12);
            using AlgorithmResult flow = await LocalFlowImageAlgorithmAdapter.ExecuteRawSetAsync(
                new Dictionary<string, LocalFlowFrameLease> { ["source"] = sourceLease, ["dark-frame"] = darkLease },
                AlgorithmInvocation.Create(StandardAlgorithmIds.ImagingCorrection, parameters));
            Assert.Equal(AlgorithmResultStatus.Succeeded, flow.Status);
            Assert.Equal(90, Image(flow, "corrected-image").Data.Span[0]);
            Assert.NotNull(flow.GetArtifact<AlgorithmStructuredDataArtifact>("imaging-correction"));
        }
        finally
        {
            if (File.Exists(darkPath)) File.Delete(darkPath);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData("source-replaced")]
    [InlineData("revision-changed")]
    [InlineData("newer-session")]
    [InlineData("unchanged")]
    public async Task ReferenceLoadingKeepsBoundSourceAndRejectsSupersededOperation(string change)
    {
        ImageView imageView = WpfTestHost.Invoke(() =>
        {
            EnsureResources();
            ImageView view = new();
            WriteableBitmap bitmap = new(4, 3, 96, 96, PixelFormats.Gray8, null);
            bitmap.WritePixels(new Int32Rect(0, 0, 4, 3), Enumerable.Repeat((byte)100, 12).ToArray(), 4, 0);
            view.SetImageSource(bitmap, enableEditorImageServices: false, configureDefaultLayerController: false);
            return view;
        });
        ImageAlgorithmPreviewSession? first = null;
        ImageAlgorithmPreviewSession? newer = null;
        TaskCompletionSource<bool> loadingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseLoading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using AlgorithmImageBuffer transferred = ByteBuffer(4, 3, Enumerable.Repeat((byte)10, 12).ToArray());
        try
        {
            ImageProcessingContext context = imageView.EditorContext.ProcessingContext;
            first = WpfTestHost.Invoke(() => ImageAlgorithmPreviewSession.Start(context));
            AlgorithmInvocation invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImagingCorrection, new ImagingCorrectionParameters { EnableDarkFrame = true });
            Task<AlgorithmResult> operation = WpfTestHost.Invoke(async () =>
            {
                loadingStarted.TrySetResult(true);
                await releaseLoading.Task;
                return await ImageAlgorithmApplier.ApplyAsync(first, invocation,
                    [new AlgorithmInput { Name = "dark-frame", Image = transferred, Ownership = AlgorithmInputOwnership.Transferred, ColorSpace = "encoded-device-values" }]);
            });
            await loadingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            (ImageSource source, ImageSource displayed, ImageSource? functionImage, long revision) = WpfTestHost.Invoke(() =>
            {
                switch (change)
                {
                    case "source-replaced":
                        WriteableBitmap replacement = new(4, 3, 96, 96, PixelFormats.Gray8, null);
                        replacement.WritePixels(new Int32Rect(0, 0, 4, 3), Enumerable.Repeat((byte)200, 12).ToArray(), 4, 0);
                        imageView.SetImageSource(replacement, enableEditorImageServices: false, configureDefaultLayerController: false);
                        break;
                    case "revision-changed":
                        context.NotifySourcePixelsChanged();
                        break;
                    case "newer-session":
                        newer = ImageAlgorithmPreviewSession.Start(context);
                        break;
                }
                return (context.ViewBitmapSource, context.ImageShow.Source, context.FunctionImage, context.ImageRevision);
            });
            releaseLoading.TrySetResult(true);
            using AlgorithmResult result = await operation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(transferred.IsDisposed);
            byte[] currentPixels = WpfTestHost.Invoke(() =>
            {
                byte[] pixels = new byte[12];
                ((BitmapSource)context.ViewBitmapSource).CopyPixels(pixels, 4, 0);
                return pixels;
            });
            long currentRevision = WpfTestHost.Invoke(() => context.ImageRevision);
            AlgorithmResultStatus expectedStatus = change == "unchanged" ? AlgorithmResultStatus.Succeeded : AlgorithmResultStatus.Superseded;
            Assert.True(result.Status == expectedStatus,
                $"Change={change}; expected {expectedStatus}, actual {result.Status}; revision {revision}->{currentRevision}; current pixel={currentPixels[0]}.");
            if (change == "unchanged")
            {
                Assert.All(currentPixels, value => Assert.Equal(90, value));
                Assert.Equal(revision + 1, currentRevision);
            }
            else
            {
                Assert.Equal(revision, currentRevision);
                Assert.All(currentPixels, value => Assert.Equal(change == "source-replaced" ? 200 : 100, value));
                WpfTestHost.Invoke(() =>
                {
                    Assert.Same(source, context.ViewBitmapSource);
                    Assert.Same(displayed, context.ImageShow.Source);
                    Assert.Same(functionImage, context.FunctionImage);
                });
            }
        }
        finally
        {
            releaseLoading.TrySetResult(true);
            WpfTestHost.Invoke(() => { first?.Dispose(); newer?.Dispose(); imageView.Dispose(); });
        }
    }

    [Fact]
    public async Task StructuredArtifactsExportWithoutOverwriting()
    {
        using AlgorithmImageBuffer source = ByteBuffer(3, 2, [10, 20, 30, 40, 50, 60]);
        using AlgorithmResult result = await RunAsync(source, new ImagingCorrectionParameters
        {
            CalibrationSource = "export-fixture",
            CalibrationVersion = "v2",
            CalibrationChecksum = "sha256:export",
        });
        string path = Path.Combine(Path.GetTempPath(), $"colorvision-imaging-correction-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Equal(path, AlgorithmResultExporter.ExportJson(result, path));
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(StandardAlgorithmIds.ImagingCorrection.ToString(), document.RootElement.GetProperty("algorithmId").GetString());
            Assert.Contains("export-fixture", File.ReadAllText(path), StringComparison.Ordinal);
            Assert.Throws<IOException>(() => AlgorithmResultExporter.ExportJson(result, path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static async Task<AlgorithmResult> RunAsync(
        AlgorithmImageBuffer source,
        ImagingCorrectionParameters parameters,
        IReadOnlyList<AlgorithmInput>? references = null,
        string? presetId = null,
        AlgorithmRoi? roi = null)
    {
        AlgorithmInvocation basic = AlgorithmInvocation.Create(StandardAlgorithmIds.ImagingCorrection, parameters, roi);
        AlgorithmInvocation invocation = new()
        {
            InvocationId = basic.InvocationId,
            AlgorithmId = basic.AlgorithmId,
            ParameterSchemaVersion = basic.ParameterSchemaVersion,
            Parameters = basic.Parameters,
            Roi = roi,
            PresetId = presetId,
        };
        List<AlgorithmInput> inputs =
        [
            new AlgorithmInput { Name = "source", Image = source, Ownership = AlgorithmInputOwnership.Borrowed, ColorSpace = "encoded-device-values" },
        ];
        if (references != null) inputs.AddRange(references);
        return await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = invocation,
            Inputs = inputs,
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
                | (inputs.Count > 1 ? AlgorithmHostCapabilities.MultiInput : AlgorithmHostCapabilities.None),
        });
    }

    private static async Task<AlgorithmResult> RunTransferredAsync(
        AlgorithmImageBuffer source,
        ImagingCorrectionParameters parameters,
        IReadOnlyList<AlgorithmInput> references,
        IProgress<AlgorithmProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        List<AlgorithmInput> inputs =
        [
            new AlgorithmInput { Name = "source", Image = source, Ownership = AlgorithmInputOwnership.Transferred, ColorSpace = "encoded-device-values" },
        ];
        inputs.AddRange(references);
        return await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImagingCorrection, parameters),
            Inputs = inputs,
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
                | (inputs.Count > 1 ? AlgorithmHostCapabilities.MultiInput : AlgorithmHostCapabilities.None),
            Progress = progress,
        }, cancellationToken);
    }

    private static AlgorithmInput Input(string name, AlgorithmImageBuffer image, string? uri = null, string? checksum = null)
        => new() { Name = name, Image = image, Ownership = AlgorithmInputOwnership.Borrowed, SourceUri = uri, Checksum = checksum, ColorSpace = "encoded-device-values" };

    private static AlgorithmImageBuffer ByteBuffer(int width, int height, byte[] values)
        => new(width, height, width, AlgorithmImageFormat.Gray8, values);

    private static AlgorithmImageBuffer FloatBuffer(
        int width,
        int height,
        float[] values,
        AlgorithmImageFormat format = AlgorithmImageFormat.Gray32Float)
    {
        Assert.True(format.IsFloatingPoint());
        Assert.Equal(width * height * format.Channels(), values.Length);
        byte[] bytes = new byte[values.Length * 4];
        for (int index = 0; index < values.Length; index++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(index * 4, 4), values[index]);
        return new AlgorithmImageBuffer(width, height, width * format.BytesPerPixel(), format, bytes);
    }

    private static AlgorithmImageBuffer UShortBuffer(int width, int height, ushort[] values)
    {
        byte[] bytes = new byte[values.Length * 2];
        for (int index = 0; index < values.Length; index++) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index * 2, 2), values[index]);
        return new AlgorithmImageBuffer(width, height, width * 2, AlgorithmImageFormat.Gray16, bytes);
    }

    private static float[] ReadFloats(AlgorithmImageBuffer image)
    {
        float[] values = new float[image.Data.Length / 4];
        for (int index = 0; index < values.Length; index++) values[index] = BinaryPrimitives.ReadSingleLittleEndian(image.Data.Span.Slice(index * 4, 4));
        return values;
    }

    private static ushort[] ReadUShorts(AlgorithmImageBuffer image)
    {
        ushort[] values = new ushort[image.Data.Length / 2];
        for (int index = 0; index < values.Length; index++) values[index] = BinaryPrimitives.ReadUInt16LittleEndian(image.Data.Span.Slice(index * 2, 2));
        return values;
    }

    private static AlgorithmImageBuffer Pattern(int width, int height, AlgorithmImageFormat format, double dpiX = 96, double dpiY = 96)
    {
        int stride = width * format.BytesPerPixel();
        byte[] data = new byte[stride * height];
        int samples = width * height * format.Channels();
        for (int index = 0; index < samples; index++)
        {
            int offset = index * format.BitsPerChannel() / 8;
            if (format.BitsPerChannel() == 8) data[offset] = (byte)(index * 17 % 251);
            else if (format.BitsPerChannel() == 16) BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset, 2), (ushort)(index * 1009 % 65521));
            else BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(offset, 4), index / 37f);
        }
        return new AlgorithmImageBuffer(width, height, stride, format, data, dpiX, dpiY);
    }

    private static AlgorithmImageBuffer Image(AlgorithmResult result, string name) => result.GetArtifact<AlgorithmImageArtifact>(name)!.Image;

    private static double Measurement(AlgorithmResult result, string name)
        => result.GetArtifact<AlgorithmMeasurementArtifact>("imaging-correction-summary")!.Measurements.Single(value => value.Name == name).Value;

    private static void SaveGray8Png(string path, int width, int height, byte[] pixels)
    {
        BitmapSource source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using FileStream stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }

    private static void EnsureResources()
    {
        Application application = Application.Current ?? new Application();
        application.Resources["TextBox.Small"] = new Style(typeof(TextBox));
        application.Resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        application.Resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
        application.Resources["ToolBarImage"] = new Style(typeof(System.Windows.Controls.Image));
        application.Resources["BaseStyle"] = new Style(typeof(Control));
        application.Resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
        application.Resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
    }

    private sealed class InlineProgress(Action<AlgorithmProgress> report) : IProgress<AlgorithmProgress>
    {
        public void Report(AlgorithmProgress value) => report(value);
    }
}
