using Conoscope.Analysis;
using Conoscope.ApplicationServices.Analysis;
using Conoscope.Properties;
using OpenCvSharp;
using System.Globalization;

namespace Conoscope.Tests;

public sealed class FocusPointMeasurementServiceTests
{
    private static readonly FocusPointRegion Right = new("A", new(6, 4), 1);
    private static readonly FocusPointRegion Below = new("B", new(4, 6), 1);

    private static FocusPointSampler Source(Mat? x, Mat? y, Mat? z, int width = 9)
        => new(@"C:\data\test.cvcie", x, y, z, width, 9, new(4, 4), 4, 2, 60);

    [Fact]
    public void CaptureFreezesTheSameFiniteSamplesAndAnglesAsIndividualMeasurements()
    {
        using Mat x = new(9, 9, MatType.CV_32FC1, Scalar.All(2));
        using Mat y = new(9, 9, MatType.CV_32FC1, Scalar.All(4));
        using Mat z = new(9, 9, MatType.CV_32FC1, Scalar.All(6));
        x.Set(4, 5, float.NaN);
        y.Set(4, 6, 20f);
        var sampler = Source(x, y, z);

        Assert.True(sampler.TryMeasure(Right, out var point, out int count, out var error), error);
        Assert.Equal(4, count);
        Assert.Equal(8, point.Measurement.Y);
        Assert.Equal(0.125, point.Measurement.Chromaticity.x);
        Assert.Equal(0.5, point.Measurement.Chromaticity.y);
        Assert.Equal(30d, point.PolarDegrees);
        Assert.Equal(0.5, point.RadiusDegrees);

        Assert.True(sampler.TryCapture("R", [Right, Below], out var capture, out error), error);
        y.SetTo(Scalar.All(0));
        Assert.Equal("R", capture.SlotName);
        Assert.Equal("test.cvcie", capture.SourceLabel);
        Assert.Equal(2, capture.PointCount);
        Assert.Equal(point, capture.Points[0]);
        Assert.Equal("B", capture.Points[1].Key);
        Assert.Equal(270d, capture.Points[1].AzimuthDegrees);
        Assert.Equal(4, capture.Points[1].Measurement.Y);
    }

    [Theory]
    [InlineData("zh-CN", "[关注点] test.cvcie - A")]
    [InlineData("zh-Hant", "[關注點] test.cvcie - A")]
    [InlineData("en", "[Focus Pt] test.cvcie - A")]
    public void PointLabelUsesTheLocalizedFileAndPointTemplate(string culture, string expected)
    {
        using Mat channel = new(9, 9, MatType.CV_32FC1, Scalar.All(1));
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var sampler = Source(channel, channel, channel);
            Assert.True(sampler.TryMeasure(Right, out var point, out _, out var error), error);
            Assert.Equal(expected, point.Measurement.FileName);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void PointNameWithPathSeparatorsDoesNotTruncateTheMeasurementLabel()
    {
        using Mat channel = new(9, 9, MatType.CV_32FC1, Scalar.All(1));
        var sampler = Source(channel, channel, channel);
        const string name = @"A/B\C";
        Assert.True(sampler.TryMeasure(Right with { Name = name }, out var point, out _, out var error), error);

        Assert.Equal(name, point.Key);
        Assert.Equal(@"C:\data\test.cvcie", point.Measurement.FilePath);
        Assert.Equal(string.Format(Resources.FocusPointLabel, "test.cvcie", name), point.Measurement.FileName);
        Assert.Equal("test.cvcie", new ImageMeasurement(point.Measurement.FilePath, 1, 1, 1, default).FileName);
    }

    [Fact]
    public void NoPartialCaptureEscapesWhenTheSecondRegionIsEmptyOrHasADuplicateName()
    {
        using Mat channel = new(9, 9, MatType.CV_32FC1, Scalar.All(1));
        var sampler = Source(channel, channel, channel);
        Assert.False(sampler.TryCapture("G", [Right, Below with { Center = new(40, 60) }], out var partial, out var error));
        Assert.Null(partial);
        Assert.Contains("test.cvcie - B", error);

        Assert.False(sampler.TryCapture("G", [Right, Below with { Name = Right.Name }], out var duplicate, out error));
        Assert.Null(duplicate);
        Assert.Equal(string.Format(Resources.MsgMeasurementDuplicateFocusPoint, "G", "A"), error);
    }

    [Fact]
    public void MissingRegionsAndUnavailableChannelsOrDisplayHaveExplicitErrors()
    {
        using Mat channel = new(9, 9, MatType.CV_32FC1, Scalar.All(1));
        Assert.False(Source(channel, channel, channel).TryCapture("B", [], out var empty, out var error));
        Assert.Null(empty);
        Assert.Equal(Resources.MsgDrawFocusPointsFirst, error);

        foreach (var sampler in new[] { Source(null, channel, null), Source(channel, channel, channel, width: 0) })
        {
            Assert.False(sampler.TryCapture("B", [Right], out var unavailable, out error));
            Assert.Null(unavailable);
            Assert.Equal(Resources.MsgFocusPointNotReady, error);
        }
    }
}
