using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using OpenCvSharp;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class ImageRegistrationOutputTests
{
    [Theory]
    [InlineData(2063, 2041)]
    [InlineData(2160, 2000)]
    public async Task LargeHannRegistrationPreservesOpenCvShiftAndPhotometricReference(int width, int height)
    {
        byte[] referencePixels = new byte[width * height];
        byte[] movingPixels = new byte[referencePixels.Length];
        const int cellSize = 8, shiftX = 16, shiftY = 8;
        int cellsPerRow = (width + cellSize - 1) / cellSize;
        byte[] texture = new byte[cellsPerRow * ((height + cellSize - 1) / cellSize)];
        new Random(311).NextBytes(texture);
        // The coarse texture survives the diagnostic downsampling before the full phase estimate.
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            referencePixels[y * width + x] = texture[y / cellSize * cellsPerRow + x / cellSize];
        for (int row = 0; row < height - shiftY; row++)
            referencePixels.AsSpan(row * width, width - shiftX).CopyTo(movingPixels.AsSpan((row + shiftY) * width + shiftX));
        using Mat referenceInput = Mat.FromPixelData(height, width, MatType.CV_8UC1, referencePixels, width);
        using Mat movingInput = Mat.FromPixelData(height, width, MatType.CV_8UC1, movingPixels, width);
        using Mat referenceGray = new();
        using Mat movingGray = new();
        referenceInput.ConvertTo(referenceGray, MatType.CV_32FC1, 1d / byte.MaxValue);
        movingInput.ConvertTo(movingGray, MatType.CV_32FC1, 1d / byte.MaxValue);
        Point2d expectedShift;
        double expectedResponse;
        using (Mat window = new())
        {
            Cv2.CreateHanningWindow(window, referenceGray.Size(), MatType.CV_32FC1);
            expectedShift = Cv2.PhaseCorrelate(referenceGray, movingGray, window, out expectedResponse);
        }

        using AlgorithmImageBuffer reference = new(width, height, width, AlgorithmImageFormat.Gray8, referencePixels);
        using AlgorithmImageBuffer moving = new(width, height, width, AlgorithmImageFormat.Gray8, movingPixels);
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageRegistration,
                new ImageRegistrationParameters { Interpolation = GeometricTransformInterpolation.Nearest }),
            Inputs =
            [
                new AlgorithmInput { Name = "reference", Image = reference, ColorSpace = "encoded-device-values" },
                new AlgorithmInput { Name = "moving", Image = moving, ColorSpace = "encoded-device-values" },
            ],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Message)));
        var measurements = result.GetArtifact<AlgorithmMeasurementArtifact>("image-registration-summary")!.Measurements;
        Assert.Equal(expectedShift.X, Value("registration.phase_shift_x"));
        Assert.Equal(expectedShift.Y, Value("registration.phase_shift_y"));
        Assert.Equal(expectedResponse, Value("registration.phase_response"));

        // OpenCV windowed the owned reference in-place when its dimensions needed no padding.
        // The photometric comparison must observe the same reference pixels in both cases.
        AlgorithmImageBuffer registered = result.GetArtifact<AlgorithmImageArtifact>("registered-image")!.Image;
        AlgorithmImageBuffer mask = result.GetArtifact<AlgorithmImageArtifact>("valid-region-mask")!.Image;
        using Mat registeredImage = Mat.FromPixelData(height, width, MatType.CV_8UC1, registered.Data.ToArray(), registered.Stride);
        using Mat maskImage = Mat.FromPixelData(height, width, MatType.CV_8UC1, mask.Data.ToArray(), mask.Stride);
        using Mat squared = new();
        registeredImage.ConvertTo(squared, MatType.CV_32FC1, 1d / byte.MaxValue);
        Cv2.Absdiff(referenceGray, squared, squared);
        Cv2.Multiply(squared, squared, squared);
        Assert.Equal(Math.Sqrt(Cv2.Mean(squared, maskImage).Val0), Value("registration.photometric_rmse"), 12);

        double Value(string name) => measurements.Single(value => value.Name == name).Value;
    }

    [Theory]
    [InlineData(AlgorithmImageFormat.Gray16)]
    [InlineData(AlgorithmImageFormat.Bgr48)]
    public async Task LargePaddedUInt16RegistrationMeasuresOnlyMaskedPhotometricDifferences(AlgorithmImageFormat format)
    {
        const int width = 1025, height = 1025;
        const int shiftX = 13, shiftY = 7;
        int channels = format.Channels();
        int rowSamples = width * channels + 3;
        ushort[] referencePixels = new ushort[rowSamples * height];
        ushort[] movingPixels = new ushort[rowSamples * height];
        Random random = new(173);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            ushort pixel = random.Next(2) == 0 ? (ushort)0 : ushort.MaxValue;
            referencePixels.AsSpan(y * rowSamples + x * channels, channels).Fill(pixel);
            if (x + shiftX < width && y + shiftY < height)
                movingPixels.AsSpan((y + shiftY) * rowSamples + (x + shiftX) * channels, channels)
                    .Fill((x + 3 * y) % 7 == 0 ? (ushort)(ushort.MaxValue - pixel) : pixel);
        }

        using AlgorithmImageBuffer reference = new(width, height, rowSamples * sizeof(ushort), format,
            MemoryMarshal.AsBytes(referencePixels.AsSpan()).ToArray());
        using AlgorithmImageBuffer moving = new(width, height, rowSamples * sizeof(ushort), format,
            MemoryMarshal.AsBytes(movingPixels.AsSpan()).ToArray());
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageRegistration,
                new ImageRegistrationParameters { Interpolation = GeometricTransformInterpolation.Nearest, UseHannWindow = false }),
            Inputs =
            [
                new AlgorithmInput { Name = "reference", Image = reference, ColorSpace = "encoded-device-values" },
                new AlgorithmInput { Name = "moving", Image = moving, ColorSpace = "encoded-device-values" },
            ],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });
        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Message)));
        AlgorithmImageBuffer registered = result.GetArtifact<AlgorithmImageArtifact>("registered-image")!.Image;
        AlgorithmImageBuffer mask = result.GetArtifact<AlgorithmImageArtifact>("valid-region-mask")!.Image;
        ReadOnlySpan<ushort> registeredPixels = MemoryMarshal.Cast<byte, ushort>(registered.Data.Span);
        ReadOnlySpan<byte> validMask = mask.Data.Span;
        int valid = 0, different = 0;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            if (validMask[y * width + x] == 0) continue;
            valid++;
            if (referencePixels[y * rowSamples + x * channels] != registeredPixels[(y * width + x) * channels]) different++;
        }

        Assert.InRange(valid, 1, width * height - 1);
        Assert.InRange(different, 1, valid - 1);
        // Normalized endpoints are exactly 0 and 1, so every nonzero squared residual is one.
        double expectedRmse = Math.Sqrt(different / (double)valid);
        double actualRmse = result.GetArtifact<AlgorithmMeasurementArtifact>("image-registration-summary")!.Measurements
            .Single(value => value.Name == "registration.photometric_rmse").Value;
        Assert.Equal(expectedRmse, actualRmse, 12);
    }

    [Theory]
    [InlineData(5_001, 5_000)]
    [InlineData(2_000, 200_001)]
    public async Task OrbUsesActualMatchesAndRespectsReportLimit(int maximumFeatures, int maximumEvaluations)
    {
        const int size = 128;
        byte[] pixels = new byte[size * size];
        new Random(431).NextBytes(pixels);
        using AlgorithmImageBuffer reference = new(size, size, size, AlgorithmImageFormat.Gray8, pixels);
        using AlgorithmImageBuffer moving = reference.Clone();
        var parameters = new ImageRegistrationParameters
        {
            Method = ImageRegistrationMethod.OrbHomography,
            MaximumFeatures = maximumFeatures,
            MaximumConsensusMatches = 10,
            MaximumConsensusEvaluations = maximumEvaluations,
            MaximumReportedMatches = 4,
            Interpolation = GeometricTransformInterpolation.Nearest,
        };
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageRegistration, parameters),
            Inputs =
            [
                new AlgorithmInput { Name = "reference", Image = reference, ColorSpace = "encoded-device-values" },
                new AlgorithmInput { Name = "moving", Image = moving, ColorSpace = "encoded-device-values" },
            ],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });

        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Message)));
        Assert.Equal(pixels, result.GetArtifact<AlgorithmImageArtifact>("registered-image")!.Image.Data.ToArray());
        var measurements = result.GetArtifact<AlgorithmMeasurementArtifact>("image-registration-summary")!.Measurements;
        Assert.Equal(1d, measurements.Single(m => m.Name == "registration.inlier_ratio").Value);
        Assert.Equal(parameters.MaximumReportedMatches, result.GetArtifact<AlgorithmTableArtifact>("image-registration-matches")!.Rows.Count);
    }

    [Fact]
    public async Task RegisteredImageOwnsPackedPixelsFromPaddedInputs()
    {
        const int width = 96, height = 64, stride = width + 5;
        byte[] pixels = new byte[stride * height];
        new Random(431).NextBytes(pixels);
        byte[] expected = new byte[width * height];
        for (int y = 0; y < height; y++)
            pixels.AsSpan(y * stride, width).CopyTo(expected.AsSpan(y * width));
        using AlgorithmImageBuffer reference = new(width, height, stride, AlgorithmImageFormat.Gray8, pixels, 146, 123);
        using AlgorithmImageBuffer moving = reference.Clone();
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageRegistration,
                new ImageRegistrationParameters { Interpolation = GeometricTransformInterpolation.Nearest }),
            Inputs =
            [
                new AlgorithmInput { Name = "reference", Image = reference, ColorSpace = "encoded-device-values" },
                new AlgorithmInput { Name = "moving", Image = moving, ColorSpace = "encoded-device-values" },
            ],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
        });

        Assert.True(result.Status == AlgorithmResultStatus.Succeeded, string.Join(Environment.NewLine, result.Failures.Select(failure => failure.Message)));
        AlgorithmImageBuffer registered = result.GetArtifact<AlgorithmImageArtifact>("registered-image")!.Image;
        Assert.Equal((width, height, width, AlgorithmImageFormat.Gray8, 146d, 123d),
            (registered.Width, registered.Height, registered.Stride, registered.Format, registered.DpiX, registered.DpiY));
        Assert.NotEqual(moving.StorageId, registered.StorageId);
        reference.Dispose();
        moving.Dispose();
        Assert.Equal(expected, registered.Data.ToArray());
    }
}
