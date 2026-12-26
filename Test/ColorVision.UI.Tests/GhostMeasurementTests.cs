using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class GhostMeasurementTests
{
    [Fact]
    public async Task IsolatedNoiseContributesToOutsideEnergyWithoutSuppressingTheEligibleTarget()
    {
        const int width = 256, height = 256, noiseCount = 2048;
        var pixels = new float[width * height];
        pixels[128 * width + 128] = .75f;
        for (int i = 0; i < noiseCount; i++)
            pixels[2 * (i / 64) * width + 2 * (i % 64)] = .125f;
        for (int y = 201; y < 206; y++)
            Array.Fill(pixels, .5f, y * width + 19, 5);

        using var image = new AlgorithmImageBuffer(width, height, width * sizeof(float), AlgorithmImageFormat.Gray32Float,
            MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray());
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.Ghost, new GhostMeasurementParameters { MinimumArea = 3 }),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var row = Assert.Single(result.GetArtifact<AlgorithmTableArtifact>("stray-light-candidates")!.Rows);
        Assert.Equal(25, row["area_px2"].GetInt32());
        Assert.Equal(21, row["x_px"].GetDouble());
        Assert.Equal(203, row["y_px"].GetDouble());
        Assert.Equal(25 * .5 / .75, row["energyOverPrimaryRegion"].GetDouble());
        var metrics = result.GetArtifact<AlgorithmMeasurementArtifact>("summary-1")!.Measurements;
        Assert.Equal((noiseCount * .125 + 25 * .5) / .75, metrics.Single(m => m.Name == "outside_integral_over_primary_region").Value);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(.0625f)]
    public async Task ThresholdEqualityAndPrimaryBoundaryPreserveCandidateAndOutsideEnergy(float background)
    {
        const int width = 65, height = 73, stridePixels = width + 3;
        float[] pixels = new float[stridePixels * height];
        Array.Fill(pixels, background == 0 ? -0f : background / 2);
        for (int y = 18; y < 54; y++)
            Array.Fill(pixels, background + .5f, y * stridePixels + 16, 32);
        pixels[19 * stridePixels + 17] = background + .75f;

        Array.Fill(pixels, background + .25f, 3 * stridePixels + 4, 5);
        Array.Fill(pixels, background + .1875f, 31 * stridePixels + 48, 2);
        Array.Fill(pixels, background + .1875f, 32 * stridePixels + 48, 2);
        pixels[72 * stridePixels + 62] = background + .9375f;
        pixels[70 * stridePixels + 26] = background + .0625f;

        using AlgorithmImageBuffer input = new(width, height, stridePixels * sizeof(float), AlgorithmImageFormat.Gray32Float,
            MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray());
        using AlgorithmResult result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.Ghost, new GhostMeasurementParameters
            {
                PrimaryX = .25, PrimaryY = .25, PrimaryWidth = .5, PrimaryHeight = .5,
                Background = background, RelativeThreshold = .25, MinimumArea = 3,
            }),
            Inputs = [new AlgorithmInput { Image = input, Name = "source", ColorSpace = "sensor" }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = result.GetArtifact<AlgorithmTableArtifact>("stray-light-candidates")!.Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal("streak_candidate", rows[0]["kind"].GetString());
        Assert.Equal(5, rows[0]["area_px2"].GetInt32());
        Assert.Equal(6, rows[0]["x_px"].GetDouble());
        Assert.Equal("connected_flare_candidate", rows[1]["kind"].GetString());
        Assert.Equal(4, rows[1]["area_px2"].GetInt32());
        Assert.Equal(48.5, rows[1]["x_px"].GetDouble());
        Assert.Equal(.25, rows[1]["peakOverPrimaryPeak"].GetDouble());
        Assert.Equal(.75 / 576.25, rows[1]["energyOverPrimaryRegion"].GetDouble());

        var metrics = result.GetArtifact<AlgorithmMeasurementArtifact>("summary-1")!.Measurements;
        Assert.Equal(3 / 576.25, metrics.Single(value => value.Name == "outside_integral_over_primary_region").Value);
        Assert.Equal(3d / (width * height - 32 * 36) / .75, metrics.Single(value => value.Name == "outside_mean_over_primary_peak").Value);
    }

    [Fact]
    public async Task LargePaddedGray16MatchesExactlyDecodedGhostMeasurement()
    {
        const int width = 1031, height = 1021, packedStride = width * sizeof(ushort) + 3, decodedStride = width * sizeof(float);
        const int primaryX = width / 4, primaryY = height / 4, primaryWidth = width / 2, primaryHeight = height / 2;
        byte[] packed = new byte[packedStride * height], decoded = new byte[decodedStride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                bool primary = x >= primaryX && x < primaryX + primaryWidth && y >= primaryY && y < primaryY + primaryHeight;
                bool ghost = (x < 32 && y is >= 31 and < 48) || (x >= width - 25 && y >= height - 17);
                ushort code = (ushort)(primary ? 20000 + (x + y) % 1901 : ghost ? 3000 + (x + y * 9) % 997 : 65 + (x + y) % 7);
                BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(y * packedStride + x * sizeof(ushort)), code);
                BinaryPrimitives.WriteSingleLittleEndian(decoded.AsSpan(y * decodedStride + x * sizeof(float)), (float)(code / 65535.0));
            }

        using var raw = new AlgorithmImageBuffer(width, height, packedStride, AlgorithmImageFormat.Gray16, packed);
        using var normalized = new AlgorithmImageBuffer(width, height, decodedStride, AlgorithmImageFormat.Gray32Float, decoded);
        using AlgorithmResult expected = await Run(normalized);
        using AlgorithmResult actual = await Run(raw);

        Assert.Equal(AlgorithmResultStatus.Succeeded, expected.Status);
        Assert.Equal(AlgorithmResultStatus.Succeeded, actual.Status);
        Assert.Equal(2, actual.GetArtifact<AlgorithmTableArtifact>("stray-light-candidates")!.Rows.Count);
        Assert.Equal(JsonSerializer.Serialize(expected.Artifacts), JsonSerializer.Serialize(actual.Artifacts));

        static ValueTask<AlgorithmResult> Run(AlgorithmImageBuffer image)
            => ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.Ghost, new GhostMeasurementParameters
                {
                    PrimaryX = .25, PrimaryY = .25, PrimaryWidth = .5, PrimaryHeight = .5,
                    Background = (float)(65 / 65535.0), RelativeThreshold = .05,
                }),
                Inputs = [new AlgorithmInput { Image = image, Name = "source", ColorSpace = "sensor" }],
                RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
            });
    }
}
