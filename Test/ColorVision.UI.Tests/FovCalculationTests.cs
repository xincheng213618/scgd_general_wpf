using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Services.Results.LightArea;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.FOV2;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using ST.Library.UI.NodeEditor;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class FovCalculationTests
{
    private static readonly LuminousAreaPoint[] Corners = [new(40, 30), new(260, 30), new(260, 230), new(40, 230)];

    [Fact]
    public void DefaultModeKeepsUpstreamCornersAndLegacyFieldMeaningsWithoutPixels()
    {
        Assert.Equal(FovMeasurementMode.FourCorners, new FovImageViewOptions().MeasurementMode);
        Assert.Equal(FovMeasurementMode.FourCorners, new LocalFovNode().MeasurementMode);
        Assert.NotNull(typeof(FovCalculator).GetMethod(nameof(FovCalculator.DetectAndCalculate),
            [typeof(HImage), typeof(RoiRect), typeof(double), typeof(double), typeof(double), typeof(double), typeof(IReadOnlyList<LuminousAreaPoint>)]));
        FovCalculationResult result = FovCalculator.DetectAndCalculate(default, default, 9410, 74.2, coarseCorners: Corners);
        Assert.True(result.UsedProvidedCorners);
        Assert.Equal("UpstreamCorners", result.BoundaryMode);
        Assert.Null(result.Measurement.Boundary);
        Assert.Equal(FovCalculator.PixelDistanceToDegrees(220, 9410, 74.2), result.Measurement.DirectionalHorizontalFovDegrees);
        Assert.Equal(FovCalculator.PixelDistanceToDegrees(200, 9410, 74.2), result.Measurement.DirectionalVerticalFovDegrees);
        JObject json = JObject.Parse(LocalFovResultPersistence.BuildLegacyResultJson(result.Measurement));
        Assert.Equal(8, ((JObject)json["result"]!).Count);
        Assert.Equal(result.Measurement.DirectionalHorizontalFovDegrees, json["result"]!["clolorVisionH_Fov"]!.Value<double>());
    }

    [Theory]
    [InlineData(8, 1)]
    [InlineData(16, 3)]
    [InlineData(32, 1)]
    public void CurvedModeRelocatesPixelsAndMeasuresActualCenterEdges(int depth, int channels)
    {
        using SyntheticImage image = new(depth, channels, (x, y) =>
        {
            double nx = (x - 150) / 110d;
            double ny = (y - 130) / 100d;
            return Math.Abs(nx) <= 0.75 + 0.25 * ny * ny && Math.Abs(ny) <= 0.75 + 0.25 * nx * nx;
        });
        byte[] before = image.CopyBytes();
        // Invalid upstream corners must not influence independent curved detection.
        FovCalculationResult result = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            coarseCorners: [new(double.NaN, 0)], mode: FovMeasurementMode.CurvedBoundary);
        FovBoundaryGeometry boundary = Assert.IsType<FovBoundaryGeometry>(result.Measurement.Boundary);
        Assert.Equal("CurvedBoundary", result.BoundaryMode);
        Assert.False(result.UsedProvidedCorners);
        Assert.Equal(before, image.CopyBytes());
        Assert.Empty(result.Measurement.Corners);
        Assert.True(boundary.Left.X > boundary.Contour.Min(point => point.X) + 15);
        Assert.True(boundary.Top.Y > boundary.Contour.Min(point => point.Y) + 15);
        Assert.True(result.Measurement.DirectionalHorizontalFovDegrees < result.Measurement.HorizontalFovDegrees);
        Assert.True(result.Measurement.DirectionalVerticalFovDegrees < result.Measurement.VerticalFovDegrees);
        Assert.Equal((result.Measurement.LeftDownToRightUpDegrees + result.Measurement.LeftUpToRightDownDegrees) / 2, result.Measurement.DiagonalFovDegrees);
        Assert.Equal(FovMeasurementMode.CurvedBoundary, JsonConvert.DeserializeObject<FovImageViewOptions>(
            JsonConvert.SerializeObject(new FovImageViewOptions { MeasurementMode = FovMeasurementMode.CurvedBoundary }))!.MeasurementMode);
    }

    [Fact]
    public void CurvedModeMeasuresPincushionWithCoarseSeedReentry()
    {
        const int centerX = 655, centerY = 437, halfWidth = 272, halfHeight = 144;
        using SyntheticImage image = new(8, 1, (x, y) =>
        {
            int dx = x - centerX;
            int dy = y - centerY;
            double nx = dx / (double)halfWidth;
            double ny = dy / (double)halfHeight;
            return Math.Abs(dx) <= halfWidth + 26 * ny * ny && Math.Abs(dy) <= halfHeight + 25 * nx * nx;
        }, width: 1320, height: 880);

        FovMeasurement measurement = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement;
        FovBoundaryGeometry boundary = Assert.IsType<FovBoundaryGeometry>(measurement.Boundary);
        Assert.InRange(boundary.Left.X, centerX - halfWidth - 1.5, centerX - halfWidth + 0.5);
        Assert.InRange(boundary.Right.X, centerX + halfWidth - 0.5, centerX + halfWidth + 1.5);
        Assert.InRange(boundary.Top.Y, centerY - halfHeight - 1.5, centerY - halfHeight + 0.5);
        Assert.InRange(boundary.Bottom.Y, centerY + halfHeight - 0.5, centerY + halfHeight + 1.5);
    }

    [Theory]
    [InlineData(0.4, 0.04, false)]
    [InlineData(8, 0.04, false)]
    [InlineData(13, 0.88, false)]
    [InlineData(34, 0.88, false)]
    [InlineData(4, 0.88, true)]
    public void CurvedModeTracksRotatedCornersAndBevels(double degrees, double dimFraction, bool bevel)
    {
        // The upper right tip can be much dimmer than the rest of the field.
        // The bevel has two distinct turns per quadrant, neither on a diagonal.
        const int width = 2100, height = 1428;
        const double a = 672, b = 367.5;
        (double sin, double cos) = Math.SinCos(degrees * Math.PI / 180);
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            double dx = x - width / 2, dy = y - height / 2;
            double u = (dx * cos + dy * sin) / a, v = (dy * cos - dx * sin) / b;
            double left = Math.Clamp((1 - u) / 2, 0, 1), bottom = Math.Clamp((1 + v) / 2, 0, 1);
            double light = dimFraction + (1 - dimFraction) * (0.75 * left * left + 0.25 * bottom * bottom);
            double inset = bevel
                ? Math.Min(1 - Math.Max(Math.Abs(u), Math.Abs(v)), 1 - (Math.Abs(u) - 0.77) / 0.23 - (Math.Abs(v) - 0.63) / 0.37)
                : Math.Min(1 + 0.025 * (v * v - 1) - Math.Abs(u), 1 + 0.025 * (u * u - 1) - Math.Abs(v));
            return 300 + 42000 * light * Math.Clamp(0.5 + b * inset / 4, 0, 1);
        }, width, height);

        var result = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary);
        var measurement = result.Measurement;
        var boundary = measurement.Boundary!;
        string message = FovImageViewRunner.BuildResultMessage(new FovImageViewRunResult { Calculation = result });
        if (bevel)
        {
            Assert.Contains("中心斜向", message);
            AssertCenterDiagonals(boundary);
        }
        else
        {
            Assert.Contains("轮廓折角", message);
            Assert.Empty(measurement.Corners);
            // At 34 degrees the two right tips are both below the image centre.
            var saved = LocalLuminousAreaResultPersistence.ReadBoundary(JObject.FromObject(boundary));
            Assert.NotNull(saved);
            Assert.Equal(boundary.DiagonalPoints, saved.DiagonalPoints);
            double diagonal = 2 * double.Hypot(a, b);
            foreach (double angle in new[] { measurement.LeftDownToRightUpDegrees, measurement.LeftUpToRightDownDegrees })
                Assert.InRange(angle, FovCalculator.PixelDistanceToDegrees(diagonal - 5, 9410, 74.2),
                    FovCalculator.PixelDistanceToDegrees(diagonal + 5, 9410, 74.2));
        }
        foreach (int sx in new[] { -1, 1 })
        foreach (int sy in new[] { -1, 1 })
        {
            if (bevel)
            {
                AssertTurn(0.77 * sx, sy);
                AssertTurn(sx, 0.63 * sy);
            }
            else AssertTurn(sx, sy);
        }

        void AssertTurn(double u, double v)
        {
            double x = width / 2 + u * a * cos - v * b * sin;
            double y = height / 2 + u * a * sin + v * b * cos;
            // Half the simulated four-pixel transition on either side.
            Assert.Contains(boundary.Contour, p => Math.Abs(p.X - x) <= 2 && Math.Abs(p.Y - y) <= 2);
            if (!bevel)
            {
                var point = boundary.DiagonalPoints[v < 0 ? (u < 0 ? 0 : 1) : (u < 0 ? 3 : 2)];
                Assert.Contains(point, boundary.Contour);
                Assert.InRange(double.Hypot(point.X - x, point.Y - y), 0, 3);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurvedModeRequiresAllFourBendsOnASoftSkewedFrame(bool cutTopRight)
    {
        // At an obtuse corner the short-range turn is smaller than on a rectangle.
        // Cutting just one tip must restore both centre chords.
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            double u = x - 260, v = y - 176;
            double left = Math.Clamp((1 - u / 198) / 2, 0, 1);
            double down = Math.Clamp((1 + v / 114) / 2, 0, 1);
            double light = 0.16 + 0.84 * (0.64 * left * left + 0.36 * down * down);
            double skew = u - 0.28 * v;
            double side = 198 - Math.Abs(skew), end = 114 - Math.Abs(v);
            if (cutTopRight) side = Math.Min(side, (198 - skew + 114 + v - 32) / Math.Sqrt(2));
            return 245 + 41000 * light / (1 + Math.Exp(-side / 2.4)) / (1 + Math.Exp(-end / 2.4));
        }, width: 520, height: 352);

        var boundary = MeasureCurved(image);
        if (cutTopRight)
        {
            AssertCenterDiagonals(boundary);
            return;
        }
        for (int i = 0; i < 4; i++)
        {
            double v = i < 2 ? -114 : 114;
            double x = 260 + (i is 0 or 3 ? -198 : 198) + 0.28 * v;
            var p = boundary.DiagonalPoints[i];
            Assert.InRange(double.Hypot(p.X - x, p.Y - (176 + v)), 0, 4);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurvedModeDistinguishesAGrazingDimCornerFromAnUnresolvedFade(bool fade)
    {
        // The dim top-right edge has a local step. Its two-pixel drop along
        // the grazing ray is smaller than 1% of the whole field's range.
        (double sin, double cos) = Math.SinCos(0.4 * Math.PI / 180);
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            double u = (x - 491) * cos + (y - 219) * sin;
            double v = (y - 219) * cos - (x - 491) * sin;
            double left = Math.Clamp((1 - u / 442) / 2, 0, 1);
            double down = Math.Clamp((1 + v / 170) / 2, 0, 1);
            double light = 0.055 + 0.945 * (0.64 * left * left + 0.36 * down * down);
            if (fade) light *= Math.Clamp((442 - u) / 100, 0, 1);
            double inset = Math.Min(442 - Math.Abs(u), 170 - Math.Abs(v));
            return 245 + 41000 * light / (1 + Math.Exp(-inset / 1.2));
        }, width: 982, height: 438);

        if (fade)
        {
            Assert.Throws<InvalidOperationException>(() => MeasureCurved(image));
            return;
        }
        var tip = MeasureCurved(image).DiagonalPoints[1];
        double x = 491 + 442 * cos + 170 * sin, y = 219 + 442 * sin - 170 * cos;
        Assert.InRange(double.Hypot(tip.X - x, tip.Y - y), 0, 4);
    }

    [Theory]
    [InlineData(0, 6, false)]
    [InlineData(0.04, 3.2, true)]
    [InlineData(0.055, 4, false)]
    public void CurvedModeFollowsTheDimCornerThroughBlurTextureAndStrayLight(double glow, double blur, bool textured)
    {
        using var image = CreateUnevenField(glow, blur, textured);
        foreach (var roi in new RoiRect[] { default, new(361, 283, 1500, 924) })
        {
            var boundary = MeasureCurved(image, roi);
            Assert.InRange(boundary.Left.X, 464, 468);
            Assert.InRange(boundary.Right.X, 1764, 1768);
            Assert.InRange(boundary.Top.Y, 380, 384);
            Assert.InRange(boundary.Bottom.Y, 1122, 1126);
            Assert.Contains(boundary.Contour, p => Math.Abs(p.X - 1766) <= 2 && Math.Abs(p.Y - 382) <= 2);
        }
    }

    [Fact]
    public void CurvedModeRejectsAHoleEvenWhenStrayLightKeepsItsInteriorBright()
    {
        using var image = CreateUnevenField(0.055, 4, textured: false, hole: true);
        Assert.Throws<InvalidOperationException>(() => MeasureCurved(image));
        Assert.Throws<InvalidOperationException>(() => MeasureCurved(image, new RoiRect(361, 283, 1500, 924)));
    }

    // At the top right only 3.5% of the emission remains. Stray light reaches
    // both sides of the boundary and remains visible inside a missing patch.
    private static SyntheticImage CreateUnevenField(double glow, double blur, bool textured, bool hole = false) =>
        new(16, 1, (_, _) => true, (x, y, _) =>
        {
            const double a = 650, b = 371;
            double dx = x - 1116, dy = y - 753, u = dx / a, v = dy / b;
            double left = Math.Clamp((1 - u) / 2, 0, 1), bottom = Math.Clamp((1 + v) / 2, 0, 1);
            double light = 0.035 + 0.965 * (0.68 * left * left + 0.32 * bottom * bottom);
            if (textured)
                light *= 1 + 0.13 * Math.Sin(0.123 * dx + 0.063 * dy) + 0.095 * Math.Cos(0.14 * dx - 0.157 * dy);
            double background = glow * Math.Exp(-Math.Pow(u - 0.81, 2) / 0.65 - Math.Pow(v + 0.6, 2) / 1.7);
            double inset = Math.Min(a - Math.Abs(dx), b - Math.Abs(dy));
            if (hole) inset = Math.Min(inset, double.Hypot(dx - 0.72 * a, dy + 0.65 * b) - 54);
            return 100 + 41000 * (background + light / (1 + Math.Exp(-1.7 * inset / blur)));
        }, width: 2232, height: 1507);

    [Theory]
    [InlineData("circle")]
    [InlineData("ellipse")]
    [InlineData("polygon")]
    [InlineData("pentagon")]
    public void ContourModeMeasuresNonQuadrilateralWithoutInventingCorners(string shape)
    {
        using SyntheticImage image = new(8, 1, (x, y) => shape switch
        {
            "circle" => Math.Pow(x - 150, 2) + Math.Pow(y - 130, 2) <= 80 * 80,
            "ellipse" => Math.Pow((x - 150) / 100d, 2) + Math.Pow((y - 130) / 60d, 2) <= 1,
            "pentagon" => Math.Abs(x - 150) <= 100 && y >= 30 + 0.42 * Math.Abs(x - 150) && y <= 210,
            _ => Math.Abs(x - 150) <= 95 && Math.Abs(y - 130) <= 70 && Math.Abs(x - 150) + Math.Abs(y - 130) <= 135
        });
        FovMeasurement m = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, mode: FovMeasurementMode.CurvedBoundary).Measurement;
        Assert.Empty(m.Corners);
        Assert.NotNull(m.Boundary);
        AssertCenterDiagonals(m.Boundary);
        Assert.True(m.DirectionalHorizontalFovDegrees > 0 && m.DirectionalVerticalFovDegrees > 0 && m.DiagonalFovDegrees > 0);
        if (shape == "circle")
        {
            // Its diagonal is a diameter, not the diagonal of an enclosing square.
            Assert.True(m.DiagonalFovDegrees < FovCalculator.PixelDistanceToDegrees(200, 9410, 74.2));
        }
    }

    private static void AssertCenterDiagonals(FovBoundaryGeometry boundary)
    {
        double width = boundary.Contour.Max(p => p.X) - boundary.Contour.Min(p => p.X);
        double height = boundary.Contour.Max(p => p.Y) - boundary.Contour.Min(p => p.Y);
        for (int i = 0; i < 4; i++)
        {
            var point = boundary.DiagonalPoints[i];
            double slope = (point.Y - boundary.Center.Y) / (point.X - boundary.Center.X);
            Assert.Equal((i % 2 == 0 ? 1 : -1) * height / width, slope, 8);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LuminousContourReturnsAnEnclosingQuadrilateralInImageCoordinates(bool ellipse)
    {
        using SyntheticImage image = new(16, 3, (x, y) =>
        {
            double nx = (x - 155) / 95d;
            double ny = (y - 135) / 85d;
            return ellipse ? nx * nx + ny * ny <= 1
                : Math.Abs(nx) <= 0.75 + 0.25 * ny * ny && Math.Abs(ny) <= 0.75 + 0.25 * nx * nx;
        });
        RoiRect roi = new(25, 30, 260, 215);
        var result = LuminousAreaNative.DetectCurvedBoundary(image.Image, roi);

        Assert.True(result.HasValidContour, result.Diagnostic);
        Assert.Empty(result.Corners);
        Assert.InRange(result.ContourCenter!.Value.X, 154, 156);
        Assert.InRange(result.ContourCenter!.Value.Y, 134, 136);
        var quad = result.EnclosingQuadrilateral;
        Assert.True(LuminousAreaResultParser.TryValidateOrderedCorners(quad, out string error), error);
        for (int index = 0; index < quad.Count; index++)
        {
            var a = quad[index];
            var b = quad[(index + 1) % quad.Count];
            Assert.All(result.Contour, point =>
                Assert.True((b.X - a.X) * (point.Y - a.Y) - (b.Y - a.Y) * (point.X - a.X) >= -1e-6));
        }
    }

    [Fact]
    public void EnclosingQuadrilateralStaysInFrameForAnAsymmetricClippedContour()
    {
        LuminousAreaPoint[] contour = [new(27, 35), new(49, 2), new(142, 25), new(169, 91), new(150, 119), new(70, 119), new(25, 100)];
        var quad = LuminousAreaEnclosingQuadrilateral.Calculate(contour, new RoiRect(0, 0, 200, 120));

        Assert.True(LuminousAreaResultParser.TryValidateOrderedCorners(quad, out string error), error);
        Assert.All(quad, point =>
        {
            Assert.InRange(point.X, 0, 199);
            Assert.InRange(point.Y, 0, 119);
        });
        Assert.Equal(119, quad.Max(point => point.Y));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void CurvedModeSeparatesDimFieldFromThinAnnotationsAndDetachedRing(int channels, bool hasHole)
    {
        using SyntheticImage image = new(8, channels, InField, (x, y, channel) =>
        {
            bool ring = x >= 50 && x <= 250 && y >= 40 && y <= 220
                && (x <= 52 || x >= 248 || y <= 42 || y >= 218);
            double value = InField(x, y) ? 24 + 176 * Math.Sqrt((x - 60) / 180d) : ring ? 120 : 10;
            if (x == 85 && y >= 35 && y <= 225 || y == 100 && x >= 45 && x <= 255)
                value = channels == 1 ? 85 : channel == 2 ? 255 : 0;
            return hasHole && x >= 205 && x <= 220 && y >= 115 && y <= 145 ? 10 : value;
        });
        byte[] before = image.CopyBytes();
        if (hasHole)
        {
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary));
            Assert.Contains("孔洞", error.Message);
        }
        else
        {
            FovCalculationResult result = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary);
            FovBoundaryGeometry boundary = result.Measurement.Boundary!;
            Assert.True(result.Detection!.Confidence >= 0.25);
            // The sharp field edge lies between these adjacent pixel centres;
            // the brighter detached ring is ten pixels farther out.
            Assert.InRange(boundary.Left.X, 59, 60);
            Assert.InRange(boundary.Right.X, 240, 241);
            Assert.InRange(boundary.Top.Y, 49, 50);
            Assert.InRange(boundary.Bottom.Y, 210, 211);
            Assert.All(boundary.Contour, point =>
            {
                // Across the whole contour, follow the field rather than the
                // detached ring. A spatial median does not promise subpixel
                // accuracy where a stroke crosses the edge.
                Assert.True(DistanceToEdge(point, 60, 50, 240, 210) < DistanceToEdge(point, 50, 40, 250, 220));
            });
        }
        Assert.Equal(before, image.CopyBytes());

        static bool InField(int x, int y) => x >= 60 && x <= 240 && y >= 50 && y <= 210;

        static double DistanceToEdge(LuminousAreaPoint point, double left, double top, double right, double bottom)
        {
            double dx = Math.Max(Math.Max(left - point.X, point.X - right), 0);
            double dy = Math.Max(Math.Max(top - point.Y, point.Y - bottom), 0);
            return dx > 0 || dy > 0 ? Math.Sqrt(dx * dx + dy * dy)
                : Math.Min(Math.Min(point.X - left, right - point.X), Math.Min(point.Y - top, bottom - point.Y));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurvedModeKeepsNoisyBackgroundOutsideTheSeed(bool unevenField)
    {
        using SyntheticImage image = new(32, 1, InField,
            (x, y, _) => !InField(x, y) ? 10 + ((x * 17 + y * 31) % 11 - 5) / 10d
                : !unevenField || x >= 205 && y <= 85 ? 200 : x <= 100 ? 15 : 24);
        FovBoundaryGeometry boundary = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        Assert.InRange(boundary.Left.X, 59, 60);
        Assert.InRange(boundary.Right.X, 240, 241);
        Assert.InRange(boundary.Top.Y, 49, 50);
        Assert.InRange(boundary.Bottom.Y, 210, 211);

        static bool InField(int x, int y) => x >= 60 && x <= 240 && y >= 50 && y <= 210;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(double.NaN)]
    public void CurvedModeFollowsOuterGradientPastAnIsolatedInteriorShadow(double unusedMinimumConfidence)
    {
        using SyntheticImage cleanImage = CreateShadowedCircularField(shadowHalfHeight: 0);
        using SyntheticImage shadowedImage = CreateShadowedCircularField(shadowHalfHeight: 2);
        FovBoundaryGeometry clean = FovCalculator.DetectAndCalculate(cleanImage.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        FovCalculationResult result = FovCalculator.DetectAndCalculate(shadowedImage.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary);
        FovBoundaryGeometry measured = result.Measurement.Boundary!;
        Assert.InRange(result.Detection!.Confidence!.Value, 0.25, 1);
        Assert.InRange(measured.Right.X, clean.Right.X - 2, clean.Right.X + 2);
        LuminousAreaPoint[] nearRight = measured.Contour.Where(point => point.X > clean.Center.X && Math.Abs(point.Y - clean.Center.Y) < 4).ToArray();
        Assert.Contains(nearRight, point => Math.Abs(point.Y - clean.Center.Y) < 1);
        Assert.All(nearRight, point => Assert.InRange(point.X, clean.Right.X - 2, clean.Right.X + 2));

        FovCalculationResult compatibility = FovCalculator.DetectAndCalculate(shadowedImage.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary, minimumConfidence: unusedMinimumConfidence);
        Assert.Equal(result.Detection.Confidence, compatibility.Detection!.Confidence);
        Assert.Equal(measured.Right, compatibility.Measurement.Boundary!.Right);
        Assert.Equal(measured.Contour, compatibility.Measurement.Boundary.Contour);
    }

    [Fact]
    public void CurvedModeFollowsOuterGradientPastAWideInteriorShadow()
    {
        // The wider attenuation affects adjacent measured rays on both sides of 0°.
        using SyntheticImage cleanImage = CreateShadowedCircularField(shadowHalfHeight: 0);
        using SyntheticImage shadowedImage = CreateShadowedCircularField(shadowHalfHeight: 20);
        FovBoundaryGeometry clean = FovCalculator.DetectAndCalculate(cleanImage.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        FovBoundaryGeometry measured = FovCalculator.DetectAndCalculate(shadowedImage.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;

        // The shadow's sharp inner step is well inside the actual outer gradient.
        Assert.InRange(measured.Right.X, clean.Right.X - 2, clean.Right.X + 2);
        Assert.All(measured.Contour.Where(point => point.X > clean.Center.X && Math.Abs(point.Y - clean.Center.Y) < 24),
            point => Assert.InRange(point.X, clean.Right.X - 2, clean.Right.X + 2));
    }

    [Fact]
    public void CurvedModeKeepsTheMeasuredDiagonalPastALocalShadow()
    {
        // The diagonal crosses a narrow shadow between two contour rays.
        // Its inner transition has appreciable contrast but light continues beyond it.
        LuminousAreaPoint clean = Measure(0);
        LuminousAreaPoint shadowed = Measure(16);
        Assert.InRange(shadowed.X, clean.X - 2, clean.X + 2);
        Assert.InRange(shadowed.Y, clean.Y - 2, clean.Y + 2);

        static LuminousAreaPoint Measure(int shadow)
        {
            const double a = 476, b = 448;
            double diagonal = Math.Sqrt(a * a + b * b);
            using SyntheticImage image = new(32, 1, (_, _) => true, (x, y, _) =>
            {
                double dx = x - 500, dy = y - 500;
                double inset = a - Math.Sqrt(dx * dx + Math.Pow(dy * a / b, 2));
                double light = Math.Clamp(inset * 2.5, 0, 180);
                if (dx > 0 && Math.Abs(a * dy - b * dx) <= 1.7 * diagonal && inset is > 17 and < 30)
                    light -= shadow * Math.Min(1, (inset - 17) / 10);
                return light;
            }, width: 1001, height: 1001);
            return FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
                FovMeasurementMode.CurvedBoundary).Measurement.Boundary!.DiagonalPoints[2];
        }
    }

    [Theory]
    [InlineData(24, true)]
    [InlineData(16, false)]
    public void CurvedModeRequiresMeasuredEdgesAroundAnIsolatedDimRay(int edgeLight, bool resolved)
    {
        // A circle with a broad, quantized transition in its lower-right sector.
        // A whole unresolved arc cannot be filled from neighboring rays.
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, y, _) =>
        {
            int dx = x - 1050, dy = y - 600;
            double inset = 460 - Math.Sqrt(dx * dx + dy * dy);
            double sector = dx >= 0 && dy >= 0 ? Math.Exp(-Math.Pow((Math.Atan2(dy, dx) - 0.5) / 0.12, 4)) : 0;
            double amplitude = 1 - sector * (1 - edgeLight / 120.0) * (1 - Math.Clamp((inset - 42) / 390, 0, 1));
            double profile = Math.Clamp(inset / (12 + 33 * sector), -1, 1);
            return 1 + 60 * amplitude * (1 + Math.Sin(profile * Math.PI / 2));
        }, width: 2101, height: 1201);

        if (!resolved)
        {
            Assert.Throws<InvalidOperationException>(() => Measure());
            return;
        }

        FovBoundaryGeometry boundary = Measure();
        Assert.All(boundary.Contour, point =>
        {
            double radius = Math.Sqrt(Math.Pow(point.X - 1050, 2) + Math.Pow(point.Y - 600, 2));
            Assert.InRange(radius, 440, 480);
        });
        Assert.InRange(boundary.Right.X - boundary.Left.X, 914, 926);
        Assert.InRange(boundary.Bottom.Y - boundary.Top.Y, 914, 926);

        FovBoundaryGeometry Measure() => FovCalculator.DetectAndCalculate(
            image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
    }

    [Theory]
    [InlineData(0.125, false)]
    [InlineData(0.25, true)]
    public void CurvedModeRejectsCompetingTransitionsWithinAnUnresolvedArc(double edgeRatio, bool resolved)
    {
        // The same 390 px circle has a long, dim lower-right arc. At the
        // lower signal level quantization creates a false inner edge near 295 px.
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, y, _) =>
        {
            int dx = x - 2050, dy = y - 560;
            if (Math.Abs(dx) > 560) return 3;
            double inset = 390 - Math.Sqrt(dx * dx + dy * dy);
            double sector = dx >= 0 && dy >= 0 ? Math.Exp(-Math.Pow((Math.Atan2(dy, dx) - Math.PI / 4) / 0.32, 4)) : 0;
            double amplitude = 1 - (1 - edgeRatio) * sector * (1 - Math.Clamp((inset - 80) / 280, 0, 1));
            double profile = Math.Clamp(inset / (15 + 75 * sector), -1, 1);
            return 3 + 90 * amplitude * (0.5 + 0.5 * Math.Sin(profile * Math.PI / 2));
        }, width: 4101, height: 1121);

        if (!resolved)
        {
            Assert.Throws<InvalidOperationException>(() => Measure());
            return;
        }

        LuminousAreaPoint point = Measure().DiagonalPoints[2];
        double radius = Math.Sqrt(Math.Pow(point.X - 2050, 2) + Math.Pow(point.Y - 560, 2));
        Assert.InRange(radius, 370, 410);

        FovBoundaryGeometry Measure() => FovCalculator.DetectAndCalculate(
            image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
    }

    [Fact]
    public void CurvedModeReportsLowContrastAndMeasuresTheVisibleEdge()
    {
        const int centerX = 328, centerY = 324, edgeRadius = 240;
        using SyntheticImage image = new(32, 1, (_, _) => true, (x, y, _) =>
        {
            int dx = x - centerX;
            int dy = y - centerY;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            double blend = Math.Exp(-Math.Pow(Math.Atan2(dy, dx) / 0.34, 4));
            // The slowly fading glare outside the right edge reduces the measured
            // contrast, but the light-to-dark step at the circle is still visible.
            return radius <= edgeRadius
                ? 180 - (180 - 42) * blend * Math.Clamp((radius - 75) / 130, 0, 1)
                : 42 * 0.88 * blend * Math.Clamp(1 - (radius - edgeRadius) / 55, 0, 1);
        }, width: 656, height: 648);

        FovCalculationResult result = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary);
        Assert.InRange(result.Detection!.Confidence!.Value, 0.1, 0.24);
        FovBoundaryGeometry boundary = result.Measurement.Boundary!;
        Assert.InRange(boundary.Right.X, centerX + edgeRadius - 2, centerX + edgeRadius + 1);
        Assert.All(boundary.Contour.Where(point => point.X > centerX && Math.Abs(point.Y - centerY) < 40),
            point => Assert.InRange(point.X, centerX + edgeRadius - 5, centerX + edgeRadius + 1));
    }

    [Fact]
    public void CurvedModeRejectsALinearFadeEvenWhenEachLocalDropClearsTheFloor()
    {
        // The last 161 pixels decline at a constant rate. A four-pixel
        // difference exceeds 1% almost everywhere, without a unique peak.
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            if (x < 324 || Math.Abs(y - 600) > 315) return 250;
            return 250 + 42000 * Math.Clamp((1476 - x) / (576 * 0.28), 0, 1);
        }, width: 1800, height: 1200);

        Assert.Throws<InvalidOperationException>(() => MeasureCurved(image));
    }

    [Fact]
    public void CurvedModeStillRejectsAnArcWithoutALocatableEdge()
    {
        using SyntheticImage image = new(32, 1, (_, _) => true, (x, y, _) =>
        {
            int dx = x - 328;
            int dy = y - 324;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            double direction = Math.Atan2(dy, dx);
            // The field fades gradually across a right-hand sector without a
            // resolved local edge, while the rest of the boundary is visible.
            double fadeWidth = 90 + 155 * Math.Exp(-Math.Pow(direction / 0.16, 4));
            return 180 * Math.Clamp((300 - radius) / fadeWidth, 0, 1);
        }, width: 656, height: 648);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(
            image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary, minimumConfidence: 0));
        Assert.Contains("缺失、裁切或低对比边界", error.Message);
    }

    [Theory]
    [InlineData(false, "曲边模式要求连续填充图案，当前轮廓含孔洞或同一方向的多段边界。")]
    [InlineData(true, "曲边发光区存在缺失、裁切或低对比边界。")]
    public void CurvedModeLargeSixteenBitImageReportsTheFirstRayFailure(bool fadeRightEdge, string expectedMessage)
    {
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            int dx = x - 328;
            int dy = y - 324;
            // An open notch causes a later ray to re-enter the same component.
            if (dx <= 30 && Math.Abs(dy - 155) <= 8) return 0;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            double direction = Math.Atan2(dy, dx);
            double fadeWidth = fadeRightEdge ? 90 + 155 * Math.Exp(-Math.Pow(direction / 0.16, 4)) : 90;
            return 36000 * Math.Clamp((300 - radius) / fadeWidth, 0, 1);
        }, width: 656, height: 648);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(
            image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary));
        Assert.Equal(expectedMessage, error.Message);
    }

    [Fact]
    public void CurvedModeConfidenceIgnoresAnIsolatedWeakRayAtTheContourSeam()
    {
        double? confidence = FovCurvedBoundaryDetector.CalculateContourConfidence([0.19, 0.83, 0.92, 0.72]);
        Assert.Equal<double?>(0.72, confidence);
    }

    [Fact]
    public void CurvedModeConfidenceRetainsAdjacentWeakRaysAcrossTheContourSeam()
    {
        double? confidence = FovCurvedBoundaryDetector.CalculateContourConfidence([0.19, 0.83, 0.92, 0.21]);
        Assert.Equal<double?>(0.21, confidence);
    }

    [Fact]
    public void CurvedModeConfidenceDoesNotBridgeAFrameEdgeClosure()
    {
        double? confidence = FovCurvedBoundaryDetector.CalculateContourConfidence([0.19, null, 0.92, 0.72]);
        Assert.Equal<double?>(0.19, confidence);
    }

    [Fact]
    public void CurvedModeConfidenceRequiresAMeasuredRay()
    {
        Assert.Null(FovCurvedBoundaryDetector.CalculateContourConfidence([null, null, null, null]));
    }

    [Fact]
    public void CurvedModeRejectsResolvableHoleBetweenContourRays()
    {
        double angle = 20.25 * Math.PI / 180;
        double holeX = 500 + 360 * Math.Cos(angle);
        double holeY = 420 + 360 * Math.Sin(angle);
        using SyntheticImage image = new(8, 1, (x, y) => x >= 90 && x <= 910 && y >= 80 && y <= 760
            && !(Math.Abs(x - holeX) <= 2 && Math.Abs(y - holeY) <= 2), width: 1000, height: 840);
        // The spatial median leaves a 2x2 dark seed island, which fits between
        // the fixed angular rays. Topology must be checked across the seed grid.
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary));
        Assert.Contains("孔洞", error.Message);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(4, 1)]
    [InlineData(1, 4)]
    public void CurvedModeUsesAvailableBackgroundNearRoiEdge(int margin, int side)
    {
        int left = side == 1 ? margin : 60;
        int right = side == 2 ? 299 - margin : 240;
        int top = side == 3 ? margin : 50;
        int bottom = side == 4 ? 259 - margin : 210;
        using SyntheticImage image = new(8, 1, (x, y) => x >= left && x <= right && y >= top && y <= bottom);
        FovBoundaryGeometry boundary = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        Assert.InRange(boundary.Left.X, left - 1, left);
        Assert.InRange(boundary.Right.X, right, right + 1);
        Assert.InRange(boundary.Top.Y, top - 1, top);
        Assert.InRange(boundary.Bottom.Y, bottom, bottom + 1);
    }

    [Fact]
    public void ContourFlowInputUsesSourceImageAndNeverLoadsUpstreamCorners()
    {
        FovTestServices services = new();
        LocalFovNode node = new(services);
        CVStartCFC action = new();
        var endpoint = new MySqlConnectedEndpoint(_ => true, () => throw new NotSupportedException());
        action.MasterValue(null!, 10, (int)ViewResultAlgType.FindLightArea);
        LocalFovInputContext input = node.ResolveInput(action, FovMeasurementMode.CurvedBoundary, endpoint);
        Assert.Null(input.Corners);
        Assert.Equal(5, input.SourceMasterId);
        Assert.Equal(10, input.LightAreaMasterId);
        Assert.Equal(0, services.CornerReads);
        Assert.Throws<InvalidOperationException>(() => node.ResolveInput(action, FovMeasurementMode.FourCorners, endpoint));
        Assert.Equal(1, services.CornerReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContourFlowReusesUpstreamMeasurementWithoutReadingPixelsOrEnclosingCorners(bool tilted)
    {
        using SyntheticImage image = new(8, 1, (x, y) => tilted
            ? Math.Abs(x - 150 + 0.1 * (y - 130)) <= 100 && Math.Abs(y - 130 - 0.1 * (x - 150)) <= 60
            : Math.Pow(x - 150, 2) + Math.Pow(y - 130, 2) <= 80 * 80);
        var upstream = LuminousAreaNative.DetectCurvedBoundary(image.Image, default);
        Assert.True(upstream.HasValidContour, upstream.Diagnostic);
        var direct = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary);
        Guid frameId = Guid.NewGuid();
        var services = new FovTestServices
        {
            AlgorithmResult = new AlgResultMasterModel
            {
                ImgFileType = ViewResultAlgType.FindLightArea,
                version = LocalLuminousAreaResultPersistence.ContourResultVersion,
                ResultCode = 0,
                Params = JsonConvert.SerializeObject(new
                {
                    Boundary = upstream.BoundaryGeometry,
                    upstream.EnclosingQuadrilateral,
                    upstream.Confidence,
                    FrameId = frameId.ToString("N"),
                    SourceMasterId = 5
                })
            }
        };
        LocalFovNode node = new(services) { MeasurementMode = FovMeasurementMode.CurvedBoundary };
        CVStartCFC action = new("contour-source");
        using var resources = action.RuntimeResources;
        var endpoint = new MySqlConnectedEndpoint(_ => true, () => throw new NotSupportedException());
        new FlowMeasurementBatch(action.SerialNumber, 1, string.Empty, Stopwatch.GetTimestamp(), endpoint).Bind(resources);
        action.MasterValue(null!, 10, (int)ViewResultAlgType.FindLightArea);

        LocalFovNodeResultData result = node.ExecuteSynchronously(action);

        Assert.Equal(0, services.CornerReads);
        Assert.Null(services.ReceivedMinimumConfidence);
        Assert.Equal(5, result.SourceMasterId);
        Assert.Equal(10, result.LightAreaMasterId);
        Assert.Empty(result.Calculation.Measurement.Corners);
        Assert.Equal(upstream.Contour, result.Calculation.Measurement.Boundary!.Contour);
        JObject parameters = JObject.FromObject(services.Persisted!.Parameters);
        var expected = direct.Measurement;
        Assert.Equal(tilted, result.Calculation.UsedContourCorners);
        Assert.Equal(expected.Boundary!.DiagonalPoints, result.Calculation.Measurement.Boundary.DiagonalPoints);
        Assert.Equal(expected.Boundary.DiagonalPoints, parameters["Boundary"]!["DiagonalPoints"]!.ToObject<LuminousAreaPoint[]>());
        var legacy = JObject.Parse(LocalFovResultPersistence.BuildLegacyResultJson(result.Calculation.Measurement))["result"]!;
        Assert.Equal(expected.DiagonalFovDegrees, legacy.Value<double>("D_Fov"));
        Assert.Equal(expected.LeftDownToRightUpDegrees, legacy.Value<double>("leftDownToRightUp"));
        Assert.Equal(expected.LeftUpToRightDownDegrees, legacy.Value<double>("leftUpToRightDown"));
        Assert.True(parameters["Localization"]!.Value<bool>("UsedUpstreamContour"));
        Assert.Equal(frameId.ToString("N"), parameters.Value<string>("FrameId"));
        Assert.Throws<InvalidOperationException>(() => node.ResolveInput(action, FovMeasurementMode.FourCorners, endpoint));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(false, 0)]
    [InlineData(false, -1)]
    public void DirectCameraResultUsesTheImageNamedByNodeFinished(bool replacesLocalFrame, int? memoryOnlyId)
    {
        string directory = Directory.CreateTempSubdirectory("cv-fov-camera-source-").FullName;
        string dbPath = Path.Combine(directory, "results.db");
        string localPath = Path.Combine(directory, "previous.png");
        string remotePath = Path.Combine(directory, "camera.png");
        string resultsDirectory = Path.Combine(directory, "fov");
        try
        {
            StaTest.Run(() =>
            {
                WriteImage(localPath, 60);
                WriteImage(remotePath, 100);
                var endpoint = new MySqlConnectedEndpoint(_ => true, () => new SqlSugarClient(new ConnectionConfig
                {
                    ConnectionString = $"Data Source={dbPath};Pooling=False", DbType = DbType.Sqlite,
                    IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                }));
                var original = new CVStartCFC("fov-new-camera-frame");
                using var resources = original.RuntimeResources;
                using var db = endpoint.CreateDbClient();
                db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(MeasureResultImgModel), typeof(AlgResultMasterModel), typeof(DetailCommonModel));
                var batch = new MeasureBatchModel { Code = original.SerialNumber, Name = original.SerialNumber };
                FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
                int localId = InsertImage(localPath);
                int remoteId = InsertImage(remotePath);

                LocalFlowFrame local = LocalFrameFileService.Load(localPath);
                local.MasterId = memoryOnlyId ?? localId;
                original.SetCurrentFrame(local);
                original.MasterValue(null!, local.MasterId, (int)CVCommCore.CVResultType.Camera_Img);
                int selectedId = replacesLocalFrame ? remoteId : local.MasterId;
                var cameraResult = new CVStartCFC(original);
                new CVTransAction(cameraResult).NodeFinished("Camera", JObject.FromObject(new
                {
                    MasterId = selectedId, MasterResultType = (int)CVCommCore.CVResultType.Camera_Img,
                }));
                Assert.Equal(selectedId, cameraResult.Data["MasterId"]);
                if (!replacesLocalFrame)
                    File.Delete(localPath);

                var node = new LocalFovNode(new LocalFovNodeServices(resultsDirectory)) { MeasurementMode = FovMeasurementMode.CurvedBoundary };
                LocalFovNodeResultData result = node.ExecuteSynchronously(cameraResult);

                string expectedPath = replacesLocalFrame ? remotePath : localPath;
                double expectedWidth = replacesLocalFrame ? 200 : 120;
                Assert.Equal(expectedPath, result.ImageFilePath);
                Assert.Equal(selectedId, result.SourceMasterId);
                var boundary = Assert.IsType<FovBoundaryGeometry>(result.Calculation.Measurement.Boundary);
                Assert.InRange(boundary.Right.X - boundary.Left.X, expectedWidth - 2, expectedWidth + 2);
                AlgResultMasterModel persisted = Assert.Single(db.Queryable<AlgResultMasterModel>().ToList());
                Assert.Equal(expectedPath, persisted.ImgFile);
                Assert.Equal(selectedId, JObject.Parse(persisted.Params!).Value<int>("SourceMasterId"));

                int InsertImage(string path) => db.Insertable(new MeasureResultImgModel
                {
                    BatchId = batch.Id, FileUrl = path, RawFile = Path.GetFileName(path), CreateDate = DateTime.Now,
                }).ExecuteReturnIdentity();
            });
        }
        finally
        {
            if (Directory.Exists(resultsDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(resultsDirectory)) File.Delete(file);
                Directory.Delete(resultsDirectory);
            }
            File.Delete(localPath);
            File.Delete(remotePath);
            File.Delete(dbPath);
            Directory.Delete(directory);
        }

        static void WriteImage(string path, int halfWidth)
        {
            const int width = 300, height = 260;
            byte[] pixels = new byte[width * height];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                double nx = (x - 150d) / halfWidth;
                double ny = (y - 130d) / 70;
                pixels[y * width + x] = nx * nx + ny * ny <= 1 ? (byte)200 : (byte)10;
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(path);
            encoder.Save(output);
        }
    }

    [Fact]
    public void FlowMinimumConfidenceRoundTripsAndReachesCalculation()
    {
        const double configuredConfidence = 0.72;
        LocalFovNode original = new();
        original.Create();
        Assert.Equal(0.25, original.MinimumConfidence);
        Assert.False(TypeDescriptor.GetProperties(original)[nameof(LocalFovNode.MinimumConfidence)]!.IsBrowsable);
        original.MinimumConfidence = -1;
        Assert.Equal(0, original.MinimumConfidence);
        original.MinimumConfidence = 2;
        Assert.Equal(1, original.MinimumConfidence);
        original.MinimumConfidence = double.NaN;
        Assert.Equal(0.25, original.MinimumConfidence);
        original.MinimumConfidence = configuredConfidence;

        STNodeSavedState state = STNodeSavedState.Parse(original.GetSaveData());
        FovTestServices services = new(Corners);
        LocalFovNode restored = new(services);
        restored.Create();
        restored.OnLoadNode(state.Properties);
        Assert.Equal(configuredConfidence, restored.MinimumConfidence);

        CVStartCFC action = new("fov-minimum-confidence");
        using var resources = action.RuntimeResources;
        MySqlConnectedEndpoint endpoint = new(_ => true, () => throw new NotSupportedException());
        new FlowMeasurementBatch(action.SerialNumber, 1, string.Empty, Stopwatch.GetTimestamp(), endpoint).Bind(resources);
        action.MasterValue(null!, 10, (int)ViewResultAlgType.FindLightArea);
        Assert.True(restored.ExecuteSynchronously(action).Calculation.UsedProvidedCorners);
        Assert.Equal<double?>(configuredConfidence, services.ReceivedMinimumConfidence);
    }

    [Theory]
    [InlineData("source ID")]
    [InlineData("legacy path")]
    [InlineData("calculation failure")]
    [InlineData("detail failure")]
    public void FovReadsInputsAndPersistsCalculationOutcome(string scenario)
    {
        string folder = Directory.CreateTempSubdirectory("cv-fov-database-").FullName;
        string databasePath = Path.Combine(folder, "fov.db");
        string imagePath = Path.Combine(folder, "image.png");
        string legacyPath = Path.Combine(folder, "legacy-image.raw");
        string resultDirectory = Path.Combine(folder, "results");
        var endpoint = new MySqlConnectedEndpoint(_ => true, Open);
        var action = new CVStartCFC("shared-fov-batch");
        using var resources = action.RuntimeResources;
        try
        {
            File.WriteAllBytes(imagePath, []);
            var originalCorners = scenario == "calculation failure" ? Corners.Reverse().ToArray() : Corners;
            var source = Seed(originalCorners, scenario == "legacy path");
            action.MasterValue(null!, source.AreaId, (int)ViewResultAlgType.FindLightArea);

            const double configuredConfidence = 0.61;
            var node = new LocalFovNode(new LocalFovNodeServices(resultDirectory)) { MinimumConfidence = configuredConfidence };
            ResultMessage? received = null;
            using IDisposable subscription = ResultMessageBus.Default.Subscribe(message =>
            {
                if (message.SerialNumber == action.SerialNumber) received = message;
            });
            if (scenario == "detail failure")
            {
                using (var db = endpoint.CreateDbClient())
                    db.Ado.ExecuteCommand("CREATE TRIGGER reject_fov_detail BEFORE INSERT ON t_scgd_algorithm_result_detail_common "
                        + "BEGIN SELECT RAISE(ABORT, 'rejected FOV detail in fixture'); END;");
                Exception error = Assert.ThrowsAny<Exception>(() => node.ExecuteSynchronously(action));
                Assert.Contains("rejected FOV detail in fixture", error.ToString());
                Assert.Null(received);
                Assert.Empty(Directory.EnumerateFiles(resultDirectory));
            }
            else if (scenario == "calculation failure")
            {
                InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => node.ExecuteSynchronously(action));
                Assert.IsType<ArgumentException>(error.InnerException);
                Assert.False(Directory.Exists(resultDirectory));
            }
            else
            {
                LocalFovNodeResultData result = node.ExecuteSynchronously(action);
                Assert.Equal(source.ImageId, result.SourceMasterId);
                Assert.Equal(source.AreaId, result.LightAreaMasterId);
                Assert.Equal(imagePath, result.ImageFilePath);
                Assert.Equal(Corners, result.Calculation.Measurement.Corners);
                Assert.True(File.Exists(result.ResultFilePath));
            }

            using var resultDb = endpoint.CreateDbClient();
            var masters = resultDb.Queryable<AlgResultMasterModel>().Where(row => row.ImgFileType == ViewResultAlgType.FOV).ToList();
            if (scenario == "detail failure")
            {
                Assert.Empty(masters);
                Assert.Empty(resultDb.Queryable<DetailCommonModel>().ToList());
                return;
            }

            var master = Assert.Single(masters);
            Assert.Equal(source.BatchId, master.BatchId);
            Assert.Equal(imagePath, master.ImgFile);
            JObject parameters = JObject.Parse(master.Params!);
            Assert.Equal(source.ImageId, parameters.Value<int>("SourceMasterId"));
            Assert.Equal(configuredConfidence, parameters.Value<double>("MinimumConfidence"));
            Assert.NotNull(received);
            Assert.Equal(master.Id, received.Data.MasterId);
            Assert.Equal((int)ViewResultAlgType.FOV, received.Data.MasterResultType);
            if (scenario == "calculation failure")
            {
                Assert.Equal(LocalFovNode.CalculationFailureResultCode, master.ResultCode);
                Assert.Contains("FOV coarse corners are invalid", master.Result);
                Assert.Equal(master.Result, parameters.Value<string>("FailureReason"));
                Assert.Empty(resultDb.Queryable<DetailCommonModel>().ToList());
            }
            else
            {
                Assert.Equal(0, master.ResultCode);
                var detail = Assert.Single(resultDb.Queryable<DetailCommonModel>().ToList());
                Assert.Equal(master.Id, detail.PId);
                string resultFile = JObject.Parse(detail.ResultJson).Value<string>("ResultFileName")!;
                Assert.Equal(Assert.Single(Directory.EnumerateFiles(resultDirectory)), resultFile);
                Assert.Equal("Success", JObject.Parse(File.ReadAllText(resultFile))["result"]?.Value<string>("message"));
            }
        }
        finally
        {
            if (Directory.Exists(resultDirectory))
            {
                foreach (string resultFile in Directory.EnumerateFiles(resultDirectory))
                    File.Delete(resultFile);
                Directory.Delete(resultDirectory);
            }
            File.Delete(imagePath);
            File.Delete(databasePath);
            Directory.Delete(folder);
        }

        (int BatchId, int ImageId, int AreaId) Seed(LuminousAreaPoint[] corners, bool lookupByPath)
        {
            using var db = endpoint.CreateDbClient();
            db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(MeasureResultImgModel), typeof(AlgResultMasterModel),
                typeof(AlgResultLightAreaModel), typeof(DetailCommonModel));
            var batch = new MeasureBatchModel { Name = action.SerialNumber, Code = action.SerialNumber };
            FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
            int imageId = db.Insertable(new MeasureResultImgModel
            {
                BatchId = batch.Id, FileUrl = imagePath, RawFile = Path.GetFileName(legacyPath), CreateDate = DateTime.Now
            }).ExecuteReturnIdentity();
            int areaId = db.Insertable(new AlgResultMasterModel
            {
                BatchId = batch.Id, ImgFileType = ViewResultAlgType.FindLightArea, ImgFile = legacyPath, CreateDate = DateTime.Now,
                Params = lookupByPath ? null : JsonConvert.SerializeObject(new { SourceMasterId = imageId })
            }).ExecuteReturnIdentity();
            db.Insertable(corners.Select(point => new AlgResultLightAreaModel
            {
                Pid = areaId, PosX = (float)point.X, PosY = (float)point.Y
            }).ToList()).ExecuteCommand();
            return (batch.Id, imageId, areaId);
        }

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath};Pooling=False", DbType = DbType.Sqlite,
            IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
        });
    }

    [Fact]
    public void CurvedModeRequiresPixelsEvenWhenFourCornersExist()
    {
        Assert.Throws<ArgumentException>(() => FovCalculator.DetectAndCalculate(default, default, 9410, 74.2,
            coarseCorners: Corners, mode: FovMeasurementMode.CurvedBoundary));
    }

    [Fact]
    public void CurvedModeRestoresRoiCoordinatesAndRejectsCroppedBoundary()
    {
        using SyntheticImage image = new(8, 1, (x, y) => x >= 60 && x <= 240 && y >= 50 && y <= 210);
        FovBoundaryGeometry full = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            mode: FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        FovBoundaryGeometry roi = FovCalculator.DetectAndCalculate(image.Image, new RoiRect(20, 10, 260, 240), 9410, 74.2,
            mode: FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        Assert.Equal(full.Left, roi.Left);
        Assert.Equal(full.Right, roi.Right);
        Assert.Equal(full.Top, roi.Top);
        Assert.Equal(full.Bottom, roi.Bottom);
        Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(image.Image, new RoiRect(80, 10, 200, 240), 9410, 74.2,
            mode: FovMeasurementMode.CurvedBoundary));
    }

    [Fact]
    public void CurvedModeKeepsTheSameWeakArcWhenAnOffGridRoiContainsTheField()
    {
        // The full frame uses a four-pixel seed grid. The ROI alone would use
        // one pixel, and its origin is not aligned with the full-frame samples.
        RoiRect roi = new(1131, 127, 940, 946);
        using var image = CreateSoftField(roi);
        using var isolated = CreateSoftField(roi, outside: 61000);
        FovMeasurement full = Measure(image, default);
        foreach (var source in new[] { image, isolated })
        {
            FovMeasurement actual = Measure(source, roi);
            Assert.Equal(full with { Boundary = actual.Boundary, Corners = actual.Corners }, actual);
            FovBoundaryGeometry expected = full.Boundary!;
            FovBoundaryGeometry boundary = actual.Boundary!;
            Assert.Equal(expected with { DiagonalPoints = boundary.DiagonalPoints, Contour = boundary.Contour }, boundary);
            Assert.Equal(expected.DiagonalPoints, boundary.DiagonalPoints);
            Assert.Equal(expected.Contour, boundary.Contour);
        }
        Assert.Throws<InvalidOperationException>(() => Measure(image, new RoiRect(1131, 127, 787, 946)));
        // This cut is outside the dim seed but still four pixels inside the
        // nominal radius. Clamping the outer sample can mimic a complete edge.
        Assert.Throws<InvalidOperationException>(() => Measure(image, new RoiRect(1131, 127, 826, 946)));

        static FovMeasurement Measure(SyntheticImage source, RoiRect region) =>
            FovCalculator.DetectAndCalculate(source.Image, region, 9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement;
    }

    [Theory]
    [InlineData("hole")]
    [InlineData("slit")]
    public void CurvedModePreservesDefectsResolvedOnlyByTheFinerRoiGrid(string defect)
    {
        RoiRect roi = new(1131, 127, 940, 946);
        using var image = CreateSoftField(roi, defect);
        Assert.Throws<InvalidOperationException>(() =>
            FovCalculator.DetectAndCalculate(image.Image, roi, 9410, 74.2, FovMeasurementMode.CurvedBoundary));
    }

    [Fact]
    public void CurvedModeRejectsACutWhileTheDimArcIsStillFalling()
    {
        RoiRect complete = new(1131, 127, 940, 946);
        using var image = CreateSoftField(complete, arcSpread: 10);
        FovMeasurement Measure(RoiRect roi) =>
            FovCalculator.DetectAndCalculate(image.Image, roi, 9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement;
        Assert.InRange(Measure(complete).Boundary!.Right.X, 1955, 1974);
        // The bright centre is intact. The last available column is at
        // x = 1958, two pixels short of the nominal transition midpoint.
        Assert.Throws<InvalidOperationException>(() => Measure(new RoiRect(1131, 127, 828, 946)));
    }

    [Fact]
    public void CurvedModePropagatesNonFiniteSamplesFoundOnlyOnTheAlignedGrid()
    {
        // The ROI seed step is three. (540, 64) is sampled only on the
        // image-aligned grid, whose step is four.
        RoiRect roi = new(511, 32, 2052, 289);
        using SyntheticImage image = new(32, 1, (_, _) => true, (x, y, _) =>
        {
            if (x == 540 && y == 64) return double.NaN;
            double r = Math.Sqrt(Math.Pow((x - 1550) / 3d, 2) + Math.Pow(y - 180, 2));
            return 0.5 + 0.5 * Math.Sin(Math.Clamp((100 - r) / 20, -1, 1) * Math.PI / 2);
        }, width: 3180, height: 350);
        var error = Assert.Throws<InvalidOperationException>(() =>
            FovCalculator.DetectAndCalculate(image.Image, roi, 9410, 74.2, FovMeasurementMode.CurvedBoundary));
        Assert.Contains("非有限", error.Message);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void CurvedModeRejectsNonFiniteSamplesFoundDuringRayRefinement(double invalid)
    {
        // The three-pixel grid reads x=1407 and its bilinear neighbor 1408.
        // Only the full-resolution ray samples include the adjacent x=1409.
        using SyntheticImage image = new(32, 1, (_, _) => true, (x, y, _) =>
        {
            if (x == 1409 && y == 498) return invalid;
            double r = Math.Sqrt((x - 1086) * (x - 1086) + (y - 498) * (y - 498));
            return 0.5 + 0.4 * Math.Sin(Math.Clamp((322 - r) / 27, -1, 1) * Math.PI / 2);
        }, width: 2173, height: 997);
        var error = Assert.Throws<InvalidOperationException>(() =>
            FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary));
        Assert.Contains("非有限", error.Message);
    }

    [Theory]
    [InlineData(8, 817, 725, 237, 18)]
    [InlineData(8, 1251, 861, 302, 24, 1.4)]
    [InlineData(8, 2173, 993, 322, 93)]
    [InlineData(8, 3089, 1325, 433, 72)]
    [InlineData(16, 945, 843, 273, 48)]
    [InlineData(16, 1541, 997, 324, 84)]
    [InlineData(16, 1541, 997, 324, 100)]
    [InlineData(16, 4101, 1353, 442, 90)]
    [InlineData(32, 1667, 1029, 334, 76)]
    public void CurvedModeCentersABroadGradientAfterOnePixelTranslation(int depth, int width, int height, int radius,
        int halfWidth, double noise = 0)
    {
        // The steepest descent and the midpoint of the transition are both
        // at the known radius. Moving the field changes only its pixel origin.
        double cy = height / 2 - 0.25;
        var original = Measure(0);
        var shifted = Measure(1);
        for (int i = 0; i < original.Length; i++)
        {
            double dx = shifted[i].X - original[i].X - 1;
            double dy = shifted[i].Y - original[i].Y;
            Assert.InRange(Math.Sqrt(dx * dx + dy * dy), 0, 1);
        }

        LuminousAreaPoint[] Measure(int shift)
        {
            double cx = width / 2 + 0.25 + shift;
            using SyntheticImage image = new(depth, 1, (_, _) => true, (x, y, _) =>
            {
                double distance = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                double phase = Math.Clamp((radius - distance) / halfWidth, -1, 1);
                double light = 0.5 + 0.5 * Math.Sin(phase * Math.PI / 2);
                if (depth == 32) return 0.04 + 0.82 * light;
                // Translate the noise with the frame, keeping the same pixel values.
                int column = x - shift;
                double perturbation = ((157 * column + 93 * y + 13 * column * y) % 19 - 9) * noise / 9;
                return Math.Round(depth == 8 ? 7 + 180 * light + perturbation : 1117 + 44100 * light);
            }, width, height);
            var boundary = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
                FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
            LuminousAreaPoint[] endpoints = [boundary.Left, boundary.Right, boundary.Top, boundary.Bottom, .. boundary.DiagonalPoints];
            foreach (var point in boundary.Contour.Concat(endpoints))
            {
                double dx = point.X - cx, dy = point.Y - cy;
                Assert.InRange(Math.Sqrt(dx * dx + dy * dy), radius - 2, radius + 2);
            }
            return endpoints;
        }
    }

    [Fact]
    public void CurvedModeKeepsAResolvedExteriorBeyondAnInnerFalloff()
    {
        // The two descending gradients overlap without a brightness reversal.
        // The broad inner falloff ends at the centre of the narrower outer edge.
        const int cx = 1074, cy = 473, radius = 380;
        using SyntheticImage image = new(32, 1, (_, _) => true, (x, y, _) =>
        {
            double inset = radius - Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
            return 180 * (0.7 * Falloff((inset - 30) / 30) + 0.3 * Falloff(inset / 12));
        }, width: 2149, height: 947);
        var boundary = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        LuminousAreaPoint[] endpoints = [boundary.Left, boundary.Right, boundary.Top, boundary.Bottom, .. boundary.DiagonalPoints];
        foreach (var point in boundary.Contour.Concat(endpoints))
        {
            double dx = point.X - cx, dy = point.Y - cy;
            Assert.InRange(Math.Sqrt(dx * dx + dy * dy), radius - 3, radius + 3);
        }

        static double Falloff(double t) => 0.5 + 0.5 * Math.Sin(Math.Clamp(t, -1, 1) * Math.PI / 2);
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(16, true)]
    [InlineData(32, true)]
    public void CurvedModeSeparatesASlopingBackgroundFromAClippedField(int depth, bool noisy)
    {
        using SyntheticImage image = new(depth, 1, (_, _) => true, (x, y, _) =>
        {
            double r = Math.Pow((x - 341) / 270d, 2) + Math.Pow((y - 248) / 156d, 2);
            double background = noisy
                ? 3000 + 5 * x + 2 * y + ((157 * x + 93 * y + 13 * x * y) % 19 - 9) * 24
                : 1200 + x * 0.58 + y * 0.29;
            double value = background + (r <= 1 ? 44000 : 0);
            return depth switch { 8 => value / 256, 32 => value / 65535, _ => value };
        }, width: 700, height: 520);
        foreach (var region in new[] { default, new RoiRect(61, 37, 554, 421) })
        {
            var boundary = FovCalculator.DetectAndCalculate(image.Image, region, 9410, 74.2,
                FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
            Assert.InRange(boundary.Left.X, 70, 72);
            Assert.InRange(boundary.Right.X, 610, 612);
            Assert.InRange(boundary.Top.Y, 91, 93);
            Assert.InRange(boundary.Bottom.Y, 403, 405);
        }
        Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(image.Image,
            new RoiRect(112, 37, 503, 421), 9410, 74.2, FovMeasurementMode.CurvedBoundary));
    }

    [Fact]
    public void CurvedModeDistinguishesAQuantizedBackgroundRampFromAStepAtTheImageEdge()
    {
        using SyntheticImage ramp = new(8, 1, (_, _) => true, (x, y, _) => 10 + 2.0 * x / 700 + y / 520.0, 700, 520);
        Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(
            ramp.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary));

        using SyntheticImage step = new(8, 1, (_, _) => true, (x, _, _) => x < 350 ? 10 : 12, 700, 520);
        var boundary = FovCalculator.DetectAndCalculate(step.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        Assert.InRange(boundary.Left.X, 349, 350);
        Assert.Equal(699, boundary.Right.X);
    }

    [Theory]
    [InlineData(8, "corner")]
    [InlineData(32, "corner")]
    [InlineData(16, "ramp")]
    [InlineData(32, "ramp")]
    [InlineData(8, "cubic")]
    [InlineData(8, "vignette")]
    public void CurvedModeRejectsSmoothFieldsWithQuantizedGrayLevels(int depth, string profile)
    {
        using SyntheticImage image = new(depth, 1, (_, _) => true, (x, y, _) =>
        {
            double u = x / 699d, v = y / 519d;
            double code = Math.Round(10 + (profile switch
            {
                "corner" => 5 * (u * u + v * v),
                "ramp" => 2 * u,
                "cubic" => 11 * u * u * u,
                _ => 8 * (1 - 2 * Math.Pow(u - 0.5, 2) - 2 * Math.Pow(v - 0.5, 2))
            }));
            return depth switch { 16 => 257 * code, 32 => code / 255, _ => code };
        }, 700, 520);
        Assert.Throws<InvalidOperationException>(() => MeasureCurved(image));
    }

    [Fact]
    public void CurvedModeDoesNotUseAnIsolatedDarkPatchToMeasureTheEntireFrame()
    {
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, y, _) =>
            x < 4 && Math.Abs(y - 221) <= 2 ? 10 : Math.Round(24 + 150 * (0.9 * x / 899 + 0.1 * y / 442)), 900, 443);
        Assert.Throws<InvalidOperationException>(() => MeasureCurved(image));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void CurvedModeKeepsTwoIntermediateColumnsAtARealStep(int depth)
    {
        using SyntheticImage image = new(depth, 1, (_, _) => true, (x, _, _) => x < 349 ? 10 : x < 351 ? 11 : 12, 700, 520);
        var boundary = MeasureCurved(image);
        Assert.InRange(boundary.Left.X, 349, 350);
        Assert.Equal(699, boundary.Right.X);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void CurvedModeKeepsAWeakExteriorOnEitherSideOfAHistogramBinCenter(int rim)
    {
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, y, _) =>
        {
            double d2 = (x - 624) * (x - 624) + (y - 241) * (y - 241);
            return 11 + (d2 <= 211 * 211 ? 160 : 0) + (d2 <= 305 * 305 ? rim : 0);
        }, 769, 483);
        var boundary = MeasureCurved(image);
        Assert.InRange(boundary.Left.X, 318, 320);
        Assert.Equal(768, boundary.Right.X);
    }

    [Fact]
    public void CurvedModeKeepsADimPlateauInFrontOfASmoothBrightCoreAtTheFrame()
    {
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, _, _) =>
        {
            double u = x / 699d;
            double core = 0.5 + 0.5 * Math.Sin(Math.Clamp((u - 0.67) * 18, -1, 1) * Math.PI / 2);
            return Math.Round(25 + (u >= 0.26 ? 3 : 0) + 157 * core);
        }, 700, 520);
        Assert.InRange(MeasureCurved(image).Left.X, 181, 182);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurvedModeNeverTreatsADistinctOuterBandAsBackgroundAtACrop(bool notch)
    {
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, y, _) =>
        {
            int dy = y - 221;
            if (notch) return x < 84 - dy * dy / 320d ? 10 : x < 295 ? 50 : 190;
            int d2 = (x - 810) * (x - 810) + dy * dy;
            return d2 <= 145 * 145 ? 190 : d2 <= 280 * 280 ? 145 : d2 <= 400 * 400 ? 50 : 10;
        }, 900, 443);
        double axis = notch ? 83.5 : 410;
        var boundary = MeasureCurved(image);
        Assert.InRange(boundary.Left.X, axis - 1, axis + 1);
        Assert.InRange(boundary.Contour.Min(p => p.X), notch ? 0 : 409, notch ? 0 : 411);
        if (!notch)
            Assert.InRange(MeasureCurved(image, new RoiRect(280, 0, 620, 443)).Left.X, 409, 411);

        int cut = notch ? 30 : 455;
        Assert.Throws<InvalidOperationException>(() => MeasureCurved(image, new RoiRect(cut, 0, 900 - cut, 443)));
    }

    [Fact]
    public void CurvedModeKeepsAFrameStepOverASlowlyChangingDarkLevel()
    {
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, y, _) =>
            Math.Round(30 + 19 * (0.85 * x / 563 + 0.15 * y / 389) + (x >= 328 ? 181 : 0)), 564, 390);
        Assert.InRange(MeasureCurved(image).Left.X, 327, 328);
    }

    [Fact]
    public void CurvedModeDoesNotSplitASingleNarrowFalloffOnAHalfPixelCenter()
    {
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            double r = Math.Sqrt(Math.Pow(x - 1110.5, 2) + Math.Pow(y - 568.25, 2));
            double field = 0.5 + 0.5 * Math.Sin(Math.Clamp((345.08 - r) / 1.05, -1, 1) * Math.PI / 2);
            return Math.Round(1217 + 41116 * field);
        }, 2101, 1111);
        var boundary = MeasureCurved(image);
        Assert.InRange(boundary.Left.X, 764, 767);
        Assert.InRange(boundary.Right.X, 1454, 1457);
    }

    [Theory]
    [InlineData(8, 7, false)]
    [InlineData(-11, 7, true)]
    [InlineData(-11, 3, false)]
    public void CurvedModeSeparatesATiltedDarkMarginFromALitFrame(int slope, int rim, bool transpose)
    {
        using var image = CreateClippedField(slope, rim, transpose);
        foreach (int start in new[] { 0, 105 })
        {
            var boundary = MeasureCurved(image, Region(start));
            Assert.InRange(transpose ? boundary.Top.Y : boundary.Left.X, 180, 183);
            Assert.Equal(699, transpose ? boundary.Bottom.Y : boundary.Right.X);
        }
        // The centre of the curved arc is cut, but both corners are still dark.
        Assert.Throws<InvalidOperationException>(() => MeasureCurved(image, Region(208)));

        RoiRect Region(int start) => transpose ? new(0, start, 520, 700 - start) : new(start, 0, 700 - start, 520);
    }

    [Theory]
    [InlineData("hole")]
    [InlineData("slit")]
    [InlineData("split")]
    public void CurvedModePreservesTopologyWithinATiltedDimBand(string gap)
    {
        using var image = CreateClippedField(8, 7, false, gap);
        if (gap == "split")
        {
            // The two strips are detached. Only the larger right-hand one is measured.
            Assert.InRange(MeasureCurved(image).Left.X, 333, 336);
            return;
        }
        Assert.Throws<InvalidOperationException>(() => MeasureCurved(image));
    }

    private static SyntheticImage CreateClippedField(int slope, int rim, bool transpose, string? gap = null) =>
        new(8, 1, (_, _) => true, (x, y, _) =>
        {
            if (transpose) (x, y) = (y, x);
            double u = x / 699d, v = y / 519d;
            double background = 25 + slope * (0.77 * u + 0.23 * v);
            double arc = 0.26 + 0.075 * Math.Pow(2 * v - 1, 2);
            if (u < arc || (gap == "hole" && (x - 300) * (x - 300) + (y - 311) * (y - 311) < 17 * 17)
                || (x >= 314 && x < 335 && (gap == "split" || (gap == "slit" && y < 355))))
                return Math.Round(background);
            double core = 0.5 + 0.5 * Math.Sin(Math.Clamp((u - 0.67) * 18, -1, 1) * Math.PI / 2);
            return Math.Round(background + rim + (160 - rim) * core);
        }, transpose ? 520 : 700, transpose ? 700 : 520);

    private static FovBoundaryGeometry MeasureCurved(SyntheticImage image, RoiRect roi = default) =>
        FovCalculator.DetectAndCalculate(image.Image, roi, 9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;

    [Fact]
    public void CurvedModeDoesNotMistakeClippedDimLightAroundABrightCoreForBackground()
    {
        // On the right the outer rim is lit, yet its absolute intensity
        // overlaps the dark class at the opposite side of the image.
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            double u = (x - 480) / 372.48, v = (y - 320) / 217.6;
            bool rim = Math.Pow(u / 1.17, 2) + Math.Pow(v / 1.06, 2) <= 1;
            return 3100 - (x - 480) * 0.75 + (y - 320) * 0.3 + (u * u + v * v <= 1 ? 44000 : 0) + (rim ? 850 : 0);
        }, width: 960, height: 640);
        Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(image.Image,
            new RoiRect(31, 27, 860, 582), 9410, 74.2, FovMeasurementMode.CurvedBoundary));
    }

    [Theory]
    [InlineData(8, 20, 46)]
    [InlineData(32, 20, 46)]
    [InlineData(16, 38, 23)]
    [InlineData(16, 20, 0)]
    [InlineData(16, 6, 71)]
    [InlineData(16, 7, 0, 0.07)]
    [InlineData(16, 40, 46, 0.041, 8)]
    public void CurvedModeFollowsTheConnectedExteriorPastABrightCore(int depth, int rim, int slope,
        double coreSpread = 0.041, int edgeSpread = 0)
    {
        // The inner falloff is smooth. The exterior transition is centered at r = 1.
        const int cx = 432, cy = 321, a = 304, b = 214;
        using SyntheticImage image = new(depth, 1, (_, _) => true, (x, y, _) =>
        {
            double r = Radius(x, y);
            double core = Falloff((r - 0.67) / coreSpread);
            double field = edgeSpread > 0 ? Falloff((r - 1) * b / edgeSpread) : r <= 1 ? 1 : 0;
            double level = 5 + slope * (0.8 * x / 865 + 0.2 * y / 647);
            level += field * (rim + (160 - rim) * core);
            return depth switch { 8 => Math.Round(level), 16 => Math.Round(257 * level), _ => level / 255 };
        }, width: 866, height: 648);

        List<RoiRect> regions = [default, new RoiRect(68, 58, 734, 536)];
        if (edgeSpread == 0) regions.Add(new RoiRect(123, 102, 616, 440));
        foreach (var region in regions)
        {
            var boundary = Measure(region);
            LuminousAreaPoint[] endpoints = [boundary.Left, boundary.Right, boundary.Top, boundary.Bottom, .. boundary.DiagonalPoints];
            foreach (var point in boundary.Contour.Concat(endpoints))
                Assert.InRange(Radius(point.X, point.Y), 0.99, 1.01);
        }
        // The crop retains all of the core and cuts through just the dim exterior.
        Assert.Throws<InvalidOperationException>(() => Measure(new RoiRect(68, 58, 641, 536)));

        FovBoundaryGeometry Measure(RoiRect region) =>
            FovCalculator.DetectAndCalculate(image.Image, region, 9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        static double Falloff(double t) => 0.5 - 0.5 * Math.Sin(Math.Clamp(t, -1, 1) * Math.PI / 2);
        static double Radius(double x, double y) => Math.Sqrt(Math.Pow((x - cx) / a, 2) + Math.Pow((y - cy) / b, 2));
    }

    [Theory]
    [InlineData(35, 0)]
    [InlineData(35, 0.3)]
    [InlineData(65, 0)]
    public void CurvedModeKeepsAFadingEllipseAcrossTheRoiGridStep(int slope, double ripple)
    {
        // The falloff has its steepest gradient at r = 1 on both sides.
        // Crossing 1024 columns adds one dark column and doubles the seed step.
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            double t = Math.Clamp((1.15 - Radius(x, y)) / 0.30, 0, 1);
            double level = 8 + slope * (0.63 * x / 1093 + 0.37 * y / 793) + ripple * Math.Sin(0.13 * x + 0.08 * y);
            return Math.Round(257 * (level + 154 * t * t * (3 - 2 * t)));
        }, width: 1094, height: 794);

        foreach (int width in new[] { 1024, 1025 })
        {
            RoiRect roi = new((1094 - width) / 2, 69, width, 647);
            var boundary = FovCalculator.DetectAndCalculate(image.Image, roi, 9410, 74.2,
                FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
            LuminousAreaPoint[] endpoints = [boundary.Left, boundary.Right, boundary.Top, boundary.Bottom, .. boundary.DiagonalPoints];
            foreach (var point in boundary.Contour.Concat(endpoints))
                Assert.InRange(Radius(point.X, point.Y), 0.996, 1.004);
        }

        static double Radius(double x, double y) => Math.Sqrt(Math.Pow((x - 556) / 374, 2) + Math.Pow((y - 394) / 237, 2));
    }

    [Theory]
    [InlineData(0, 2.5, true)]
    [InlineData(36, 2.75, true)]
    [InlineData(36, 1.35, false)]
    public void CurvedModeRequiresAMeasurableOuterStepBeyondAConnectedDimPlateau(int slope, double light, bool resolved)
    {
        // The inner step is much stronger. Its plateau reaches the outer
        // ellipse even when the final drop is below the 1% measurement floor.
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            double r = Radius(x, y);
            double level = 7 + slope * (0.68 * x / 719 + 0.32 * y / 521);
            return Math.Round(257 * (level + (r <= 0.58 ? 190 : r <= 1 ? light : 0)));
        }, width: 720, height: 522);
        RoiRect complete = new(51, 34, 614, 446);
        if (resolved)
        {
            var boundary = Measure(complete);
            LuminousAreaPoint[] endpoints = [boundary.Left, boundary.Right, boundary.Top, boundary.Bottom, .. boundary.DiagonalPoints];
            foreach (var point in boundary.Contour.Concat(endpoints))
                Assert.InRange(Radius(point.X, point.Y), 0.99, 1.01);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => Measure(complete));
        }
        Assert.Throws<InvalidOperationException>(() => Measure(new RoiRect(51, 34, 514, 446)));

        FovBoundaryGeometry Measure(RoiRect roi) =>
            FovCalculator.DetectAndCalculate(image.Image, roi, 9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        static double Radius(double x, double y) => Math.Sqrt(Math.Pow((x - 356) / 239, 2) + Math.Pow((y - 257) / 168, 2));
    }

    [Theory]
    [InlineData(3, 0.20, 0)]
    [InlineData(3, 0.28, 1)]
    [InlineData(4, 0.32, 2)]
    public void CurvedModeDoesNotSplitASingleBlurredStepAtItsFaintTail(int step, double scale, int shift)
    {
        int width = (step - 1) * 1024 + 16, height = 180 * step;
        int cx = width / 2, cy = height / 2 + shift, a = 204 * step, b = 60 * step;
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, y, _) =>
        {
            double u = (x - cx) / (double)a, v = (y - cy) / (double)b;
            double distance = (Math.Sqrt(u * u + v * v) - 1) * b;
            return Math.Round(3 + 91 / (1 + Math.Exp(distance / (step * scale))));
        }, width: width, height: height);

        var boundary = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        Assert.InRange(boundary.Top.Y, cy - b - 1, cy - b + 1);
        Assert.InRange(boundary.Bottom.Y, cy + b - 1, cy + b + 1);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void CurvedModeResolvesANarrowDimBandBetweenTwoSharpSteps(int thickness)
    {
        // The middle of the band is only one to two pixels from the core.
        // Keep the ellipse off-grid so individual rays see different phases.
        const int b = 231;
        double inner = 1 - (double)thickness / b;
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            double r = Radius(x, y);
            double plane = 12 + 34 * (0.66 * x / 922 + 0.34 * y / 591);
            return Math.Round(257 * (plane + (r <= inner ? 181 : r <= 1 ? 4 : 0)));
        }, width: 923, height: 592);

        var boundary = Measure(default);
        LuminousAreaPoint[] endpoints = [boundary.Left, boundary.Right, boundary.Top, boundary.Bottom, .. boundary.DiagonalPoints];
        foreach (var point in boundary.Contour.Concat(endpoints))
            Assert.InRange(Radius(point.X, point.Y), (1 + inner) / 2, 1 + 1.5 / b);
        // Only the dim band extends beyond the last column of this ROI.
        Assert.Throws<InvalidOperationException>(() => Measure(new RoiRect(0, 0, 769, 592)));

        FovBoundaryGeometry Measure(RoiRect roi) =>
            FovCalculator.DetectAndCalculate(image.Image, roi, 9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        static double Radius(double x, double y) => Math.Sqrt(Math.Pow((x - 461.1) / 308, 2) + Math.Pow((y - 295.65) / b, 2));
    }

    [Theory]
    [InlineData(48, 26)]
    [InlineData(0, 23)]
    [InlineData(48, 1)]
    [InlineData(48, 23, "rim")]
    [InlineData(0, 23, "ramp")]
    [InlineData(0, 23, "step")]
    public void CurvedModeRejectsACroppedTipEvenWhenTheCoarseMedianLosesIt(int slope, int cut, string field = "uniform")
    {
        // With step five, even nine lit pixels on the last ROI column can be
        // too few to survive the coarse 5x5 median. The full field is a diamond.
        const int cx = 2336, cy = 701, a = 2178, b = 405;
        using SyntheticImage image = new(16, 1, (_, _) => true, (x, y, _) =>
        {
            int distance = Math.Abs(x - cx) * b + Math.Abs(y - cy) * a;
            double lamp = field switch
            {
                "rim" => distance <= a * (b - 22) ? 160 : 12,
                "ramp" => 12 + 148 * (cx + a - x) / (2d * a),
                "step" => x < cx + a - 160 ? 160 : 65,
                _ => 160,
            };
            double background = 5 + slope * (0.85 * (field == "rim" ? 4686 - x : x) / 4686 + 0.15 * y / 1399);
            return Math.Round(257 * (background + (distance <= a * b ? lamp : 0)));
        }, width: 4687, height: 1400);

        var complete = Measure(36).Measurement.Boundary!;
        // Allow two grid cells at the one-pixel apex, never the full
        // search margin. Check both the contour and the actual axis rays.
        Assert.InRange(complete.Left.X, cx - a - 1, cx - a + 10);
        Assert.InRange(complete.Right.X, cx + a - 10, cx + a + 1);
        Assert.InRange(complete.Contour.Min(p => p.X), cx - a - 1, cx - a + 10);
        Assert.InRange(complete.Contour.Max(p => p.X), cx + a - 10, cx + a + 1);
        Assert.Throws<InvalidOperationException>(() => Measure(-cut));
        FovCalculationResult Measure(int margin) => FovCalculator.DetectAndCalculate(image.Image,
            new RoiRect(68, 118, cx + a + margin - 68 + 1, 1190), 9410, 74.2, FovMeasurementMode.CurvedBoundary);
    }

    [Fact]
    public void CurvedModeDistinguishesAOnePixelGuideFromAClippedTip()
    {
        using SyntheticImage image = new(8, 1, (_, _) => true, (x, y, _) =>
        {
            double u = (x - 340) / 240d, v = (y - 215) / 157d;
            return y == 215 ? 255 : u * u + v * v <= 1 ? 180 : 10;
        }, width: 689, height: 443);

        var boundary = FovCalculator.DetectAndCalculate(image.Image, new RoiRect(50, 20, 570, 370),
            9410, 74.2, FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        Assert.InRange(boundary.Left.X, 98, 102);
        Assert.InRange(boundary.Right.X, 578, 582);
    }

    [Fact]
    public void CurvedModeKeepsSharpPincushionTipsNearTheirMeasuredExtents()
    {
        using SyntheticImage image = new(8, 1, (x, y) =>
        {
            double u = Math.Abs(x - 1170) / 910d, v = Math.Abs(y - 800) / 575d;
            return u <= 1 && v <= 1 && u <= 0.84 + 0.16 * v * v && v <= 0.84 + 0.16 * u * u;
        }, width: 2345, height: 1604);
        var boundary = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        Assert.InRange(boundary.Contour.Min(p => p.X), 257, 263);
        Assert.InRange(boundary.Contour.Max(p => p.X), 2077, 2083);
        Assert.InRange(boundary.Contour.Min(p => p.Y), 222, 228);
        Assert.InRange(boundary.Contour.Max(p => p.Y), 1372, 1378);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurvedModeDistinguishesAGrazingTipFromARealGap(bool slit)
    {
        // At this aspect ratio a diagonal ray briefly leaves the six-pixel
        // seed contour, even on a continuously lit tip.
        using SyntheticImage image = new(8, 1, (x, y) =>
        {
            if (slit && x <= 2655 && Math.Abs(y - 805) < 21) return false;
            double u = Math.Abs(x - 2615) / 2094d, v = Math.Abs(y - 980) / 774d;
            return u <= 1 && v <= 1 && u <= 0.86 + 0.14 * v * v && v <= 0.86 + 0.14 * u * u;
        }, width: 5241, height: 2001);
        FovCalculationResult Measure() => FovCalculator.DetectAndCalculate(image.Image, new RoiRect(51, 53, 5148, 1907),
            9410, 74.2, FovMeasurementMode.CurvedBoundary);
        if (slit)
        {
            Assert.Throws<InvalidOperationException>(Measure);
            return;
        }
        var points = Measure().Measurement.Boundary!.DiagonalPoints;
        Assert.InRange(points[0].X, 517, 525);
        Assert.InRange(points[0].Y, 202, 210);
        Assert.InRange(points[2].X, 4705, 4713);
        Assert.InRange(points[2].Y, 1750, 1758);
    }

    [Fact]
    public void CurvedModeRejectsADeepSlotBetweenRegularRays()
    {
        // At 0.5 degrees the ray stays in the slot. At 1 degree it
        // misses the slot. In between it crosses dark pixels then light.
        using SyntheticImage image = new(8, 1, (x, y) => Math.Abs(x - 1000) < 800 && Math.Abs(y - 500) < 380
            && !(x > 1500 && Math.Abs(y - 500) < 8), width: 2000, height: 1000);
        var error = Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(image.Image, default,
            9410, 74.2, FovMeasurementMode.CurvedBoundary));
        Assert.Contains("多段", error.Message);
    }

    [Fact]
    public void SeedMedianMatchesSortedWindowsIncludingSimdTails()
    {
        // Cover every tail length on the SIMD width of the current machine.
        foreach (int width in Enumerable.Range(0, 2 * Vector<double>.Count).Concat([128, 1021]))
            AssertSeedMedianMatchesSortedWindows(width);
    }

    private static void AssertSeedMedianMatchesSortedWindows(int width)
    {
        var random = new Random(16081);
        double[] levels = [double.MinValue, -1, 0, 0, 0, 255, 32768, 65535, 65535, 196605, double.MaxValue];
        double[][] rows = new double[5][];
        for (int y = 0; y < rows.Length; y++)
        {
            rows[y] = new double[width + 4];
            for (int x = 0; x < rows[y].Length; x++)
                rows[y][x] = levels[random.Next(levels.Length)];
            if (width >= 9)
            {
                rows[y].AsSpan(0, 5).Fill(double.MinValue);
                rows[y].AsSpan(width - 1, 5).Fill(double.MaxValue);
            }
        }

        double[] output = new double[width];
        Array.Fill(output, double.NaN);
        bool written = FovSeedMedian.TryWriteRow(rows[0], rows[1], rows[2], rows[3], rows[4], output);
        Assert.Equal(Vector.IsHardwareAccelerated && width >= Vector<double>.Count, written);
        if (!written)
        {
            Assert.All(output, value => Assert.True(double.IsNaN(value)));
            return;
        }

        double[] window = new double[25];
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < rows.Length; y++)
                rows[y].AsSpan(x, 5).CopyTo(window.AsSpan(y * 5, 5));
            Array.Sort(window);
            Assert.Equal(window[12], output[x]);
        }
    }

    [Fact]
    public void CurvedModeLargeSixteenBitRoiMatchesTheSerialFloatPath()
    {
        // The seed step is two, so both ROI edges need the clamped halo.
        // The four-channel image uses the same intensity as the grayscale
        // reference while varying alpha and using padded rows.
        RoiRect roi = new(7, 11, 1008, 1028);
        using SyntheticImage color = new(16, 4, InField, (x, y, channel) =>
            channel == 3 ? (x * 71 + y * 113) % 65536 : Intensity(x, y) + (channel - 1) * 2000,
            width: 1020, height: 1044);
        using SyntheticImage grayscale = new(32, 1, InField, (x, y, _) => Intensity(x, y), width: 1020, height: 1044);

        FovCalculationResult reference = FovCalculator.DetectAndCalculate(grayscale.Image, roi, 9410, 74.2, FovMeasurementMode.CurvedBoundary);
        FovCalculationResult result = FovCalculator.DetectAndCalculate(color.Image, roi, 9410, 74.2, FovMeasurementMode.CurvedBoundary);

        FovBoundaryGeometry expected = reference.Measurement.Boundary!;
        FovBoundaryGeometry actual = result.Measurement.Boundary!;
        Assert.Equal(expected with { DiagonalPoints = actual.DiagonalPoints, Contour = actual.Contour }, actual);
        Assert.Equal(expected.DiagonalPoints, actual.DiagonalPoints);
        Assert.Equal(expected.Contour, actual.Contour);
        Assert.Equal(reference.Measurement.DiagonalFovDegrees, result.Measurement.DiagonalFovDegrees);
        Assert.Equal(reference.Detection!.Confidence, result.Detection!.Confidence);

        static bool InField(int x, int y) => Math.Pow((x - 510) / 406d, 2) + Math.Pow((y - 525) / 396d, 2) <= 1;
        static double Intensity(int x, int y) => (InField(x, y) ? 36000 : 3000) + (x * 17 + y * 31) % 127;
    }

    [Theory]
    [InlineData("Bottom", false)]
    [InlineData("Bottom", true)]
    [InlineData("Top", true)]
    [InlineData("Left", true)]
    [InlineData("Right", true)]
    public void CurvedModeUsesPhysicalImageEdgeOnlyWhereTheFieldReachesIt(string side, bool hasCenterNotch)
    {
        const int longDimension = 1201, shortDimension = 640;
        const int centerX = 600, centerY = 356, radius = 312, notchY = 620;
        bool transposed = side is "Left" or "Right";
        int width = transposed ? shortDimension : longDimension;
        int height = transposed ? longDimension : shortDimension;
        using SyntheticImage image = new(8, 1, (x, y) =>
        {
            LuminousAreaPoint point = ToBottomFacingCoordinates(new(x, y));
            double dx = point.X - centerX;
            double dy = point.Y - centerY;
            return dx * dx + dy * dy <= radius * radius
                && (!hasCenterNotch || point.Y <= notchY + dx * dx / 200d);
        }, width: width, height: height);

        foreach (RoiRect searchArea in new[] { default(RoiRect), SearchArea(0) })
        {
            FovBoundaryGeometry boundary = FovCalculator.DetectAndCalculate(image.Image, searchArea, 9410, 74.2,
                FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
            LuminousAreaPoint[] contour = boundary.Contour.Select(ToBottomFacingCoordinates).ToArray();
            Assert.Equal(shortDimension - 1, contour.Max(point => point.Y));
            Assert.Contains(contour, point => point.Y == shortDimension - 1 && point.X < centerX - 75);
            Assert.Contains(contour, point => point.Y == shortDimension - 1 && point.X > centerX + 75);
            LuminousAreaPoint endpoint = side switch
            {
                "Top" => boundary.Top,
                "Left" => boundary.Left,
                "Right" => boundary.Right,
                _ => boundary.Bottom
            };
            double measuredY = ToBottomFacingCoordinates(endpoint).Y;
            if (hasCenterNotch)
                Assert.InRange(measuredY, notchY - 1, notchY + 2);
            else
                Assert.Equal(shortDimension - 1, measuredY);
        }

        Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(image.Image, SearchArea(20),
            9410, 74.2, FovMeasurementMode.CurvedBoundary));

        LuminousAreaPoint ToBottomFacingCoordinates(LuminousAreaPoint point) => side switch
        {
            "Top" => new(point.X, shortDimension - 1 - point.Y),
            "Left" => new(point.Y, shortDimension - 1 - point.X),
            "Right" => new(point.Y, point.X),
            _ => point
        };

        RoiRect SearchArea(int insetFromPhysicalEdge) => side switch
        {
            "Top" => new(150, insetFromPhysicalEdge, 901, shortDimension - 20 - insetFromPhysicalEdge),
            "Left" => new(insetFromPhysicalEdge, 150, shortDimension - 20 - insetFromPhysicalEdge, 901),
            "Right" => new(20, 150, shortDimension - 20 - insetFromPhysicalEdge, 901),
            _ => new(150, 20, 901, shortDimension - 20 - insetFromPhysicalEdge)
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurvedModeDistinguishesCornerBackgroundFromHolesWhenEveryImageEdgeIsClipped(bool hasHole)
    {
        using SyntheticImage image = new(8, 1, (x, y) => (x - 150) * (x - 150) + (y - 130) * (y - 130) <= 168 * 168
            && !(hasHole && Math.Abs(x - 210) <= 6 && Math.Abs(y - 140) <= 6));
        if (hasHole)
        {
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2, FovMeasurementMode.CurvedBoundary));
            Assert.Contains("孔洞", error.Message);
            return;
        }

        FovBoundaryGeometry boundary = FovCalculator.DetectAndCalculate(image.Image, default, 9410, 74.2,
            FovMeasurementMode.CurvedBoundary).Measurement.Boundary!;
        Assert.Equal(0, boundary.Left.X);
        Assert.Equal(image.Image.cols - 1, boundary.Right.X);
        Assert.Equal(0, boundary.Top.Y);
        Assert.Equal(image.Image.rows - 1, boundary.Bottom.Y);
    }

    [Fact]
    public void CurvedModeRejectsBlankAndUnfilledCenterInsteadOfReturningZeroFov()
    {
        using SyntheticImage blank = new(8, 1, (_, _) => false);
        using SyntheticImage ring = new(8, 1, (x, y) => x >= 40 && x <= 260 && y >= 30 && y <= 230
            && (x < 70 || x > 230 || y < 60 || y > 200));
        using SyntheticImage hole = new(8, 1, (x, y) => x >= 40 && x <= 260 && y >= 30 && y <= 230
            && !(x >= 205 && x <= 220 && y >= 115 && y <= 145));
        Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(blank.Image, default, 9410, 74.2, mode: FovMeasurementMode.CurvedBoundary));
        Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(ring.Image, default, 9410, 74.2, mode: FovMeasurementMode.CurvedBoundary));
        Assert.Throws<InvalidOperationException>(() => FovCalculator.DetectAndCalculate(hole.Image, default, 9410, 74.2, mode: FovMeasurementMode.CurvedBoundary));
        Assert.Throws<ArgumentOutOfRangeException>(() => FovCalculator.DetectAndCalculate(default, default, 9410, 74.2, mode: (FovMeasurementMode)99));
    }

    private static SyntheticImage CreateSoftField(RoiRect roi, string? defect = null, int outside = 1200, int arcSpread = 20) =>
        new(16, 1, (_, _) => true, (x, y, _) =>
        {
            if (x < roi.X || x >= roi.X + roi.Width || y < roi.Y || y >= roi.Y + roi.Height) return outside;
            int dx = x - 1600, dy = y - 600;
            if (defect == "hole" && (dx + 93) * (dx + 93) + (dy + 93) * (dy + 93) <= 25) return 1200;
            if (defect == "slit" && dx <= 54 && Math.Abs(dy - 57) <= 4) return 1200;

            // The right-hand arc fades more slowly than the rest of the circle.
            double inset = 360 - Math.Sqrt(dx * dx + dy * dy);
            double arc = Math.Exp(-Math.Pow(Math.Sin(Math.Atan2(dy, dx) / 2) / 0.18, 4));
            double amplitude = 1 - 0.75 * arc * (1 - Math.Clamp((inset - 100) / 230, 0, 1));
            double profile = Math.Clamp(inset / (1.5 * (9 + arcSpread * arc)), -1, 1);
            return 1200 + 50000 * amplitude * (0.5 + 0.5 * Math.Sin(profile * Math.PI / 2));
        }, width: 3201, height: 1200);

    private static SyntheticImage CreateShadowedCircularField(int shadowHalfHeight) => new(32, 1, (_, _) => true, (x, y, _) =>
    {
        int dx = x - 328;
        int dy = y - 324;
        double radius = Math.Sqrt(dx * dx + dy * dy);
        double falloff = Math.Clamp((300 - radius) * 2, 0, 180);
        // A sharp brightness drop inside the broad outer transition.
        double shadow = shadowHalfHeight > 0 && dx > 0 && Math.Abs(dy) <= shadowHalfHeight && radius >= 250
            ? 8 * Math.Clamp((266 - radius) / 12, 0, 1) : 0;
        return Math.Max(0, falloff - shadow);
    }, width: 656, height: 648);

    private sealed class SyntheticImage : IDisposable
    {
        public HImage Image;
        private readonly int length;

        public SyntheticImage(int depth, int channels, Func<int, int, bool> inside, Func<int, int, int, double>? pixelValue = null, int width = 300, int height = 260)
        {
            int stride = width * channels * (depth / 8) + 16;
            length = stride * height;
            byte[] pixels = new byte[length];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    for (int c = 0; c < channels; c++)
                    {
                        int offset = y * stride + (x * channels + c) * (depth / 8);
                        bool bright = inside(x, y);
                        double value = pixelValue?.Invoke(x, y, c) ?? (depth == 16 ? bright ? 40000 : 1000 : bright ? 200 : 10);
                        if (depth == 8) pixels[offset] = (byte)value;
                        else if (depth == 16) BitConverter.TryWriteBytes(pixels.AsSpan(offset), (ushort)value);
                        else BitConverter.TryWriteBytes(pixels.AsSpan(offset), (float)value);
                    }
            Image = new HImage { rows = height, cols = width, channels = channels, depth = depth, stride = stride, pData = Marshal.AllocCoTaskMem(length) };
            Marshal.Copy(pixels, 0, Image.pData, length);
        }

        public byte[] CopyBytes()
        {
            byte[] pixels = new byte[length];
            Marshal.Copy(Image.pData, pixels, 0, length);
            return pixels;
        }

        public void Dispose() => Image.Dispose();
    }

    private sealed class FovTestServices(IReadOnlyList<LuminousAreaPoint>? corners = null) : ILocalFovNodeServices
    {
        public int CornerReads { get; private set; }
        public double? ReceivedMinimumConfidence { get; private set; }
        public AlgResultMasterModel AlgorithmResult { get; init; } = new() { Params = "{\"SourceMasterId\":5}" };
        public LocalFovPersistenceRequest? Persisted { get; private set; }
        public AlgResultMasterModel? GetAlgorithmResult(MySqlConnectedEndpoint endpoint, int masterId) => AlgorithmResult;
        public MeasureResultImgModel? GetImageResult(MySqlConnectedEndpoint endpoint, int masterId) => new() { Id = masterId };
        public IReadOnlyList<LuminousAreaPoint> GetLightAreaCorners(MySqlConnectedEndpoint endpoint, int masterId)
        {
            CornerReads++;
            return corners ?? throw new InvalidOperationException("Upstream corners are not available.");
        }
        public LocalFlowFrame LoadFrame(string filePath) => throw new NotSupportedException();
        public MeasureResultImgModel? FindImageResult(MySqlConnectedEndpoint endpoint, string? imageFilePath) => throw new NotSupportedException();
        public FovCameraCalibration ResolveCalibration(string? sourceCameraDeviceCode, MySqlConnectedEndpoint endpoint) => new() { CameraDeviceCode = string.Empty };
        public FovCalculationResult DetectAndCalculate(HImage image, RoiRect roi, double fovDist, double cameraDegrees,
            IReadOnlyList<LuminousAreaPoint>? coarseCorners, FovMeasurementMode mode, double minimumConfidence)
        {
            ReceivedMinimumConfidence = minimumConfidence;
            return LocalFovNodeServices.Instance.DetectAndCalculate(image, roi, fovDist, cameraDegrees, coarseCorners, mode, minimumConfidence);
        }
        public LocalFovPersistenceResult Persist(LocalFovPersistenceRequest request)
        {
            Persisted = request;
            return new() { MasterId = 1, ResultFilePath = "fixture.json" };
        }
        public void Publish(LocalFovPublishRequest request) { }
    }
}
