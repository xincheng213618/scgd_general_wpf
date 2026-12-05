using ColorVision.ImageEditor.Algorithms;
using System.Reflection;

namespace ColorVision.UI.Tests;

public sealed class RgbCrossLocatorStatisticsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(1024)]
    [InlineData(100001)]
    public void LocatorUpperMedianAndNoiseMatchFullSorting(int length)
    {
        var select = typeof(DisplayMetrologyProvider).GetMethod("SelectCrossUpperMedian", BindingFlags.Static | BindingFlags.NonPublic)!;
        float Select(float[] values) => (float)select.Invoke(null, [values, CancellationToken.None])!;
        var random = new Random(173);
        foreach (double exponent in new[] { 0.1, 1.0, 2.2, 5.0 })
            for (int distribution = 0; distribution < 8; distribution++)
            {
                var signal = new float[length];
                for (int i = 0; i < length; i++)
                {
                    double value = distribution switch
                    {
                        0 => 0,
                        1 => random.Next(65536) / 65535d,
                        2 => i % 4 == 0 ? 1 : 0,
                        3 => random.Next(4) / 3d,
                        4 => (double)i / length,
                        5 => (double)(length - i) / length,
                        6 => (double)Math.Min(i, length - 1 - i) / length,
                        _ => random.NextDouble(),
                    };
                    signal[i] = (float)Math.Pow(value, exponent);
                }
                var ordered = (float[])signal.Clone();
                Array.Sort(ordered);
                float expectedMedian = ordered[length / 2];
                var work = (float[])signal.Clone();
                float median = Select(work);
                Assert.Equal(expectedMedian, median);
                double center = expectedMedian;
                var expectedDeviations = signal.Select(value => (float)Math.Abs(value - center)).ToArray();
                Array.Sort(expectedDeviations);
                for (int i = 0; i < work.Length; i++) work[i] = (float)Math.Abs(signal[i] - (double)median);
                Assert.Equal(expectedDeviations[length / 2], Select(work));
            }
    }

    private delegate float SelectLocatorMedian(ReadOnlySpan<float> signal, int[] histogram, double? center, CancellationToken token);

    [Theory]
    [InlineData(4096)]
    [InlineData(4097)]
    public void IntegerLocatorRankAndNoiseMatchFullSorting(int length)
    {
        var select = typeof(DisplayMetrologyProvider).GetMethod("SelectCrossLocatorMedian", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<SelectLocatorMedian>();
        var histogram = new int[1 << 16];
        var random = new Random(173);
        foreach (double exponent in new[] { 0.1, 1.0, 2.2, 5.0 })
        {
            float[] signal = Enumerable.Range(0, length)
                .Select(index => (float)Math.Pow((index % 3 == 0 ? 17327 : random.Next(65536)) / 65535d, exponent))
                .ToArray();
            var ordered = (float[])signal.Clone();
            Array.Sort(ordered);
            float expectedMedian = ordered[length / 2];
            float median = select(signal, histogram, null, CancellationToken.None);
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedMedian), BitConverter.SingleToInt32Bits(median));

            double center = expectedMedian;
            float[] deviations = signal.Select(value => (float)Math.Abs(value - center)).ToArray();
            Array.Sort(deviations);
            float noise = select(signal, histogram, median, CancellationToken.None);
            Assert.Equal(BitConverter.SingleToInt32Bits(deviations[length / 2]), BitConverter.SingleToInt32Bits(noise));
        }

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => select(new float[length], histogram, null, cancellation.Token));
    }

    [Theory]
    [InlineData(63)]
    [InlineData(64)]
    public void IntegerProfileMedianAndNoiseMatchFullSorting(int length)
    {
        var select = typeof(DisplayMetrologyProvider).GetMethod("CrossProfileMedian", BindingFlags.Static | BindingFlags.NonPublic)!;
        double Select(double[] values) => (double)select.Invoke(null, [values, true, CancellationToken.None])!;

        double SortedMedian(double[] values)
        {
            var sorted = (double[])values.Clone();
            Array.Sort(sorted);
            int middle = sorted.Length / 2;
            return sorted.Length % 2 == 0 ? (sorted[middle - 1] + sorted[middle]) / 2 : sorted[middle];
        }

        foreach (int levels in new[] { 4, length })
        {
            double[] profile = Enumerable.Range(0, length)
                .Select(index => (double)(float)((index * 19 % levels) / 257d))
                .ToArray();
            double expected = SortedMedian(profile);
            double center = Select((double[])profile.Clone());
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(center));
            double[] noise = profile.Select(value => Math.Abs(value - center)).ToArray();
            expected = SortedMedian(noise);
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(Select(noise)));
        }
    }
}
