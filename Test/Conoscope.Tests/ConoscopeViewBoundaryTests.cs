using Conoscope.Core;
using Conoscope.Properties;
using OpenCvSharp;

namespace Conoscope.Tests;

public sealed class ConoscopeViewStateTests
{
    [Fact]
    public void StateRaisesPropertyChangedOnlyWhenAValueActuallyChanges()
    {
        ConoscopeViewState state = new();
        List<string?> changedProperties = [];
        state.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        state.UsePseudoColor = state.UsePseudoColor;
        state.UsePseudoColor = !state.UsePseudoColor;
        state.UsePseudoColor = state.UsePseudoColor;

        state.FilterKernelSize = 11;
        state.FilterKernelSize = 11;

        state.ColorDifferenceReferenceMode = ColorDifferenceReferenceMode.Custom;
        state.ColorDifferenceReferenceMode = ColorDifferenceReferenceMode.Custom;

        Assert.Equal(
            [
                nameof(ConoscopeViewState.UsePseudoColor),
                nameof(ConoscopeViewState.FilterKernelSize),
                nameof(ConoscopeViewState.ColorDifferenceReferenceMode)
            ],
            changedProperties);
    }
}

public sealed class ExportChannelReadinessTests
{
    public static TheoryData<ExportChannel> XyzChannels => new()
    {
        ExportChannel.X,
        ExportChannel.Z,
        ExportChannel.CieX,
        ExportChannel.CieY,
        ExportChannel.CieU,
        ExportChannel.CieV
    };

    [Fact]
    public void YChannelDependsOnlyOnYData()
    {
        using Mat plane = new(2, 2, MatType.CV_32FC1);
        Assert.Equal(Resources.MsgLoadImageFirst, default(ConoscopeChannels).GetUnavailableReason(ExportChannel.Y));
        Assert.Null(new ConoscopeChannels(null, plane, null).GetUnavailableReason(ExportChannel.Y));
    }

    [Theory]
    [MemberData(nameof(XyzChannels))]
    public void XyzChannelsRequireCompleteXyzData(ExportChannel channel)
    {
        using Mat plane = new(2, 2, MatType.CV_32FC1);
        Assert.Equal(Resources.XYZDataNotLoaded, new ConoscopeChannels(null, plane, null).GetUnavailableReason(channel));
        Assert.Null(new ConoscopeChannels(plane, plane, plane).GetUnavailableReason(channel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContrastRequiresYAndReferenceButNotCompleteXyz(bool hasXyzData)
    {
        using Mat plane = new(2, 2, MatType.CV_32FC1);
        Mat? xz = hasXyzData ? plane : null;
        var inputs = new ConoscopeChannels(xz, null, xz) { ReferenceY = plane };
        Assert.Equal(Resources.MsgLoadImageFirst, inputs.GetUnavailableReason(ExportChannel.Contrast));
        Assert.Null((inputs with { Y = plane }).GetUnavailableReason(ExportChannel.Contrast));
    }

    [Fact]
    public void ContrastReportsMissingAndMismatchedReferencesPrecisely()
    {
        using Mat plane = new(2, 2, MatType.CV_32FC1);
        using Mat other = new(2, 3, MatType.CV_32FC1);
        var inputs = new ConoscopeChannels(null, plane, null) { ContrastKind = ContrastReferenceKind.Black };
        Assert.Equal(string.Format(Resources.MsgSaveContrastReferenceRequired, Resources.ContrastReferenceBlackField),
            inputs.GetUnavailableReason(ExportChannel.Contrast));
        Assert.Equal(string.Format(Resources.MsgContrastReferenceImageSizeMismatch, Resources.ContrastReferenceBlackField),
            (inputs with { ReferenceY = other }).GetUnavailableReason(ExportChannel.Contrast));
    }

    [Theory]
    [InlineData(ColorDifferenceReferenceMode.D65, .1978, .4684)]
    [InlineData(ColorDifferenceReferenceMode.D50, .2009, .4707)]
    [InlineData(ColorDifferenceReferenceMode.A, .2560, .5242)]
    [InlineData(ColorDifferenceReferenceMode.D75, .1952, .4670)]
    [InlineData(ColorDifferenceReferenceMode.Custom, .2, .4)]
    public void FixedPointsRequireXyzAndIgnoreImageReferences(ColorDifferenceReferenceMode mode, double u, double v)
    {
        using Mat plane = new(2, 2, MatType.CV_32FC1);
        var inputs = new ConoscopeChannels(null, plane, null)
        {
            DifferenceMode = mode,
            PointReference = ConoscopeChannels.ResolveFixedPoint(mode, .2, .4)
        };
        Assert.Equal(new ConoscopeUvReference(u, v), inputs.PointReference);
        Assert.Equal(Resources.XYZDataNotLoaded, inputs.GetUnavailableReason(ExportChannel.ColorDifference));
        Assert.Null((inputs with { X = plane, Z = plane }).GetUnavailableReason(ExportChannel.ColorDifference));
    }

    [Fact]
    public void MissingPointReferencesDoNotSilentlyReportZeroDifference()
    {
        using Mat plane = new(2, 2, MatType.CV_32FC1);
        var inputs = new ConoscopeChannels(plane, plane, plane)
        {
            DifferenceMode = ColorDifferenceReferenceMode.Custom,
            PointReference = ConoscopeChannels.ResolveFixedPoint(ColorDifferenceReferenceMode.Custom, double.NaN, .4)
        };
        Assert.Equal(Resources.MsgInvalidCustomUvReference, inputs.GetUnavailableReason(ExportChannel.ColorDifference));
        Assert.True(double.IsNaN(inputs.GetPixelValue(0, 0, new(1, 1, 1), ExportChannel.ColorDifference)));
        inputs = inputs with { DifferenceMode = ColorDifferenceReferenceMode.ImageCenter };
        Assert.Equal(Resources.MsgNoPixelsInCenter, inputs.GetUnavailableReason(ExportChannel.ColorDifference));
        Assert.Null((inputs with { PointReference = new(.2, .3) }).GetUnavailableReason(ExportChannel.ColorDifference));
    }

    [Fact]
    public void ImageColorDifferenceRequiresBothReferencePlanesToMatch()
    {
        using Mat plane = new(2, 2, MatType.CV_32FC1);
        using Mat other = new(2, 3, MatType.CV_32FC1);
        var inputs = new ConoscopeChannels(plane, plane, plane)
        {
            DifferenceMode = ColorDifferenceReferenceMode.ReferenceImage, ReferenceU = plane
        };
        Assert.Equal(Resources.MsgGlobalColorDifferenceReferenceRequired, inputs.GetUnavailableReason(ExportChannel.ColorDifference));
        inputs = inputs with { ReferenceV = other };
        Assert.Equal(Resources.MsgImageSizeMismatch, inputs.GetUnavailableReason(ExportChannel.ColorDifference));
        Assert.Equal(Resources.MsgImageSizeMismatch, Assert.Throws<InvalidOperationException>(inputs.CreateColorDifferenceMat).Message);
        Assert.True(double.IsNaN(inputs.GetPixelValue(0, 0, new(1, 1, 1), ExportChannel.ColorDifference)));
        using var source = new ConoscopeExportSource(new("VA60", new(1, 1), 60, 1), inputs);
        Assert.True(double.IsNaN(source.Context.ReadColorDifference!(0, 0)));
        Assert.True(double.IsNaN(source.Context.ReadContrast!(0, 0)));
        Assert.Null((inputs with { ReferenceV = plane }).GetUnavailableReason(ExportChannel.ColorDifference));
    }
}
