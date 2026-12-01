using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System.Buffers.Binary;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class FieldSfrMeasurementTests
{
    [Theory]
    [InlineData(0, 137, 65, 1)]
    [InlineData(1, 137, 65, 1)]
    [InlineData(2, 137, 65, 1)]
    [InlineData(1, 1027, 513, 1)]
    [InlineData(2, 539, 509, 1.25)]
    public async Task IntegerSignalsMatchTheExactlyDecodedFloatReference(int selectedChannel, int width, int height, double exponent)
    {
        int colorStride = width * 6 + 3, grayStride = width * 4, gray16Stride = width * 2 + 5;
        double centerX = (width - 1) / 2d, centerY = (height - 1) / 2d;
        byte[] colorPixels = new byte[colorStride * height], grayPixels = new byte[grayStride * height];
        byte[] gray16Pixels = new byte[gray16Stride * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        for (int channel = 0; channel < 3; channel++)
        {
            double edge = Math.Clamp(0.5 + (x - centerX - (0.08 + 0.04 * channel) * (y - centerY)) / 4, 0, 1);
            ushort code = (ushort)Math.Round(1000 + channel * 1201 + (channel == 1 ? 1 - edge : edge) * 48000);
            BinaryPrimitives.WriteUInt16LittleEndian(colorPixels.AsSpan(y * colorStride + x * 6 + channel * 2), code);
            if (channel == selectedChannel)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(gray16Pixels.AsSpan(y * gray16Stride + x * 2), code);
                BinaryPrimitives.WriteSingleLittleEndian(grayPixels.AsSpan(y * grayStride + x * 4), (float)Math.Pow(code / 65535.0, exponent));
            }
        }

        using AlgorithmImageBuffer packed = new(width, height, colorStride, AlgorithmImageFormat.Bgr48, colorPixels);
        using AlgorithmImageBuffer gray16 = new(width, height, gray16Stride, AlgorithmImageFormat.Gray16, gray16Pixels);
        using AlgorithmImageBuffer gray = new(width, height, grayStride, AlgorithmImageFormat.Gray32Float, grayPixels);
        using AlgorithmResult expected = await Run(gray, 0, 1);

        Assert.Equal(AlgorithmResultStatus.Succeeded, expected.Status);
        foreach (var (source, channel) in new[] { (packed, selectedChannel), (gray16, 0) })
        {
            using AlgorithmResult actual = await Run(source, channel, exponent);
            Assert.Equal(AlgorithmResultStatus.Succeeded, actual.Status);
            foreach (string artifact in new[] { "field-sfr", "sfr-curves" })
                Assert.Equal(JsonSerializer.Serialize(expected.GetArtifact<AlgorithmTableArtifact>(artifact)!.Rows),
                    JsonSerializer.Serialize(actual.GetArtifact<AlgorithmTableArtifact>(artifact)!.Rows));
        }

        static ValueTask<AlgorithmResult> Run(AlgorithmImageBuffer image, int channel, double exponent)
            => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.FieldSfr,
                    new FieldSfrParameters { Columns = 1, Rows = 1, Channel = channel, DecodeExponent = exponent }),
                Inputs = [new AlgorithmInput { Name = "source", Image = image }],
                RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
            });
    }

    [Fact]
    public async Task HorizontalBandsMatchTheTransposedVerticalMeasurement()
    {
        const int width = 1031, height = 2087, horizontalStride = width + 5, verticalStride = height + 7;
        byte[] horizontalPixels = new byte[horizontalStride * height], verticalPixels = new byte[verticalStride * width];
        for (int row = 0; row < 2; row++)
            for (int column = 0; column < 2; column++)
            {
                int x0 = column * width / 2, x1 = (column + 1) * width / 2;
                int y0 = row * height / 2, y1 = (row + 1) * height / 2;
                double centerX = (x0 + x1 - 1) / 2d, centerY = (y0 + y1 - 1) / 2d;
                double slope = column == 0 ? 0.09 : -0.15;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        double distance = y - centerY - slope * (x - centerX);
                        double edge = Math.Clamp(0.5 + distance / (4 + row), 0, 1);
                        byte value = (byte)Math.Round(30 + 190 * (row == 0 ? edge : 1 - edge));
                        horizontalPixels[y * horizontalStride + x] = value;
                        verticalPixels[x * verticalStride + y] = value;
                    }
            }

        using AlgorithmImageBuffer horizontalImage = new(width, height, horizontalStride, AlgorithmImageFormat.Gray8, horizontalPixels);
        using AlgorithmImageBuffer verticalImage = new(height, width, verticalStride, AlgorithmImageFormat.Gray8, verticalPixels);
        using AlgorithmResult horizontal = await Run(horizontalImage, horizontalEdge: true);
        using AlgorithmResult vertical = await Run(verticalImage, horizontalEdge: false);

        Assert.Equal(AlgorithmResultStatus.Succeeded, horizontal.Status);
        Assert.Equal(AlgorithmResultStatus.Succeeded, vertical.Status);
        var horizontalField = horizontal.GetArtifact<AlgorithmTableArtifact>("field-sfr")!.Rows;
        var verticalField = vertical.GetArtifact<AlgorithmTableArtifact>("field-sfr")!.Rows;
        var horizontalCurves = horizontal.GetArtifact<AlgorithmTableArtifact>("sfr-curves")!.Rows;
        var verticalCurves = vertical.GetArtifact<AlgorithmTableArtifact>("sfr-curves")!.Rows;
        Assert.Equal(4, horizontalField.Count);
        Assert.Equal(4, verticalField.Count);
        Assert.Equal(4 * 65, horizontalCurves.Count);
        Assert.Equal(4 * 65, verticalCurves.Count);
        for (int cell = 0; cell < 4; cell++)
        {
            int transposedCell = cell % 2 * 2 + cell / 2;
            Assert.Equal(cell, horizontalField[cell]["cell"].GetInt32());
            Assert.Equal(transposedCell, verticalField[transposedCell]["cell"].GetInt32());
            Assert.True(horizontalField[cell]["valid"].GetBoolean());
            Assert.True(verticalField[transposedCell]["valid"].GetBoolean());
            foreach (string key in new[] { "slope", "edgeFitRms_px", "mtf50_cyclesPerPixel" })
                Assert.Equal(horizontalField[cell][key].GetDouble(), verticalField[transposedCell][key].GetDouble());
            for (int bin = 0; bin < 65; bin++)
            {
                var horizontalBin = horizontalCurves[cell * 65 + bin];
                var verticalBin = verticalCurves[transposedCell * 65 + bin];
                Assert.Equal(cell, horizontalBin["cell"].GetInt32());
                Assert.Equal(transposedCell, verticalBin["cell"].GetInt32());
                Assert.Equal(bin / 128.0, horizontalBin["cyclesPerPixel"].GetDouble());
                Assert.Equal(horizontalBin["cyclesPerPixel"].GetDouble(), verticalBin["cyclesPerPixel"].GetDouble());
                Assert.Equal(horizontalBin["mtf"].GetDouble(), verticalBin["mtf"].GetDouble());
            }
        }

        static ValueTask<AlgorithmResult> Run(AlgorithmImageBuffer image, bool horizontalEdge)
            => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.FieldSfr, new FieldSfrParameters
                    { Columns = 2, Rows = 2, HorizontalEdge = horizontalEdge }),
                Inputs = [new AlgorithmInput { Name = "source", Image = image }],
                RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
            });
    }
}
