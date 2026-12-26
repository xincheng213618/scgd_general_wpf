using FlowEngineLib;
using Newtonsoft.Json;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.Exports.Sz;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.MTF.MTFHV048;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.Uniformity;
using ProjectARVRPro.Process.W255;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class LuxCustomerCsvExporterTests
{
    [Fact]
    public void GeometryCopiesUseThePublishedScreenAndItemAfterReloadRegardlessOfFormattingOrOrder()
    {
        var result = new ObjectiveTestResult
        {
            DistortionTestResult = new() { HorizontalTVDistortion = Item("HorizontalTVDistortion", 0.25) }
        };
        result.DistortionTestResults["Distortion"] = result.DistortionTestResult;
        var center = new OpticCenterTestResult
        {
            Key = "Center_R", OptCenterXTilt = Item("OptCenterXTilt", 1), OptCenterYTilt = Item("OptCenterYTilt", 2)
        };
        result.OpticCenterTestResults[center.Key] = center;
        result.DynamicTestResults[center.Key] = [center.OptCenterYTilt, Item("OtherMetric", 42), center.OptCenterXTilt];

        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(result))!;
        saved.DistortionTestResults["Distortion"].HorizontalTVDistortion.TestValue = "0.2500%";
        saved.OpticCenterTestResults["Center_R"].OptCenterXTilt.UpLimit = 3;
        var standard = ObjectiveTestResultCsvExporter.CollectRows(saved, true);
        Assert.Equal(new[] { "HorizontalTVDistortion", "OptCenterYTilt", "OtherMetric", "OptCenterXTilt" },
            standard.Select(row => row.TestItem));
        Assert.All(CustomerRows(saved), rows =>
            Assert.Equal(new[] { "SMIA_TV_Distortion_Horizontal", "OptCenterYTilt", "OtherMetric", "OptCenterXTilt" },
                rows.Select(row => row.TestItem)));
    }

    [Fact]
    public void PartialDynamicScreenKeepsItsOrderAndAddsOnlyTheMissingKeyedMeasurement()
    {
        var result = new ObjectiveTestResult();
        result.DynamicTestResults["Panel"] = [Item("OpticDistortion", 1), Item("OtherMetric", 42)];
        result.DistortionTestResults["Panel"] = new() { MaximumTiltDegrees = Item("MaximumTiltDegrees", 2) };
        var customerRows = CustomerRows(result);
        result.DistortionTestResults["Panel"].OpticDistortion = Item("OpticDistortion", 1);

        string[] expected = ["OpticDistortion", "OtherMetric", "MaximumTiltDegrees"];
        Assert.Equal(expected, ObjectiveTestResultCsvExporter.CollectRows(result, true).Select(row => row.TestItem));
        foreach (var (original, actual) in customerRows.Zip(CustomerRows(result)))
            Assert.Equal(original.ToArray(), actual.ToArray());
        Assert.Equal(expected.Select(name => "Panel_" + name), ObjectiveTestResultMetricCollector.Collect(result).Select(metric => metric.Header));
    }

    [Fact]
    public void TypedDistortionCopiesKeepTheExistingCustomerRowsAndOrderAfterReload()
    {
        var horizontal = Item("HorizontalTVDistortion", 0.25, 0, 0.2);
        horizontal.Unit = "%";
        var angle = Item("MaximumTiltDegrees", 1.5);
        angle.Unit = "°";
        var result = new ObjectiveTestResult { DistortionTestResult = new() { HorizontalTVDistortion = horizontal } };
        result.DynamicTestResults["Other"] = [Item("OtherMetric", 2)];
        result.DynamicTestResults["Distortion_R"] = [angle];
        var expected = CustomerRows(result);

        result.DistortionTestResults["Distortion"] = result.DistortionTestResult;
        result.DistortionTestResults["Distortion_R"] = new() { MaximumTiltDegrees = angle };
        var restored = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(result))!;
        foreach (var (oldRows, newRows) in expected.Zip(CustomerRows(restored)))
        {
            Assert.Equal(oldRows.ToArray(), newRows.ToArray());
            Assert.Equal("Distortion,SMIA_TV_Distortion_Horizontal,0.25,%,0,0.2,fail", newRows[0].ToCsvLine());
            Assert.Equal("Distortion_R,MaximumTiltDegrees,1.5,degree,0,0,pass", newRows[^1].ToCsvLine());
        }
    }

    [Fact]
    public void TypedOnlyDistortionIsReadableEvenWhenAnotherMeasurementUsesTheSameScreen()
    {
        var result = new ObjectiveTestResult();
        var vertical = Item("VerticalTVDistortion", 0.75);
        vertical.Unit = "%";
        var unrelated = Item("OtherMetric", 42);
        result.DistortionTestResults["Distortion_G"] = new() { VerticalTVDistortion = vertical };
        result.DynamicTestResults["Distortion_G"] = [unrelated];
        var resolver = new ObjectiveTestResultValueResolver(result);
        Assert.Same(vertical, resolver.Find("distortion_g", "VerticalTVDistortion"));
        Assert.Same(unrelated, resolver.Find("Distortion_G", "OtherMetric"));
        Assert.All(CustomerRows(result), rows =>
        {
            Assert.Equal("Distortion_G,SMIA_TV_Distortion_Vertical,0.75,%,0,0,pass",
                Assert.Single(rows, row => row.TestItem == "SMIA_TV_Distortion_Vertical").ToCsvLine());
            Assert.Single(rows, row => row.TestScreen == "Distortion_G" && row.TestItem == "OtherMetric" && row.TestValue == "42");
        });
    }

    [Theory]
    [InlineData("Optical_Center")]
    [InlineData("LuxCenter")]
    public void TypedCenterCopiesKeepFixedAxisAliasesAndIndependentDynamicRowsAfterReload(string fixedScreen)
    {
        var single = new OpticCenterTestResult
        {
            Key = fixedScreen,
            OptCenterXTilt = Item("OptCenterXTilt", 0.25),
            OptCenterYTilt = Item("OptCenterYTilt", -0.5),
            OptCenterRotation = Item("OptCenterRotation", 1)
        };
        var result = new ObjectiveTestResult { OpticCenterTestResult = single };
        var tilt = Item("OptCenterXTilt", 1.5);
        var image = Item("ImageCenterRotation", 2);
        tilt.Unit = image.Unit = "degree";
        result.DynamicTestResults["Optical_Center_R"] = [tilt, image];
        var expected = CustomerRows(result);
        result.OpticCenterTestResults[fixedScreen] = single;
        result.OpticCenterTestResults["Optical_Center_R"] = new() { Key = "Optical_Center_R", OptCenterXTilt = tilt, ImageCenterRotation = image };

        var restored = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(result))!;
        foreach (var (oldRows, newRows) in expected.Zip(CustomerRows(restored)))
        {
            Assert.Equal(oldRows.ToArray(), newRows.ToArray());
            Assert.Equal(new[] { "Tilt_x", "Tilt_y", "Rotation", "OptCenterXTilt", "ImageCenterRotation" }, newRows.Select(row => row.TestItem));
            Assert.All(newRows, row => Assert.Equal("degree", row.Unit));
            Assert.Equal(fixedScreen, newRows[0].TestScreen);
            Assert.Equal("Optical_Center_R", newRows[^1].TestScreen);
        }
    }

    [Fact]
    public void KeyedCentersRetainAllMeasuredItemsAndOnlyLuxReplyStepsUseTheFixedAxisNames()
    {
        var result = new ObjectiveTestResult();
        var center = new OpticCenterTestResult
        {
            Key = "Panel", OptCenterXTilt = Item("OptCenterXTilt", 0), OptCenterYTilt = Item("OptCenterYTilt", 1),
            OptCenterRotation = Item("OptCenterRotation", 2), ImageCenterRotation = Item("ImageCenterRotation", 3),
            OptCenterX = Item("OptCenterX", 0), OptCenterY = Item("OptCenterY", 61.5)
        };
        center.OptCenterX.Unit = center.OptCenterY.Unit = "px";
        result.OpticCenterTestResults[center.Key] = center;
        Assert.All(CustomerRows(result), rows => Assert.Equal(
            new[] { "OptCenterXTilt", "OptCenterYTilt", "OptCenterRotation", "ImageCenterRotation", "OptCenterX", "OptCenterY" },
            rows.Select(row => row.TestItem)));
        var step = new ProjectARVRReuslt { FlowStatus = FlowStatus.Completed };
        ResultProcessResolver.Capture(step, new OpticCenterLuxProcess { Config = new() { Key = center.Key } });
        var reports = new[]
        {
            LuxCsvProjector.CollectRows(result, LuxCsvFormat.Current, [step]),
            SzCsvProjector.CollectRows(result, [step], UniformityDisplayFormat.Percentage)
        };
        foreach (var rows in reports)
        {
            Assert.Equal(new[] { "Tilt_x", "Tilt_y", "Rotation", "OptCenterX", "OptCenterY" }, rows.Select(row => row.TestItem));
            Assert.Equal("Panel,OptCenterX,0,px,0,0,pass", rows[3].ToCsvLine());
        }
    }

    [Fact]
    public void TypedCenterWithoutItsFixedCopyUsesTheCustomerAxisNamesAndLeavesOtherMetricsAlone()
    {
        var result = new ObjectiveTestResult();
        var x = Item("OptCenterXTilt", 0.75);
        var unrelated = Item("OtherMetric", 42);
        result.OpticCenterTestResults["Optical_Center"] = new()
        {
            OptCenterXTilt = x, OptCenterYTilt = Item("OptCenterYTilt", -0.25), OptCenterRotation = Item("OptCenterRotation", 1)
        };
        result.DynamicTestResults["Optical_Center"] = [unrelated];
        var resolver = new ObjectiveTestResultValueResolver(result);
        Assert.Same(x, resolver.Find("optical_center", "OptCenterXTilt"));
        Assert.Same(unrelated, resolver.Find("Optical_Center", "OtherMetric"));
        Assert.All(CustomerRows(result), rows =>
        {
            Assert.Equal("Optical_Center,Tilt_x,0.75,degree,0,0,pass", Assert.Single(rows, r => r.TestItem == "Tilt_x").ToCsvLine());
            Assert.Single(rows, r => r.TestScreen == "Optical_Center" && r.TestItem == "OtherMetric" && r.TestValue == "42");
        });
    }

    private static IReadOnlyList<ObjectiveTestCsvRow>[] CustomerRows(ObjectiveTestResult result) =>
    [
        LuxCsvProjector.CollectRows(result, LuxCsvFormat.Current),
        LuxCsvProjector.CollectRows(result, LuxCsvFormat.Legacy),
        SzCsvProjector.CollectRows(result, null, UniformityDisplayFormat.Percentage)
    ];

    [Theory]
    [InlineData(LuxCsvFormat.Current, "%", false, "P1")]
    [InlineData(LuxCsvFormat.Current, "%", false, "P_1")]
    [InlineData(LuxCsvFormat.Legacy, "", true, "P1")]
    [InlineData(LuxCsvFormat.Legacy, "", true, "P_1")]
    public void WhiteProjectionMatchesTheArchivedNamesUnitsAndFieldSelectionWithoutChangingMeasurements(LuxCsvFormat format, string uniformityUnit, bool includesDiagonal, string pointName)
    {
        var white = new W255TestResult
        {
            PoixyuvDatas = [new() { Name = pointName, Y = 123, x = 0.3, y = 0.4, u = 0.2, v = 0.5 }],
            LuminanceUniformity = Item("new-uniformity-name", 0.8, 0.9, 1),
            CenterLunimance = Item("new-center-name", 123),
            DiagonalFieldOfViewAngle = Item("diagonal", 42),
            CenterCIE1976ChromaticCoordinatesu = Item("u", 0.2)
        };
        IReadOnlyList<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(new() { W255TestResult = white }, format);
        ObjectiveTestCsvRow uniformity = Assert.Single(rows, row => row.TestItem == "Luminance_Uniformity(min_max_100)");
        Assert.Equal(("80", "90", "100", "fail", uniformityUnit),
            (uniformity.TestValue, uniformity.LowerLimit, uniformity.UpperLimit, uniformity.TestResult, uniformity.Unit));
        Assert.Equal(includesDiagonal, rows.Any(row => row.TestItem == "Diagonal_Field_of_View_Angle"));
        ObjectiveTestCsvRow point = Assert.Single(rows, row => row.TestItem == "P1(Lv)");
        Assert.Equal(("123", "cd/m^2", "pass", "0", "0"), (point.TestValue, point.Unit, point.TestResult, point.LowerLimit, point.UpperLimit));
        ObjectiveTestCsvRow average = Assert.Single(rows, row => row.TestItem == "Average_Luminance");
        Assert.Equal(("123", "pass"), (average.TestValue, average.TestResult));
        foreach (var (name, value) in new[] { ("P1(Cx)", "0.3"), ("P1(Cy)", "0.4"), ("P1(u')", "0.2"), ("P1(v')", "0.5") })
            Assert.Equal(value, Assert.Single(rows, row => row.TestItem == name).TestValue);
        Assert.Contains(rows, row => row.TestItem == "Center_CIE_1976Chromatic_Coordinates_u'" && row.TestValue == "0.2");
        Assert.DoesNotContain(rows, row => row.TestItem == "Center CIE_1976Chromatic_Coordinates_u'");
        Assert.Equal(includesDiagonal ? 57 : 56, rows.Count);
        Assert.DoesNotContain(rows, row => row.TestResult == "None");
        Assert.Equal(pointName, white.PoixyuvDatas[0].Name);
        Assert.Equal(0.8, white.LuminanceUniformity.Value);
        Assert.Equal(0.9, white.LuminanceUniformity.LowLimit);
        Assert.Equal("new-uniformity-name", white.LuminanceUniformity.Name);
    }

    [Fact]
    public void FixedWhiteReportsUseTheSavedAverageAndItsLimitsInsteadOfRecalculatingFromPoints()
    {
        var result = new ObjectiveTestResult
        {
            W255TestResult = new()
            {
                PoixyuvDatas = [new() { Name = "P_5", Y = 210 }],
                AverageLuminance = Item("AverageLuminance", 320, 300, 319)
            }
        };
        var reports = new[]
        {
            LuxCsvProjector.CollectRows(result, LuxCsvFormat.Current),
            LuxCsvProjector.CollectRows(result, LuxCsvFormat.Legacy),
            SzCsvProjector.CollectRows(result, null, UniformityDisplayFormat.Percentage)
        };
        Assert.All(reports, rows => Assert.Equal("W255,Average_Luminance,320,cd/m^2,300,319,fail",
            Assert.Single(rows, row => row.TestItem == "Average_Luminance").ToCsvLine()));
    }

    [Fact]
    public void WhiteAverageUsesMeasuredPoiAndDoesNotHideInvalidLuminance()
    {
        var white = new W255TestResult
        {
            PoixyuvDatas = Enumerable.Range(1, 9).Select(index => new PoixyuvData { Name = "P_" + index, Y = index * 100 }).ToList()
        };
        var result = new ObjectiveTestResult { W255TestResult = white };
        IReadOnlyList<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(result, LuxCsvFormat.Legacy);
        Assert.Equal("500", Assert.Single(rows, row => row.TestItem == "Average_Luminance").TestValue);
        for (int index = 1; index <= 9; index++)
            Assert.Equal((index * 100).ToString(), Assert.Single(rows, row => row.TestItem == $"P{index}(Lv)").TestValue);

        white.PoixyuvDatas[8].Y = double.NaN;
        ObjectiveTestCsvRow invalid = Assert.Single(LuxCsvProjector.CollectRows(result, LuxCsvFormat.Legacy), row => row.TestItem == "Average_Luminance");
        Assert.Equal(("", "fail"), (invalid.TestValue, invalid.TestResult));
    }

    [Theory]
    [InlineData(LuxCsvFormat.Current)]
    [InlineData(LuxCsvFormat.Legacy)]
    public void WhiteReportPrefersFirstExactPointOverAliasesAndKeepsFirstAliasOtherwise(LuxCsvFormat format)
    {
        var white = new W255TestResult
        {
            PoixyuvDatas =
            [
                new() { Name = "p_1", Y = 100, x = 0.12 },
                new() { Name = "\u00a0p_2\t", Y = 200, x = 0.24 },
                new() { Name = " P2 ", Y = 210, x = 0.25 },
                new() { Name = "P03", Y = 300 },
                new() { Name = "P10", Y = 400 },
                new() { Name = null!, Y = 500 },
                new() { Name = "P1", Y = 123, x = 0.34, y = 0.45, u = 0.21, v = 0.53 },
                new() { Name = "P1", Y = 900 },
            ],
        };

        var rows = LuxCsvProjector.CollectRows(new ObjectiveTestResult { W255TestResult = white }, format);

        Assert.Equal("123", ValueOf("P1(Lv)"));
        Assert.Equal("0.34", ValueOf("P1(Cx)"));
        Assert.Equal("0.45", ValueOf("P1(Cy)"));
        Assert.Equal("0.21", ValueOf("P1(u')"));
        Assert.Equal("0.53", ValueOf("P1(v')"));
        Assert.Equal("200", ValueOf("P2(Lv)"));
        Assert.Equal("0.24", ValueOf("P2(Cx)"));
        Assert.Equal("0", ValueOf("P3(Lv)"));
        Assert.Equal("341.625", ValueOf("Average_Luminance"));

        string ValueOf(string name) => Assert.Single(rows, row => row.TestItem == name).TestValue;
    }

    [Theory]
    [InlineData(LuxCsvFormat.Current, "P2_horizontal", "")]
    [InlineData(LuxCsvFormat.Legacy, "0.4F_LeftUp_horizontal", "%")]
    public void ArMtfProjectionChangesTheLegacyLabelsWithoutMultiplyingRawMtf(LuxCsvFormat format, string itemName, string unit)
    {
        var result = new ObjectiveTestResult
        {
            MTFHV048TestResults = [new MTFHV048TestResult { MTF_HV_H_LeftUp_0_4F = Item("new-name", 0.53, 0.4, 0) }]
        };
        IReadOnlyList<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(result, format, mtfPointFormat: LuxMtfPointFormat.Mtf048);
        Assert.Equal(54, rows.Count);
        ObjectiveTestCsvRow row = Assert.Single(rows, item => item.TestItem == itemName);
        Assert.Equal(("MTF", "0.53", "0.4", unit, "pass"), (row.TestScreen, row.TestValue, row.LowerLimit, row.Unit, row.TestResult));
        Assert.Contains(rows, item => item.TestItem.EndsWith("H1", StringComparison.Ordinal) && item.TestValue == "0" && item.TestResult == "pass");
        Assert.DoesNotContain(rows, item => item.TestResult == "None");
    }

    [Theory]
    [InlineData(true, LuxCsvFormat.Current, LuxMtfPointFormat.Mtf058, "P2", "")]
    [InlineData(true, LuxCsvFormat.Legacy, LuxMtfPointFormat.Mtf058, "0.5F_LeftUp", "%")]
    [InlineData(true, LuxCsvFormat.Legacy, LuxMtfPointFormat.Mtf048, "0.4F_LeftUp", "%")]
    [InlineData(false, LuxCsvFormat.Current, LuxMtfPointFormat.Mtf048, "P2", "")]
    [InlineData(false, LuxCsvFormat.Legacy, LuxMtfPointFormat.Mtf048, "0.4F_LeftUp", "%")]
    [InlineData(false, LuxCsvFormat.Legacy, LuxMtfPointFormat.Mtf058, "0.5F_LeftUp", "%")]
    public void MtfUsesItsOwnProcessPointKeysAndExportsOnlyTheSelectedLuxFields(bool is058, LuxCsvFormat format, LuxMtfPointFormat pointFormat, string prefix, string unit)
    {
        var horizontal = Item("horizontal", 0.58, 0.6, 0);
        var result = new ObjectiveTestResult();
        if (is058)
            result.DynamicMTFHV058TestResults["MTF-A"] = new() { MTF_HV_H_LeftUp_0_5F = horizontal };
        else
            result.MTFHV048TestResults.Add(new() { MTF_HV_H_LeftUp_0_4F = horizontal });
        var snapshot = MtfSnapshot(1, "{\"Name\":\" MTF-A \",\"Key_LeftUp_0_5F\":\"custom-inner\",\"Key_LeftUp_0_4F\":\"custom-inner\"}", new
        {
            MTFDetailViewReslut = new { MTFResult = new { resultChild = new[]
            {
                new { name = "custom-inner", childRects = new[]
                {
                    new { mtfValue = 0.61 }, new { mtfValue = 0.52 }, new { mtfValue = 0.63 }, new { mtfValue = 0.54 }
                } },
                new { name = "custom-inner", childRects = new[] { new { mtfValue = 0.99 }, new { mtfValue = 0.98 } } }
            } } }
        });
        if (!is058)
            snapshot.ProcessTypeFullName = typeof(MTFHV048Process).FullName;
        IReadOnlyList<ObjectiveTestCsvRow> rows;
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            rows = LuxCsvProjector.CollectRows(result, format, [snapshot], pointFormat);
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
        Assert.Equal(54, rows.Count);
        Assert.All(rows, row => Assert.Equal(is058 ? "MTF-A" : "MTF", row.TestScreen));
        foreach (var (component, value) in new[] { ("H1", "0.52"), ("V1", "0.61"), ("H2", "0.54"), ("V2", "0.63") })
        {
            ObjectiveTestCsvRow raw = Assert.Single(rows, row => row.TestItem == prefix + "_" + component);
            Assert.Equal((value, unit, "0", "0", "pass"), (raw.TestValue, raw.Unit, raw.LowerLimit, raw.UpperLimit, raw.TestResult));
        }
        ObjectiveTestCsvRow average = Assert.Single(rows, row => row.TestItem == prefix + "_horizontal");
        Assert.Equal(("0.58", "0.6", "fail"), (average.TestValue, average.LowerLimit, average.TestResult));
        Assert.DoesNotContain(rows, row => row.TestItem.StartsWith("MTF_HV_", StringComparison.Ordinal));
        Assert.Equal(0.58, horizontal.Value);
    }

    [Fact]
    public void Mtf058DoesNotReuseRawComponentsFromAnotherKeyOrAnOlderSnapshot()
    {
        var result = new ObjectiveTestResult();
        result.DynamicMTFHV058TestResults["MTF-A"] = new();
        result.MTFHV058TestResults.Add(new());
        var rawData = new
        {
            MTFDetailViewReslut = new { MTFResult = new { resultChild = new[]
            {
                new { name = "Center_0F", childRects = new[] { new { mtfValue = 0.7 }, new { mtfValue = 0.8 } } }
            } } }
        };
        var older = MtfSnapshot(1, "{\"Name\":\"MTF-A\"}", rawData);
        var other = MtfSnapshot(2, "{\"Name\":\"MTF-B\"}", rawData);
        var unnamed = MtfSnapshot(3, "{}", rawData);
        var latest = MtfSnapshot(4, "{\"Name\":\"MTF-A\"}", new { });
        latest.ViewResultJson = "{";
        IReadOnlyList<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(result, LuxCsvFormat.Legacy, [older, other, unnamed, latest]);
        Assert.Equal("0", Assert.Single(rows, row => row.TestScreen == "MTF-A" && row.TestItem == "0F_Center_H1").TestValue);
        Assert.Equal("0.8", Assert.Single(rows, row => row.TestScreen == "MTF0581" && row.TestItem == "0F_Center_H1").TestValue);
        Assert.Equal("0", Assert.Single(rows, row => row.TestScreen == "MTF0581" && row.TestItem == "0F_Center_H2").TestValue);
        Assert.DoesNotContain(rows, row => row.TestScreen == "MTF-B");
    }

    [Theory]
    [InlineData("MTF0581", "MTF0581", true)]
    [InlineData("MTF0581", "MTF0581", false)]
    [InlineData("VRMTFH", "MTF", true)]
    [InlineData("VRMTFV", "MTF", true)]
    public void Mtf058MatchesEachSnapshotByItsSourceKeyOrPosition(string key, string namedScreen, bool namedAfterUnnamed)
    {
        var result = new ObjectiveTestResult();
        result.MTFHV058TestResults.Add(new());
        result.DynamicMTFHV058TestResults[key] = new();

        ProjectARVRReuslt unnamed = MtfSnapshot(namedAfterUnnamed ? 1 : 2, "{}", RawComponents(0.2));
        ProjectARVRReuslt named = MtfSnapshot(namedAfterUnnamed ? 2 : 1, JsonConvert.SerializeObject(new { Name = key }), RawComponents(0.8));
        IReadOnlyList<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(result, LuxCsvFormat.Legacy, [unnamed, named]);

        Assert.Equal(
            [("MTF0581", "0.2"), (namedScreen, "0.8")],
            rows.Where(row => row.TestItem == "0F_Center_H1").Select(row => (row.TestScreen, row.TestValue)));

        static object RawComponents(double h1) => new
        {
            MTFDetailViewReslut = new { MTFResult = new { resultChild = new[]
            {
                new { name = "Center_0F", childRects = new[] { new { mtfValue = 0.1 }, new { mtfValue = h1 } } }
            } } }
        };
    }

    [Fact]
    public void BlackScreensKeepOneContrastPerScreenAcrossReportsAndLookup()
    {
        var result = new ObjectiveTestResult { BlackTestResult = new() { FOFOContrast = Item("FOFOContrast", 120000) } };
        result.BlackTestResults["Black"] = result.BlackTestResult;
        result.BlackTestResults["Black_2"] = new() { FOFOContrast = Item("FOFOContrast", 130000) };
        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(result))!;

        var reports = new[]
        {
            LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Current),
            LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Legacy),
            SzCsvProjector.CollectRows(saved, null, UniformityDisplayFormat.Percentage)
        };
        foreach (var rows in reports)
        {
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, row => row.TestScreen == "Black" && row.TestValue == "120000");
            Assert.Contains(rows, row => row.TestScreen == "Black_2" && row.TestValue == "130000");
        }

        var metrics = ObjectiveTestResultMetricCollector.Collect(saved);
        Assert.Contains(metrics, metric => metric.Header == "Black_2_FOFOContrast" && metric.Value == "130000");
        Assert.Equal(130000, new ObjectiveTestResultValueResolver(saved).Find("black_2", "FOFOContrast")!.Value);
    }

    [Theory]
    [InlineData(true, false, new[] { "W255=24" })]
    [InlineData(true, true, new[] { "W255=25", "W51=24" })]
    [InlineData(false, false, new[] { "W51=24" })]
    public void SavedW51AnglesAppearOncePerScreenInLuxAndSz(bool hasCompatibilityCopy, bool hasWhite, string[] expected)
    {
        const string horizontal = "Horizontal_Field_Of_View_Angle";
        var result = new ObjectiveTestResult();
        var w51 = new FieldOfViewTestResult { HorizontalFieldOfViewAngle = Item(horizontal, 24) };
        result.FieldOfViewTestResults["W51"] = w51;
        if (hasCompatibilityCopy)
            result.W51TestResult = FieldOfViewCompatibility.ToW51TestResult(w51);
        if (hasWhite)
            result.FieldOfViewTestResults["White"] = new() { HorizontalFieldOfViewAngle = Item(horizontal, 25) };

        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(result))!;
        var reports = new[]
        {
            LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Current),
            LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Legacy),
            SzCsvProjector.CollectRows(saved, null, UniformityDisplayFormat.Percentage)
        };
        foreach (var rows in reports)
            Assert.Equal(expected, rows.Where(row => row.TestItem == horizontal).Select(row => $"{row.TestScreen}={row.TestValue}"));
    }

    [Fact]
    public void KeyedWhiteAndFovReplaceCompatibilityCopiesInsteadOfExportingThemTwice()
    {
        var result = new ObjectiveTestResult
        {
            W255TestResult = new W255TestResult { PoixyuvDatas = [new() { Name = "P1", Y = 99 }] }
        };
        result.LuminanceChromaticityTestResults["White"] = new()
        {
            PoixyuvDatas = [new() { Name = "P1", Y = 200 }],
            LuminanceUniformity = new() { Name = "Luminance_uniformity(%)", TestValue = "85.0000", Unit = "%", Value = 0.85, LowLimit = 0.8 }
        };
        result.FieldOfViewTestResults["White"] = new() { HorizontalFieldOfViewAngle = Item("Fov", 45) };
        result.LuminanceChromaticityTestResults["Red"] = new() { PoixyuvDatas = [new() { Name = "P1", Y = 300 }] };
        IReadOnlyList<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(result, LuxCsvFormat.Current, luminanceUniformityFormat: UniformityDisplayFormat.Decimal);
        Assert.Equal("200", Assert.Single(rows, row => row.TestScreen == "W255" && row.TestItem == "P1(Lv)").TestValue);
        Assert.Equal("W255,Luminance_Uniformity(min_max_100),0.85,%,0.8,0,pass",
            Assert.Single(rows, row => row.TestScreen == "W255" && row.TestItem == "Luminance_Uniformity(min_max_100)").ToCsvLine());
        Assert.Equal("45", Assert.Single(rows, row => row.TestItem == "Horizontal_Field_Of_View_Angle").TestValue);
        Assert.Contains(rows, row => row.TestScreen == "Red" && row.TestItem == "P1(Lv)" && row.TestValue == "300");
        Assert.DoesNotContain(rows, row => row.TestScreen is "R255" or "G255" or "B255");
    }

    [Theory]
    [InlineData(CustomTestResultOutputProfile.LUX_Current_CSV, LuxMtfPointFormat.Mtf058)]
    [InlineData(CustomTestResultOutputProfile.LUX_Legacy_CSV, LuxMtfPointFormat.Mtf058)]
    [InlineData(CustomTestResultOutputProfile.LUX_Legacy_CSV, LuxMtfPointFormat.Mtf048)]
    public void CustomerEntryWritesOneSanitizedSnFileAndReplacesItOnTheNextCommand(CustomTestResultOutputProfile profile, LuxMtfPointFormat pointFormat)
    {
        string directory = Path.Combine(Path.GetTempPath(), "LuxCustomerExport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var item = Item("OptCenterRotation", 1);
            var context = new ObjectiveTestResultExportContext
            {
                Result = new()
                {
                    W255TestResult = new()
                    {
                        LuminanceUniformity = new() { Value = 1, TestValue = "100.0000", Unit = "%", LowLimit = 0.9, UpLimit = 1 }
                    },
                    OpticCenterTestResult = new() { Key = "OC,\"A\"", OptCenterRotation = item },
                    DistortionTestResult = new()
                    {
                        MaximumTiltDegrees = new() { Name = "MaximumTiltDegrees", Value = 1.505647, Unit = "°" }
                    },
                    MTFHV058TestResults = [new() { MTF_HV_H_LeftUp_0_5F = Item("mtf", 0.58) }]
                },
                SerialNumber = "SN/001", OutputDirectory = directory, BaseFileName = "daily-name-is-not-used", LuxMtfFormat = pointFormat,
                LuxLuminanceUniformityFormat = UniformityDisplayFormat.Decimal
            };
            string expected = Path.Combine(directory, "C_SN_001.csv");
            Assert.Equal(expected, CustomTestResultExportService.GetOutputPath(context, profile));
            Assert.Equal(expected, CustomTestResultExportService.Export(context, profile));
            string csv = File.ReadAllText(expected);
            string uniformityUnit = profile == CustomTestResultOutputProfile.LUX_Current_CSV ? "%" : "";
            Assert.Equal($"W255,Luminance_Uniformity(min_max_100),1,{uniformityUnit},0.9,1,pass",
                Assert.Single(File.ReadLines(expected), line => line.StartsWith("W255,Luminance_Uniformity(", StringComparison.Ordinal)));
            Assert.Contains("\"OC,\"\"A\"\"\",Rotation,1,degree,0,0,pass", csv, StringComparison.Ordinal);
            Assert.Contains("Distortion,MaximumTiltDegrees,1.505647,degree,0,0,pass", csv, StringComparison.Ordinal);
            Assert.DoesNotContain(",°,", csv, StringComparison.Ordinal);
            string mtfPrefix = profile == CustomTestResultOutputProfile.LUX_Current_CSV ? "P2"
                : pointFormat == LuxMtfPointFormat.Mtf048 ? "0.4F_LeftUp" : "0.5F_LeftUp";
            Assert.Contains($"MTF0581,{mtfPrefix}_horizontal,0.58,", csv, StringComparison.Ordinal);
            item.Value = 2;
            CustomTestResultExportService.Export(context, profile);
            Assert.Single(Directory.GetFiles(directory));
            Assert.DoesNotContain(",Rotation,1,", File.ReadAllText(expected), StringComparison.Ordinal);
            Assert.Contains(",Rotation,2,", File.ReadAllText(expected), StringComparison.Ordinal);
        }
        finally
        {
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void SzCustomerReportKeepsLuxCurrentLayoutWithSzWhiteLabelsAndMeasuredAnglesOnly()
    {
        var result = new ObjectiveTestResult
        {
            W255TestResult = new()
            {
                PoixyuvDatas = [new() { Name = "P_9", u = 0.2, v = 0.47 }],
                CenterCIE1976ChromaticCoordinatesu = Item("Center_CIE_1976Chromatic_Coordinates_u'", 0.21),
                CenterCIE1976ChromaticCoordinatesv = Item("Center_CIE_1976Chromatic_Coordinates_v'", 0.48),
                LuminanceUniformity = Item("LuminanceUniformity", 0.8, 0.9, 1)
            },
            MTFHV048TestResults = [new() { MTF_HV_H_LeftUp_0_4F = Item("mtf", 0.53, 0.4) }],
            RingGhostTestResults =
            {
                ["RingGhost"] = new()
                {
                    GMR1 = new() { Name = "GMR1", Value = 0.75, Unit = "%", UpLimit = 1 },
                    GMR2 = new() { Name = "GMR2", Value = 0.625, Unit = "%", UpLimit = 0.5 }
                }
            },
            DynamicTestResults = { ["LCA"] = [WhiteFrameChromaticAberrationProcess.CreateDeltaA(0.17, 0.18, new())] }
        };
        DirectoryInfo directory = Directory.CreateTempSubdirectory("SzCustomerExport-");
        string expectedPath = Path.Combine(directory.FullName, "C_SN_001.csv");
        try
        {
            var context = new ObjectiveTestResultExportContext
            {
                Result = result,
                SerialNumber = "SN/001",
                OutputDirectory = directory.FullName,
                BaseFileName = "daily-name-is-not-used",
                LuxMtfFormat = LuxMtfPointFormat.Mtf048,
                LuxLuminanceUniformityFormat = UniformityDisplayFormat.Decimal
            };

            Assert.Equal(expectedPath, CustomTestResultExportService.Export(context, CustomTestResultOutputProfile.LUX_Current_CSV));
            string[] luxLines = File.ReadAllLines(expectedPath);
            Assert.Equal(expectedPath, CustomTestResultExportService.GetOutputPath(context, CustomTestResultOutputProfile.SZ_CSV));
            Assert.Equal(expectedPath, CustomTestResultExportService.Export(context, CustomTestResultOutputProfile.SZ_CSV));
            string[] szLines = File.ReadAllLines(expectedPath);
            Assert.Contains("W255,Horizontal_Field_Of_View_Angle,0,degree,0,0,pass", luxLines);
            Assert.Contains("W255,Vertical_Field of_View_Angle,0,degree,0,0,pass", luxLines);
            var expected = luxLines.Where(line => !line.StartsWith("W255,Horizontal_Field_", StringComparison.Ordinal)
                && !line.StartsWith("W255,Vertical_Field ", StringComparison.Ordinal))
                .Select(line => line.Replace("u'", "u", StringComparison.Ordinal).Replace("v'", "v", StringComparison.Ordinal));
            Assert.Equal(expected, szLines);
            Assert.Contains("W255,P9(u),0.2,,0,0,pass", szLines);
            Assert.Contains("W255,P9(v),0.47,,0,0,pass", szLines);
            Assert.Contains("W255,Center_CIE_1976Chromatic_Coordinates_u,0.21,,0,0,pass", szLines);
            Assert.Contains("W255,Center_CIE_1976Chromatic_Coordinates_v,0.48,,0,0,pass", szLines);
            Assert.Equal("RingGhost,GMR1,0.75,%,0,1,pass", Assert.Single(szLines, line => line.StartsWith("RingGhost,GMR1,", StringComparison.Ordinal)));
            Assert.Equal("RingGhost,GMR2,0.625,%,0,0.5,fail", Assert.Single(szLines, line => line.StartsWith("RingGhost,GMR2,", StringComparison.Ordinal)));
            Assert.Equal("LCA,DeltaA,0.18,degree,0,0.18,fail", Assert.Single(szLines, line => line.StartsWith("LCA,DeltaA,", StringComparison.Ordinal)));
        }
        finally
        {
            foreach (FileInfo file in directory.GetFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(LuxCsvFormat.Current, "P")]
    [InlineData(LuxCsvFormat.Current, "P_")]
    [InlineData(LuxCsvFormat.Legacy, "P")]
    [InlineData(LuxCsvFormat.Legacy, "P_")]
    public void ActiveLuxFamiliesIncludeChessboardPoiSnapshotsAndKeepTheOriginalGroupAndMetricNames(LuxCsvFormat format, string pointPrefix)
    {
        var result = new ObjectiveTestResult
        {
            W51TestResult = new() { DiagonalFieldOfViewAngle = Item("Diagonal_Field_of_View_Angle", 46) },
            W255TestResult = new() { PoixyuvDatas = [new() { Name = "P1", Y = 123 }] },
            ChessboardTestResult = new() { ChessboardContrast = Item("old-copy", 999) },
            MTFHV048TestResults = [new() { MTF_HV_H_Center_0F = Item("mtf", 0.6) }],
            DistortionTestResult = new() { HorizontalTVDistortion = Item("HorizontalTVDistortion", 0.2) },
            OpticCenterTestResult = new() { OptCenterXTilt = Item("OptCenterXTilt", 1) }
        };
        var snapshot = new ProjectARVRReuslt
        {
            FlowStatus = FlowStatus.Completed,
            ProcessTypeFullName = typeof(ChessboardProcess).FullName,
            ViewResultJson = JsonConvert.SerializeObject(new
            {
                PoixyuvDatas = Enumerable.Range(1, 16).Select(index => new { Name = pointPrefix + index, Y = 10 * index }).ToArray(),
                ChessboardContrast = Item("database-contrast", 120)
            })
        };
        IReadOnlyList<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(result, format, [snapshot]);
        Assert.Contains(rows, row => row.TestScreen == "W255" && row.TestItem == "Diagonal_Field_of_View_Angle" && row.TestValue == "46");
        Assert.Contains(rows, row => row.TestScreen == "W255" && row.TestItem == "P1(Lv)" && row.TestValue == "123");
        foreach (int index in Enumerable.Range(1, 16))
            Assert.Contains(rows, row => row.TestScreen == "Chessborad_4x4" && row.TestItem == $"P{index}(Lv)" && row.TestValue == (10 * index).ToString(CultureInfo.InvariantCulture));
        Assert.DoesNotContain(rows, row => row.TestScreen == "Chessborad_4x4" && row.TestItem.StartsWith("P_", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.TestScreen == "Chessborad_4x4" && row.TestItem == "Contrast_radio" && row.TestValue == "120");
        Assert.DoesNotContain(rows, row => row.TestValue == "999");
        string mtfName = format == LuxCsvFormat.Current ? "P1_horizontal" : "0F_Center_horizontal";
        Assert.Contains(rows, row => row.TestScreen == "MTF" && row.TestItem == mtfName && row.TestValue == "0.6");
        Assert.Contains(rows, row => row.TestScreen == "Distortion" && row.TestItem == "SMIA_TV_Distortion_Horizontal" && row.TestValue == "0.2");
        Assert.Contains(rows, row => row.TestScreen == "Optical_Center" && row.TestItem == "Tilt_x" && row.TestValue == "1");
        Assert.All(rows, row => Assert.Contains(row.TestResult, new[] { "pass", "fail" }));
    }

    [Fact]
    public void PoiOutputUsesDefaultLimitsAndDoesNotExportNoneAsAStatusOrUnit()
    {
        var result = new ObjectiveTestResult();
        result.DynamicPoixyuvDatas["POI_A"] = [new() { Name = "P1", Y = 123, x = 0.3, y = 0.4, u = 0.2, v = 0.5 }];
        IReadOnlyList<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(result, LuxCsvFormat.Current);
        Assert.Equal(5, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal("pass", row.TestResult);
            Assert.Equal("0", row.LowerLimit);
            Assert.Equal("0", row.UpperLimit);
            Assert.NotEqual("None", row.Unit);
        });
    }

    [Fact]
    public void ExistingCustomerConfigurationKeepsItsFormatAndExportOptionsStayFrozenDuringAsyncCleanup()
    {
        var config = JsonConvert.DeserializeObject<ViewResultManagerConfig>("{\"IsSaveCustomXlsx\":true,\"CustomOutputProfile\":0,\"CustomXlsxSavePath\":\"old-directory\"}")!;
        Assert.True(config.ShowCustomProjectName);
        Assert.False(config.ShowLuxMtfFormat);
        Assert.False(config.ShowLuxLuminanceUniformityFormat);
        Assert.Equal(LuxMtfPointFormat.Mtf058, config.LuxMtfFormat);
        Assert.Equal(UniformityDisplayFormat.Percentage, config.LuxLuminanceUniformityFormat);
        var options = CustomTestResultExportOptions.Capture(config);
        config.CustomOutputProfile = CustomTestResultOutputProfile.LUX_Current_CSV;
        config.CustomXlsxSavePath = "new-directory";
        Assert.False(config.ShowCustomProjectName);
        Assert.Equal(CustomTestResultOutputProfile.金星1_0光机抽检规格_视彩成像色度计, options.Profile);
        Assert.Equal("old-directory", options.Directory);
        Assert.True(CustomTestResultExportService.IsLuxProfile(config.CustomOutputProfile));
        Assert.False(CustomTestResultExportService.IsLuxProfile(options.Profile));
        Assert.False(config.ShowLuxMtfFormat);
        Assert.True(config.ShowLuxLuminanceUniformityFormat);
        config.CustomOutputProfile = CustomTestResultOutputProfile.LUX_Legacy_CSV;
        Assert.True(config.ShowLuxMtfFormat);
        Assert.True(config.ShowLuxLuminanceUniformityFormat);
        config.LuxMtfFormat = LuxMtfPointFormat.Mtf048;
        config.LuxLuminanceUniformityFormat = UniformityDisplayFormat.Decimal;
        string saved = JsonConvert.SerializeObject(config);
        var restored = JsonConvert.DeserializeObject<ViewResultManagerConfig>(saved)!;
        Assert.Equal(LuxMtfPointFormat.Mtf048, restored.LuxMtfFormat);
        Assert.Equal(UniformityDisplayFormat.Decimal, restored.LuxLuminanceUniformityFormat);
        var luxOptions = CustomTestResultExportOptions.Capture(config);
        config.LuxMtfFormat = LuxMtfPointFormat.Mtf058;
        config.LuxLuminanceUniformityFormat = UniformityDisplayFormat.Percentage;
        Assert.Equal(LuxMtfPointFormat.Mtf048, luxOptions.LuxMtfFormat);
        Assert.Equal(UniformityDisplayFormat.Decimal, luxOptions.LuxLuminanceUniformityFormat);
        config.IsSaveCustomXlsx = false;
        Assert.False(config.ShowLuxMtfFormat);
        Assert.False(config.ShowLuxLuminanceUniformityFormat);
        Assert.DoesNotContain(nameof(config.ShowCustomProjectName), JsonConvert.SerializeObject(config), StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(config.ShowLuxMtfFormat), saved, StringComparison.Ordinal);
    }

    [Fact]
    public void SzReportProfilePersistsAndExposesTheCurrentCsvOptions()
    {
        const CustomTestResultOutputProfile profile = CustomTestResultOutputProfile.SZ_CSV;
        Assert.Equal(profile, Assert.Single(Enum.GetValues<CustomTestResultOutputProfile>(),
            candidate => candidate.ToString().StartsWith("SZ_", StringComparison.Ordinal)));
        Assert.True(CustomTestResultExportService.IsCustomerCsvProfile(profile));
        Assert.False(CustomTestResultExportService.IsLuxProfile(profile));
        var config = new ViewResultManagerConfig
        {
            IsSaveCustomXlsx = true,
            CustomOutputProfile = profile,
            LuxMtfFormat = LuxMtfPointFormat.Mtf048,
            LuxLuminanceUniformityFormat = UniformityDisplayFormat.Decimal,
            CustomXlsxSavePath = "customer-reports",
            CsvSavePath = "results"
        };
        var restored = JsonConvert.DeserializeObject<ViewResultManagerConfig>(JsonConvert.SerializeObject(config))!;

        Assert.Equal(profile, restored.CustomOutputProfile);
        Assert.False(restored.ShowCustomProjectName);
        Assert.False(restored.ShowLuxMtfFormat);
        Assert.True(restored.ShowLuxLuminanceUniformityFormat);
        var options = CustomTestResultExportOptions.Capture(restored);
        Assert.Equal(profile, options.Profile);
        Assert.Equal(LuxMtfPointFormat.Mtf048, options.LuxMtfFormat);
        Assert.Equal(UniformityDisplayFormat.Decimal, options.LuxLuminanceUniformityFormat);
        Assert.Equal("customer-reports", options.Directory);
        Assert.Equal("results", CustomTestResultExportOptions.Capture(restored, useResultDirectory: true).Directory);
    }

    private static ObjectiveTestItem Item(string name, double value, double min = 0, double max = 0) =>
        new() { Name = name, Value = value, LowLimit = min, UpLimit = max };

    private static ProjectARVRReuslt MtfSnapshot(int id, string configJson, object result) => new()
    {
        Id = id,
        FlowStatus = FlowStatus.Completed,
        ProcessTypeFullName = typeof(MTFHV058Process).FullName,
        ProcessConfigJson = configJson,
        ViewResultJson = JsonConvert.SerializeObject(result)
    };
}
