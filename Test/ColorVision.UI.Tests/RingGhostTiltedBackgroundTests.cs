using ColorVision.Algorithms;
using ColorVision.Engine.Templates.Jsons.RingGhost;
using ColorVision.ImageEditor.Algorithms;

namespace ColorVision.UI.Tests;

public sealed class RingGhostTiltedBackgroundTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(90, false)]
    [InlineData(180, false)]
    [InlineData(45, false)]
    [InlineData(45, true)]
    public async Task EccentricPupilOnTiltedBackgroundRequiresAnIndependentOuterFlank(int degrees, bool partialFade)
    {
        const int size = 900;
        var signal = new float[size * size];
        var random = new Random(20261207);
        double direction = degrees * Math.PI / 180;
        double cos = Math.Cos(direction), sin = Math.Sin(direction);
        static double Step(double distance, double width) => 1 / (1 + Math.Exp(-distance / width));
        static double Gaussian(double distance, double width) => Math.Exp(-distance * distance / (2 * width * width));
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = x - 452.7, dy = y - 447.2;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            double u = dx - 23, v = dy + 8;
            double pupilRadius = Math.Sqrt(u * u + v * v);
            double background = Math.Max(3, 90 + .7 * (dx * cos + dy * sin) + 70 * Step(pupilRadius - 110, 4));
            // The control has only a primary and one ghost. The positive adds a partial fade outside the pupil.
            double angle = Math.Abs(Math.IEEERemainder(Math.Atan2(v, u) - direction - Math.PI, 2 * Math.PI));
            double arc = 1 - Step(angle - 1.32, .06);
            double fade = partialFade ? 35 * (1 - 2 * arc) * Step(pupilRadius - 149, 6) : 0;
            signal[y * size + x] = (float)(background + fade + 39000 * Gaussian(radius - 260, 5)
                + 100 * Gaussian(radius - 196, 6) + (random.NextDouble() - .5) * 5);
        }

        var bytes = new byte[signal.Length * sizeof(float)];
        Buffer.BlockCopy(signal, 0, bytes, 0, bytes.Length);
        using var image = new AlgorithmImageBuffer(size, size, size * sizeof(float), AlgorithmImageFormat.Gray32Float, bytes);
        const RingGhostOrderMapping mapping = RingGhostOrderMapping.OuterIsFirst;
        using var result = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.RingGhost, new RingGhostMeasurementParameters { OrderMapping = mapping }),
            Inputs = [new AlgorithmInput { Name = "source", Image = image, Ownership = AlgorithmInputOwnership.Borrowed, ColorSpace = AlgorithmInput.CieLuminance }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });
        var output = LocalRingGhostResult.FromAlgorithm(result, size, size, mapping);
        Assert.Equal(1, output.CandidateCount);
        Assert.InRange(output.GMR1, .75, .85);
        Assert.Equal(partialFade ? "SECOND_DETECTED" : "SECOND_NOT_DETECTED", output.MeasurementStatus);
        if (!partialFade) Assert.Equal(0d, output.GetOutputRatios()["GMR2"]);
    }
}
