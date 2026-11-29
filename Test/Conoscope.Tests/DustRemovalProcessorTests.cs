using Conoscope.Core;
using Conoscope.Processing.Preprocess;
using OpenCvSharp;

namespace Conoscope.Tests;

public sealed class DustRemovalProcessorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DetectsAndRepairsOnlyAcceptedComponentsWithinAStridedImage(bool includeRejectedComponents)
    {
        using var parent = new Mat(62, 63, MatType.CV_32FC1, Scalar.All(40));
        using Mat source = parent[new Rect(3, 2, 55, 56)];
        source.Set(11, 10, 5f);
        source.Set(11, 18, 100f);
        if (includeRejectedComponents)
        {
            using Mat dark = source[new Rect(10, 30, 3, 3)];
            using Mat bright = source[new Rect(18, 30, 3, 3)];
            dark.SetTo(Scalar.All(5));
            bright.SetTo(Scalar.All(100));
        }
        Mat? channel = source;
        var options = new DustRemovalOptions(DustRemovalMode.Both, 12, 1, 1, 2);

        try
        {
            DustRemovalSummary summary = DustRemovalProcessor.ApplyToSingleChannel(ref channel, source, options);

            Assert.Equal(new DustRemovalSummary(1, 1, 5, 5), summary);
            Assert.NotSame(source, channel);
            Assert.NotNull(channel);
            Assert.Equal(40f, channel.At<float>(11, 10));
            Assert.Equal(40f, channel.At<float>(11, 18));
            Assert.Equal(includeRejectedComponents ? 5f : 40f, channel.At<float>(31, 11));
            Assert.Equal(includeRejectedComponents ? 100f : 40f, channel.At<float>(31, 19));
            Assert.Equal(5f, parent.At<float>(13, 13));
            Assert.Equal(100f, parent.At<float>(13, 21));
        }
        finally
        {
            channel?.Dispose();
        }
    }

    [Fact]
    public void NoAcceptedComponentsKeepTheOriginalChannelAndItsPixels()
    {
        using var source = new Mat(28, 27, MatType.CV_32FC1, Scalar.All(40));
        source.Set(11, 10, 5f);
        source.Set(11, 18, 100f);
        Mat? channel = source;
        var options = new DustRemovalOptions(DustRemovalMode.Both, 12, 2, 2, 2);

        try
        {
            DustRemovalSummary summary = DustRemovalProcessor.ApplyToSingleChannel(ref channel, source, options);

            Assert.Equal(default, summary);
            Assert.Same(source, channel);
            Assert.Equal(5f, source.At<float>(11, 10));
            Assert.Equal(100f, source.At<float>(11, 18));
        }
        finally
        {
            if (!ReferenceEquals(source, channel))
                channel?.Dispose();
        }
    }
}
