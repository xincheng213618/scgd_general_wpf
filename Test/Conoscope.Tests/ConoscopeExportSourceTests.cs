using Conoscope.Core;
using Conoscope.ApplicationServices.Preprocess;
using Conoscope.Processing.Preprocess;
using OpenCvSharp;

namespace Conoscope.Tests;

public sealed class ConoscopeExportSourceTests
{
    [Fact]
    public void MeasurementSelectionGuardsOnlyReferencesUsedByTheRequestedChannel()
    {
        using var plane = new Mat(2, 2, MatType.CV_32FC1, Scalar.All(12));
        using var reference = plane.Clone();
        var geometry = new ConoscopeSourceGeometry("VA60", new(1, 1), 60, 1);
        var inputs = new ConoscopeChannels(plane, plane, plane)
        {
            DifferenceMode = ColorDifferenceReferenceMode.ReferenceImage,
            ReferenceU = reference, ReferenceV = reference, ReferenceY = reference,
            ContrastKind = ContrastReferenceKind.White
        };
        var selected = new ConoscopeMeasurementSelection(geometry, inputs);
        Assert.False(selected.Matches(default, ExportChannel.Y));
        Assert.False(selected.Matches(new(geometry with { MaxAngle = 80 }, inputs), ExportChannel.Y));
        Assert.False(selected.Matches(new(geometry with { PixelsPerDegree = 2 }, inputs), ExportChannel.Y));
        var changedColor = new ConoscopeMeasurementSelection(geometry, inputs with { ReferenceU = plane });
        Assert.True(selected.Matches(changedColor, ExportChannel.Y));
        Assert.True(selected.Matches(changedColor, ExportChannel.Contrast));
        Assert.False(selected.Matches(changedColor, ExportChannel.ColorDifference));
        var changedContrast = new ConoscopeMeasurementSelection(geometry, inputs with { ReferenceY = plane });
        Assert.True(selected.Matches(changedContrast, ExportChannel.ColorDifference));
        Assert.False(selected.Matches(changedContrast, ExportChannel.Contrast));

        var point = inputs with { DifferenceMode = ColorDifferenceReferenceMode.Custom, PointReference = new(0.2, 0.4) };
        var custom = new ConoscopeMeasurementSelection(geometry, point);
        Assert.False(selected.Matches(custom, ExportChannel.ColorDifference));
        Assert.False(custom.Matches(new(geometry, point with { PointReference = new(0.21, 0.4) }), ExportChannel.ColorDifference));
        Assert.True(custom.Matches(new(geometry, point with { ReferenceU = null }), ExportChannel.ColorDifference));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisplayProbeAndRetainedExportAgreeWhenReferencesAreReplaced(bool referenceImage)
    {
        using Mat x = new(2, 2, MatType.CV_32FC1, Scalar.All(1));
        using Mat y = new(2, 2, MatType.CV_32FC1, Scalar.All(2));
        using Mat z = new(2, 2, MatType.CV_32FC1, Scalar.All(3));
        using Mat u = new(2, 2, MatType.CV_32FC1, Scalar.All(.25));
        using Mat v = new(2, 2, MatType.CV_32FC1, Scalar.All(.375));
        using Mat black = new(2, 2, MatType.CV_32FC1, Scalar.All(.5));
        var inputs = new ConoscopeChannels(x, y, z)
        {
            DifferenceMode = referenceImage ? ColorDifferenceReferenceMode.ReferenceImage : ColorDifferenceReferenceMode.Custom,
            ReferenceU = referenceImage ? u : null, ReferenceV = referenceImage ? v : null,
            PointReference = referenceImage ? null : new(.25, .375),
            ContrastKind = ContrastReferenceKind.Black, ReferenceY = black
        };
        using var export = new ConoscopeExportSource(new("VA60", new(1, 1), 60, 1), inputs);
        using Mat contrast = inputs.CreateContrastMat();
        using Mat difference = inputs.CreateColorDifferenceMat();
        var xyz = new ConoscopeXyzValue(1, 2, 3);
        double expected = ConoscopeColorimetry.CalculateColorDifference(1, 2, 3, .25, .375);
        Assert.Equal(expected, difference.At<float>(1, 1), 6);
        Assert.Equal(4, contrast.At<float>(1, 1));
        Assert.Equal(expected, inputs.GetPixelValue(1, 1, xyz, ExportChannel.ColorDifference));
        Assert.Equal(4, inputs.GetPixelValue(1, 1, xyz, ExportChannel.Contrast));
        u.Dispose();
        v.Dispose();
        black.Dispose();
        Assert.Equal(expected, export.Context.ReadColorDifference!(1, 1));
        Assert.Equal(4, export.Context.ReadContrast!(1, 1));
    }

    [Fact]
    public void NativeHeadersSurviveSourceDisposalWithoutCopyingLargeBuffers()
    {
        using Mat xStorage = new(6, 9, MatType.CV_32FC1, Scalar.All(-1));
        using Mat yStorage = new(6, 11, MatType.CV_32FC1, Scalar.All(-2));
        using Mat zStorage = new(6, 13, MatType.CV_32FC1, Scalar.All(-3));
        using Mat referenceStorage = new(7, 14, MatType.CV_32FC1, Scalar.All(-10));
        using Mat x = xStorage.SubMat(new Rect(2, 1, 3, 3));
        using Mat y = yStorage.SubMat(new Rect(3, 2, 3, 3));
        using Mat z = zStorage.SubMat(new Rect(4, 1, 3, 3));
        using Mat reference = referenceStorage.SubMat(new Rect(5, 3, 3, 3));
        x.SetTo(Scalar.All(1));
        y.SetTo(Scalar.All(2));
        z.SetTo(Scalar.All(3));
        reference.SetTo(Scalar.All(10));
        using var source = new ConoscopeExportSource(new("VA60", new(1, 1), 60, 1), new(x, y, z)
        {
            PointReference = new(.2, .4), ContrastKind = ContrastReferenceKind.White, ReferenceY = reference
        });
        x.Dispose(); y.Dispose(); z.Dispose(); reference.Dispose();
        xStorage.Dispose(); yStorage.Dispose(); zStorage.Dispose(); referenceStorage.Dispose();
        Assert.Equal(new ConoscopeXyzValue(1, 2, 3), source.Context.ReadXyz(1, 1));
        Assert.Equal(ConoscopeColorimetry.CalculateContrast(2, 10, ContrastReferenceKind.White), source.Context.ReadContrast!(1, 1));
        Assert.Equal(ConoscopeColorimetry.CalculateColorDifference(1, 2, 3, .2, .4), source.Context.ReadColorDifference!(1, 1));
    }

    [Fact]
    public void PreprocessingReplacesPublishedBuffersWithoutChangingAnActiveExport()
    {
        Mat? x = new(5, 5, MatType.CV_32FC1, Scalar.All(1));
        Mat? y = new(5, 5, MatType.CV_32FC1, Scalar.All(2));
        Mat? z = new(5, 5, MatType.CV_32FC1, Scalar.All(3));
        y.Set(2, 2, 100f);
        using var source = new ConoscopeExportSource(new("VA60", new(2, 2), 60, 1), new(x, y, z) { PointReference = new(.2, .4) });
        try
        {
            var options = new ConoscopePreprocessOptions(false, .000001f, false,
                new DustRemovalOptions(DustRemovalMode.DarkSpot, 12, 1, 500, 3), new ImageFilterOptions(ImageFilterType.Gaussian, 3, 1, 1, 1, 1));
            ConoscopePreprocessPipeline.Apply(ref x, ref y, ref z, options);
            Assert.True(y!.At<float>(2, 2) < 100);
            Assert.Equal(100, source.Context.ReadXyz(2, 2).Y);
        }
        finally { x?.Dispose(); y?.Dispose(); z?.Dispose(); }
    }
}
