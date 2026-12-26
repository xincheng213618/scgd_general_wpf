using ColorVision.Algorithms;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageComparison;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class ImageComparisonV1Tests
{

    [Fact]
    public async Task Gray8GoldenPreservesExactAbsoluteSignedMetricsAndInputs()
    {
        using AlgorithmImageBuffer reference = Gray8([0, 10, 20, 30], 4, 1);
        using AlgorithmImageBuffer candidate = Gray8([0, 8, 25, 10], 4, 1);
        byte[] leftBefore = reference.Data.ToArray();
        byte[] rightBefore = candidate.Data.ToArray();
        using AlgorithmResult result = await RunAsync(reference, candidate);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Equal(new byte[] { 0, 2, 5, 20 }, Image(result, "absolute-difference").Data.ToArray());
        Assert.Equal(new float[] { 0, 2, -5, 20 }, Floats(Image(result, "signed-difference")));
        Assert.Equal(107.25, Measurement(result, "comparison.mse"), 12);
        Assert.Equal(Math.Sqrt(107.25), Measurement(result, "comparison.rmse"), 12);
        Assert.Equal(20 * Math.Log10(255 / Math.Sqrt(107.25)), Measurement(result, "comparison.psnr_db"), 12);
        Assert.Equal(20, Measurement(result, "comparison.max_abs_difference"));
        Assert.Equal(leftBefore, reference.Data.ToArray());
        Assert.Equal(rightBefore, candidate.Data.ToArray());
        Assert.All(new[] { "absolute-difference-visualization", "signed-difference-visualization", "difference-heatmap" },
            name => Assert.Equal(AlgorithmImageFormat.Bgr24, Image(result, name).Format));
    }

    [Fact]
    public async Task SixteenBitAndColorComparisonsPreserveDepthChannelsAndAlphaPolicy()
    {
        ushort[] leftValues = [1000, 2000, 3000, 4000, 5000, 6000, 7000, 8000];
        ushort[] rightValues = [900, 2200, 3000, 1000, 4500, 6000, 7500, 9000];
        using AlgorithmImageBuffer reference = UShort(leftValues, 2, 1, AlgorithmImageFormat.Bgra64);
        using AlgorithmImageBuffer candidate = UShort(rightValues, 2, 1, AlgorithmImageFormat.Bgra64);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters { IncludeAlphaInMetrics = false });

        Assert.Equal(AlgorithmImageFormat.Bgra64, Image(result, "absolute-difference").Format);
        Assert.Equal(new ushort[] { 100, 200, 0, 3000, 500, 0, 500, 1000 }, UShorts(Image(result, "absolute-difference")));
        Assert.Equal(AlgorithmImageFormat.Bgra128Float, Image(result, "signed-difference").Format);
        Assert.Equal(new float[] { 100, -200, 0, 3000, 500, 0, -500, -1000 }, Floats(Image(result, "signed-difference")));
        Assert.Equal(6, Measurement(result, "comparison.finite_sample_count"));
        AlgorithmTableArtifact table = result.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!;
        Assert.Equal(new[] { "B", "G", "R" }, table.Rows.Select(row => row["Channel"].GetString()));
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Gray16)]
    [InlineData(AlgorithmImageFormat.Bgr48)]
    public async Task SixteenBitMetricsRoundExactSquaredSumsAboveDoubleIntegerPrecision(AlgorithmImageFormat format)
    {
        const int side = 1537;
        int channels = format.Channels(), pixelBytes = format.BytesPerPixel();
        int stride = side * pixelBytes + 3;
        byte[] left = new byte[side * stride];
        byte[] right = new byte[left.Length];
        Array.Fill(left, byte.MaxValue);
        int lastPixel = (side - 1) * (stride + pixelBytes);
        for (int channel = 0; channel < channels; channel++)
        {
            left[channel * sizeof(ushort)] -= (byte)(channel + 1);
            int tail = lastPixel + channel * sizeof(ushort);
            BinaryPrimitives.WriteUInt16LittleEndian(left.AsSpan(tail), (ushort)(channel + 4));
            BinaryPrimitives.WriteUInt16LittleEndian(right.AsSpan(tail), ushort.MaxValue);
        }
        using AlgorithmImageBuffer reference = new(side, side, stride, format, left);
        using AlgorithmImageBuffer candidate = new(side, side, stride, format, right);
        using AlgorithmResult result = await RunAsync(reference, candidate,
            new ImageComparisonParameters { EnableSsim = false, EnableAlignmentPrecheck = false },
            outputs: ImageComparisonArtifactOutputs.None);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("image-comparison-channels")!.Rows;
        const ulong pixels = side * side;
        const ulong maximum = ushort.MaxValue;
        ulong total = 0;
        for (int channel = 0; channel < channels; channel++)
        {
            ulong first = maximum - (ulong)(channel + 1);
            ulong last = maximum - (ulong)(channel + 4);
            ulong exact = (pixels - 2) * maximum * maximum + first * first + last * last;
            Assert.Equal((double)exact / pixels, rows[channel]["MSE"].GetDouble());
            total += exact;
        }
        ulong count = pixels * (ulong)channels;
        Assert.Equal((double)total / count, Measurement(result, "comparison.mse"));
        Assert.Equal(ushort.MaxValue, Measurement(result, "comparison.max_abs_difference"));
        Assert.Equal((double)count, Measurement(result, "comparison.finite_sample_count"));
    }

    [Fact]
    public async Task FloatComparisonPreservesNaNAndUsesExplicitPeak()
    {
        using AlgorithmImageBuffer reference = Floats([0f, 0.5f, float.NaN, 1f], 4, 1, AlgorithmImageFormat.Gray32Float);
        using AlgorithmImageBuffer candidate = Floats([0.25f, 0.25f, 0f, 0.5f], 4, 1, AlgorithmImageFormat.Gray32Float);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters { FloatPeakValue = 2 });

        float[] signed = Floats(Image(result, "signed-difference"));
        Assert.Equal(new float[] { -0.25f, 0.25f }, signed[..2]);
        Assert.True(float.IsNaN(signed[2]));
        Assert.Equal(0.5f, signed[3]);
        Assert.Equal(0.125, Measurement(result, "comparison.mse"), 12);
        Assert.Equal(3, Measurement(result, "comparison.finite_sample_count"));
        Assert.Equal(1, Measurement(result, "comparison.invalid_sample_count"));
        Assert.Contains(result.Diagnostics.Messages, message => message.Code == "nonfinite_samples_excluded");
    }

    [Fact]
    public async Task FloatDifferenceOverflowKeepsIeeeArtifactWhileMetricsRemainDoublePrecision()
    {
        using AlgorithmImageBuffer reference = Floats([float.MaxValue, 1f], 2, 1, AlgorithmImageFormat.Gray32Float);
        using AlgorithmImageBuffer candidate = Floats([-float.MaxValue, 0f], 2, 1, AlgorithmImageFormat.Gray32Float);
        using AlgorithmResult result = await RunAsync(reference, candidate);

        float[] signed = Floats(Image(result, "signed-difference"));
        Assert.True(float.IsPositiveInfinity(signed[0]));
        Assert.Equal(1f, signed[1]);
        double difference = (double)float.MaxValue - -(double)float.MaxValue;
        double expectedMse = (difference * difference + 1) / 2;
        Assert.Equal(2, Measurement(result, "comparison.finite_sample_count"));
        Assert.Equal(0, Measurement(result, "comparison.invalid_sample_count"));
        Assert.InRange(Measurement(result, "comparison.mse"), expectedMse * (1 - 1e-12), expectedMse * (1 + 1e-12));
        Assert.Contains(result.Diagnostics.Messages, message => message.Code == "float_difference_artifact_overflow");
        Assert.Equal("float32-input; float64-difference-and-accumulation",
            result.GetArtifact<AlgorithmImageArtifact>("signed-difference")!.Metadata!["metricPrecision"]);
    }

    [Fact]
    public async Task FiniteFloatExtremesRemainValidWhenDifferenceExceedsFloatRange()
    {
        using AlgorithmImageBuffer reference = Floats([float.MaxValue], 1, 1, AlgorithmImageFormat.Gray32Float);
        using AlgorithmImageBuffer candidate = Floats([-float.MaxValue], 1, 1, AlgorithmImageFormat.Gray32Float);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            FloatPeakValue = 1,
            EnableSsim = false,
            EnableAlignmentPrecheck = false,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        double difference = (double)float.MaxValue - -(double)float.MaxValue;
        double expectedMse = difference * difference;
        Assert.InRange(Measurement(result, "comparison.mse"), expectedMse * (1 - 1e-12), expectedMse * (1 + 1e-12));
        Assert.Equal(difference, Measurement(result, "comparison.rmse"), 12);
        Assert.Equal(20 * Math.Log10(1 / difference), Measurement(result, "comparison.psnr_db"), 12);
        Assert.Equal(1, Measurement(result, "comparison.finite_sample_count"));
        Assert.Equal(0, Measurement(result, "comparison.invalid_sample_count"));
        Assert.Equal("saturate-to-display-range",
            result.GetArtifact<AlgorithmImageArtifact>("absolute-difference-visualization")!.Metadata!["finiteOutOfRange"]);
    }

    [Fact]
    public async Task AdjacentFloatExtremesAndNonFiniteInputsKeepFiniteMetricPairsDistinct()
    {
        float nearMaximum = float.BitDecrement(float.MaxValue);
        using AlgorithmImageBuffer reference = Floats(
            [float.MaxValue, nearMaximum, float.NaN, float.PositiveInfinity, float.NegativeInfinity],
            5, 1, AlgorithmImageFormat.Gray32Float);
        using AlgorithmImageBuffer candidate = Floats(
            [-float.MaxValue, -nearMaximum, 0, float.PositiveInfinity, 0],
            5, 1, AlgorithmImageFormat.Gray32Float);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            FloatPeakValue = 2,
            EnableSsim = false,
            EnableAlignmentPrecheck = false,
        });

        double first = (double)float.MaxValue - -(double)float.MaxValue;
        double second = (double)nearMaximum - -(double)nearMaximum;
        double expectedMse = (first * first + second * second) / 2;
        Assert.InRange(Measurement(result, "comparison.mse"), expectedMse * (1 - 1e-12), expectedMse * (1 + 1e-12));
        Assert.Equal(2, Measurement(result, "comparison.finite_sample_count"));
        Assert.Equal(3, Measurement(result, "comparison.invalid_sample_count"));
        Assert.Equal(20 * Math.Log10(2 / Math.Sqrt(expectedMse)), Measurement(result, "comparison.psnr_db"), 12);
        Assert.Equal(new[] { true, true, false, false, false },
            Floats(Image(result, "signed-difference")).Select(float.IsPositiveInfinity).ToArray());
    }

    [Fact]
    public async Task ByteVisualizationsPreserveSignedRoundingAndHeatmapClamping()
    {
        using AlgorithmImageBuffer reference = Gray8([0, 0, 40, 50, 255], 5, 1);
        using AlgorithmImageBuffer candidate = Gray8([255, 50, 40, 0, 0], 5, 1);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            HeatmapMaximum = 100,
            EnableSsim = false,
            EnableAlignmentPrecheck = false,
        }, outputs: ImageComparisonArtifactOutputs.InteractiveVisualizations);

        Assert.Equal(new byte[] { 255, 255, 255, 128, 128, 128, 0, 0, 0, 128, 128, 128, 255, 255, 255 },
            Image(result, "absolute-difference-visualization").Data.ToArray());
        Assert.Equal(new byte[] { 0, 0, 0, 64, 64, 64, 128, 128, 128, 191, 191, 191, 255, 255, 255 },
            Image(result, "signed-difference-visualization").Data.ToArray());
        Assert.Equal(new byte[] { 0, 0, 128, 128, 255, 128, 128, 0, 0, 128, 255, 128, 0, 0, 128 },
            Image(result, "difference-heatmap").Data.ToArray());
    }

    [Fact]
    public async Task LargePaddedBgra64VisualizationsPreserveRoundingClampingAndAlphaExclusion()
    {
        const int width = 1025;
        const int height = 1025;
        const int stride = width * 8 + 3;
        const int lastPixel = (height - 1) * stride + (width - 1) * 8;
        byte[] left = new byte[stride * height];
        byte[] right = new byte[stride * height];
        ushort[] firstLeft = [100, 0, 0, ushort.MaxValue];
        ushort[] firstRight = [0, 100, 0, 0];
        ushort[] lastLeft = [ushort.MaxValue, 0, 0, 0];
        ushort[] lastRight = [0, ushort.MaxValue, 0, 0];
        MemoryMarshal.AsBytes(firstLeft.AsSpan()).CopyTo(left);
        MemoryMarshal.AsBytes(firstRight.AsSpan()).CopyTo(right);
        MemoryMarshal.AsBytes(lastLeft.AsSpan()).CopyTo(left.AsSpan(lastPixel));
        MemoryMarshal.AsBytes(lastRight.AsSpan()).CopyTo(right.AsSpan(lastPixel));
        using AlgorithmImageBuffer reference = new(width, height, stride, AlgorithmImageFormat.Bgra64, left);
        using AlgorithmImageBuffer candidate = new(width, height, stride, AlgorithmImageFormat.Bgra64, right);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            HeatmapMaximum = 200.125,
            IncludeAlphaInMetrics = false,
            EnableSsim = false,
            EnableAlignmentPrecheck = false,
        }, outputs: ImageComparisonArtifactOutputs.InteractiveVisualizations);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        AssertVisualization("absolute-difference-visualization", [127, 127, 0], [255, 255, 0]);
        AssertVisualization("signed-difference-visualization", [191, 64, 128], [255, 0, 128]);
        AssertVisualization("difference-heatmap", [128, 255, 127], [0, 0, 128]);

        void AssertVisualization(string name, byte[] first, byte[] last)
        {
            AlgorithmImageBuffer image = Image(result, name);
            Assert.Equal(first, image.Data.Span[..3].ToArray());
            Assert.Equal(last, image.Data.Span[^3..].ToArray());
        }
    }

    [Fact]
    public async Task ExcludedNonFiniteAlphaDoesNotContaminateMetricHeatmap()
    {
        using AlgorithmImageBuffer reference = Floats([10, 20, 30, 1], 1, 1, AlgorithmImageFormat.Bgra128Float);
        using AlgorithmImageBuffer candidate = Floats([10, 20, 30, float.NaN], 1, 1, AlgorithmImageFormat.Bgra128Float);
        using AlgorithmResult result = await RunAsync(reference, candidate, new ImageComparisonParameters
        {
            IncludeAlphaInMetrics = false,
            EnableSsim = false,
            EnableAlignmentPrecheck = false,
        });

        Assert.Equal(0, Measurement(result, "comparison.mse"));
        Assert.Equal(new byte[] { 128, 0, 0 }, Image(result, "difference-heatmap").Data.ToArray());
        Assert.Equal(new byte[] { 255, 0, 255 }, Image(result, "absolute-difference-visualization").Data.ToArray());
    }

    [Theory]
    [InlineData("dimension", "dimension_mismatch")]
    [InlineData("format", "format_mismatch")]
    [InlineData("color", "color_space_mismatch")]
    [InlineData("unknown-color", "color_space_unspecified")]
    public async Task IncompatibleInputsReturnStructuredFailures(string mismatch, string code)
    {
        using AlgorithmImageBuffer reference = Gray8([1, 2], 2, 1);
        using AlgorithmImageBuffer candidate = mismatch switch
        {
            "dimension" => Gray8([1], 1, 1),
            "format" => UShort([1, 2], 2, 1, AlgorithmImageFormat.Gray16),
            _ => Gray8([1, 2], 2, 1),
        };
        string? leftSpace = mismatch == "unknown-color" ? null : "encoded-device-values";
        string? rightSpace = mismatch == "color" ? "linear-rgb" : leftSpace;
        using AlgorithmResult result = await RunAsync(reference, candidate, leftSpace: leftSpace, rightSpace: rightSpace);
        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
        Assert.Contains(result.Failures, failure => failure.Code == code);
    }

    [Fact]
    public async Task PerfectMatchHasInfinitePsnrAndExportsJsonWithoutLosingMeaning()
    {
        using AlgorithmImageBuffer reference = Gray8([1, 2, 3], 3, 1);
        using AlgorithmImageBuffer candidate = Gray8([1, 2, 3], 3, 1);
        using AlgorithmResult result = await RunAsync(reference, candidate);
        Assert.True(double.IsPositiveInfinity(Measurement(result, "comparison.psnr_db")));

        string directory = Path.Combine(Path.GetTempPath(), $"ColorVision-ImageComparison-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string path = AlgorithmResultExporter.ExportJson(result, Path.Combine(directory, "comparison.json"));
            string json = File.ReadAllText(path);
            Assert.Contains("Infinity", json, StringComparison.Ordinal);
            Assert.Throws<IOException>(() => AlgorithmResultExporter.ExportJson(result, path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DpiMismatchIsDiagnosticButPixelArraysRemainComparable()
    {
        using AlgorithmImageBuffer reference = new(2, 1, 2, AlgorithmImageFormat.Gray8, [1, 2], 96, 96);
        using AlgorithmImageBuffer candidate = new(2, 1, 2, AlgorithmImageFormat.Gray8, [1, 2], 192, 192);
        using AlgorithmResult result = await RunAsync(reference, candidate);
        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        Assert.Contains(result.Diagnostics.Messages, message => message.Code == "dpi_mismatch" && message.Severity == "warning");
    }

    [Fact]
    public async Task StableInputNamesDefineSignedDirectionIndependentOfCollectionOrder()
    {
        using AlgorithmImageBuffer reference = Gray8([10], 1, 1);
        using AlgorithmImageBuffer candidate = Gray8([3], 1, 1);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageComparison, new ImageComparisonParameters()),
            Inputs = [Input("candidate", candidate, AlgorithmInputOwnership.Borrowed), Input("reference", reference, AlgorithmInputOwnership.Borrowed)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });
        Assert.Equal(7, Assert.Single(Floats(Image(result, "signed-difference"))));

        using AlgorithmImageBuffer first = Gray8([1], 1, 1);
        using AlgorithmImageBuffer second = Gray8([1], 1, 1);
        using AlgorithmResult invalid = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageComparison, new ImageComparisonParameters()),
            Inputs = [Input("source", first, AlgorithmInputOwnership.Borrowed), Input("candidate", second, AlgorithmInputOwnership.Borrowed)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });
        Assert.Contains(invalid.Failures, failure => failure.Code == "invalid_input_names");
    }

    [Fact]
    public async Task CancellationReleasesBothTransferredInputsAndProducesNoResultImages()
    {
        const int size = 1024;
        AlgorithmImageBuffer reference = Gray8(new byte[size * size], size, size);
        AlgorithmImageBuffer candidate = Gray8(new byte[size * size], size, size);
        using CancellationTokenSource cancellation = new();
        InlineProgress progress = new(value =>
        {
            if (value.Stage == "comparison.scan") cancellation.Cancel();
        });
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageComparison, new ImageComparisonParameters()),
            Inputs = [Input("reference", reference, AlgorithmInputOwnership.Transferred), Input("candidate", candidate, AlgorithmInputOwnership.Transferred)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
            Progress = progress,
        }, cancellation.Token);
        Assert.Equal(AlgorithmResultStatus.Cancelled, result.Status);
        Assert.Empty(result.Artifacts.OfType<AlgorithmImageArtifact>());
        Assert.True(reference.IsDisposed);
        Assert.True(candidate.IsDisposed);
    }

    [Fact]
    public async Task RequestedOutputPlanMaterializesOnlyTheSelectedArtifact()
    {
        using AlgorithmImageBuffer reference = Gray8([1, 2, 3, 4], 2, 2);
        using AlgorithmImageBuffer candidate = Gray8([4, 3, 2, 1], 2, 2);
        ImageComparisonParameters parameters = new()
        {
            EnableSsim = false,
            EnableAlignmentPrecheck = false,
        };
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = new AlgorithmInvocation
            {
                AlgorithmId = StandardAlgorithmIds.ImageComparison,
                ParameterSchemaVersion = parameters.SchemaVersion,
                Parameters = AlgorithmJson.ToElement(parameters),
                Metadata = new Dictionary<string, string>
                {
                    ["colorvision.image-comparison.requested-artifacts"] = "difference-heatmap",
                },
            },
            Inputs =
            [
                Input("reference", reference, AlgorithmInputOwnership.Borrowed),
                Input("candidate", candidate, AlgorithmInputOwnership.Borrowed),
            ],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });

        AlgorithmImageArtifact artifact = Assert.Single(result.Artifacts.OfType<AlgorithmImageArtifact>());
        Assert.Equal("difference-heatmap", artifact.Name);
    }

    [Theory]
    [InlineData(3840, 2160, AlgorithmImageFormat.Bgra32, null)]
    [InlineData(7680, 4320, AlgorithmImageFormat.Gray8, ImageComparisonArtifactOutputs.InteractiveVisualizations)]
    public async Task LargeComparisonsReturnAllRequestedFullResolutionImages(
        int width, int height, AlgorithmImageFormat format, ImageComparisonArtifactOutputs? outputs)
    {
        int pixelBytes = format.BytesPerPixel();
        int stride = checked(width * pixelBytes);
        byte[] pixels = new byte[checked(stride * height)];
        pixels[^pixelBytes] = 255;
        using AlgorithmImageBuffer reference = new(width, height, stride, format, pixels);
        using AlgorithmImageBuffer candidate = new(width, height, stride, format, new byte[pixels.Length]);

        using AlgorithmResult result = await RunAsync(reference, candidate, outputs: outputs);

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        AlgorithmImageArtifact[] images = result.Artifacts.OfType<AlgorithmImageArtifact>().ToArray();
        Assert.Equal(outputs.HasValue ? 3 : 5, images.Length);
        Assert.All(images, artifact =>
        {
            Assert.Equal(width, artifact.Image.Width);
            Assert.Equal(height, artifact.Image.Height);
        });
        Assert.Equal(255, Measurement(result, "comparison.max_abs_difference"));
        Assert.Equal(255, Image(result, "absolute-difference-visualization").Data.Span[^3]);
        var summary = result.GetArtifact<AlgorithmStructuredDataArtifact>("image-comparison")!.Data;
        long bytesPerPixel = 3 * AlgorithmImageFormat.Bgr24.BytesPerPixel();
        if (outputs == null) bytesPerPixel += pixelBytes + AlgorithmImageFormat.Bgra128Float.BytesPerPixel();
        Assert.Equal(bytesPerPixel * width * height, summary.GetProperty("retainedOutputBytes").GetInt64());
    }

    [Fact]
    public void PreCancelledComparisonDoesNotEnterPreparationOrAllocateOutputImages()
    {
        const int width = 3840;
        const int height = 2160;
        int stride = width;
        using AlgorithmImageBuffer reference = new(width, height, stride, AlgorithmImageFormat.Gray8, new byte[checked(stride * height)]);
        using AlgorithmImageBuffer candidate = new(width, height, stride, AlgorithmImageFormat.Gray8, new byte[checked(stride * height)]);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        List<AlgorithmProgress> progressValues = [];
        InlineProgress progress = new(progressValues.Add);
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

        using AlgorithmResult result = ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageComparison, new ImageComparisonParameters()),
            Inputs = [Input("reference", reference, AlgorithmInputOwnership.Borrowed), Input("candidate", candidate, AlgorithmInputOwnership.Borrowed)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
            Progress = progress,
        }, cancellation.Token).AsTask().GetAwaiter().GetResult();
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

        Assert.Equal(AlgorithmResultStatus.Cancelled, result.Status);
        Assert.Empty(result.Artifacts.OfType<AlgorithmImageArtifact>());
        Assert.DoesNotContain(progressValues, value => value.Stage == "comparison.prepare");
        Assert.True(allocated < 2L * 1024 * 1024,
            $"A pre-cancelled comparison allocated {allocated:N0} bytes after its inputs were constructed.");
    }

    [Fact]
    public async Task InvalidRequestedOutputPlanIsAValidationFailureWithoutImages()
    {
        using AlgorithmImageBuffer reference = Gray8([1], 1, 1);
        using AlgorithmImageBuffer candidate = Gray8([2], 1, 1);
        ImageComparisonParameters parameters = new() { EnableSsim = false, EnableAlignmentPrecheck = false };
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = new AlgorithmInvocation
            {
                AlgorithmId = StandardAlgorithmIds.ImageComparison,
                ParameterSchemaVersion = parameters.SchemaVersion,
                Parameters = AlgorithmJson.ToElement(parameters),
                Metadata = new Dictionary<string, string>
                {
                    [ImageComparisonOutputPlan.MetadataKey] = "not-a-comparison-artifact",
                },
            },
            Inputs = [Input("reference", reference, AlgorithmInputOwnership.Borrowed), Input("candidate", candidate, AlgorithmInputOwnership.Borrowed)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });

        Assert.Equal(AlgorithmResultStatus.Failed, result.Status);
        Assert.Contains(result.Failures, failure => failure.Code == "comparison_output_plan_invalid");
        Assert.Empty(result.Artifacts.OfType<AlgorithmImageArtifact>());
    }

    [Fact]
    public async Task StructuredValidationFailureAlsoReleasesBothTransferredInputs()
    {
        AlgorithmImageBuffer reference = Gray8([1, 2], 2, 1);
        AlgorithmImageBuffer candidate = Gray8([1], 1, 1);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageComparison, new ImageComparisonParameters()),
            Inputs = [Input("reference", reference, AlgorithmInputOwnership.Transferred), Input("candidate", candidate, AlgorithmInputOwnership.Transferred)],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });
        Assert.Contains(result.Failures, failure => failure.Code == "dimension_mismatch");
        Assert.True(reference.IsDisposed);
        Assert.True(candidate.IsDisposed);
    }

    [Fact]
    public async Task ResultOwnsEveryGeneratedImageAndDisposesThemTogether()
    {
        using AlgorithmImageBuffer reference = Gray8([1, 2], 2, 1);
        using AlgorithmImageBuffer candidate = Gray8([0, 4], 2, 1);
        AlgorithmResult result = await RunAsync(reference, candidate);
        AlgorithmImageBuffer[] images = result.Artifacts.OfType<AlgorithmImageArtifact>().Select(artifact => artifact.Image).ToArray();
        Assert.Equal(5, images.Length);
        result.Dispose();
        Assert.All(images, image => Assert.True(image.IsDisposed));
    }

    private static async Task<AlgorithmResult> RunAsync(
        AlgorithmImageBuffer reference,
        AlgorithmImageBuffer candidate,
        ImageComparisonParameters? parameters = null,
        string? leftSpace = "encoded-device-values",
        string? rightSpace = "encoded-device-values",
        ImageComparisonArtifactOutputs? outputs = null)
        => await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = CreateInvocation(parameters ?? new ImageComparisonParameters(), outputs),
            Inputs =
            [
                Input("reference", reference, AlgorithmInputOwnership.Borrowed, leftSpace),
                Input("candidate", candidate, AlgorithmInputOwnership.Borrowed, rightSpace),
            ],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });

    private static AlgorithmInvocation CreateInvocation(
        ImageComparisonParameters parameters,
        ImageComparisonArtifactOutputs? outputs)
        => new()
        {
            AlgorithmId = StandardAlgorithmIds.ImageComparison,
            ParameterSchemaVersion = parameters.SchemaVersion,
            Parameters = AlgorithmJson.ToElement(parameters),
            Metadata = outputs.HasValue
                ? ImageComparisonOutputPlan.CreateMetadata(outputs.Value)
                : new Dictionary<string, string>(),
        };

    private static AlgorithmInput Input(string name, AlgorithmImageBuffer image, AlgorithmInputOwnership ownership, string? colorSpace = "encoded-device-values")
        => new() { Name = name, Image = image, Ownership = ownership, ColorSpace = colorSpace };

    private static AlgorithmImageBuffer Image(AlgorithmResult result, string name)
        => result.GetArtifact<AlgorithmImageArtifact>(name)!.Image;

    private static double Measurement(AlgorithmResult result, string name)
        => result.GetArtifact<AlgorithmMeasurementArtifact>("image-comparison")!.Measurements.Single(value => value.Name == name).Value;

    private static AlgorithmImageBuffer Gray8(byte[] values, int width, int height)
        => new(width, height, width, AlgorithmImageFormat.Gray8, values.ToArray());

    private static AlgorithmImageBuffer UShort(ushort[] values, int width, int height, AlgorithmImageFormat format)
        => new(width, height, checked(width * format.BytesPerPixel()), format, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static AlgorithmImageBuffer Floats(float[] values, int width, int height, AlgorithmImageFormat format)
        => new(width, height, checked(width * format.BytesPerPixel()), format, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static float[] Floats(AlgorithmImageBuffer image)
        => MemoryMarshal.Cast<byte, float>(image.Data.Span).ToArray();

    private static ushort[] UShorts(AlgorithmImageBuffer image)
        => MemoryMarshal.Cast<byte, ushort>(image.Data.Span).ToArray();

    private sealed class InlineProgress(Action<AlgorithmProgress> report) : IProgress<AlgorithmProgress>
    {
        public void Report(AlgorithmProgress value) => report(value);
    }
}
