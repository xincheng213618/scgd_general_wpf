using ColorVision.Engine.FlowProcessing;
using Newtonsoft.Json;
using ProjectARVRPro.Exports.Sz;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.Uniformity;

namespace ProjectARVRPro.Tests;

public sealed class SzCsvProjectorTests
{
    [Theory]
    [InlineData(null, "W255")]
    [InlineData("White", "W255")]
    [InlineData("FOV_Green", "FOV_Green")]
    public void ThreeMeasuredAnglesUseTheConfiguredScreenAndPreserveMeasuredZero(string? independentKey, string screen)
    {
        var result = new ObjectiveTestResult { W255TestResult = new() };
        var horizontal = new ObjectiveTestItem { Value = 24.1, LowLimit = 23.5, UpLimit = 24.5 };
        var vertical = new ObjectiveTestItem { Value = 0, TestValue = "0.0000" };
        var diagonal = new ObjectiveTestItem { Value = 30.1, LowLimit = 29.5, UpLimit = 30.5 };
        if (independentKey == null)
        {
            result.W255TestResult.HorizontalFieldOfViewAngle = horizontal;
            result.W255TestResult.VerticalFieldOfViewAngle = vertical;
            result.W255TestResult.DiagonalFieldOfViewAngle = diagonal;
        }
        else
        {
            result.FieldOfViewTestResults[independentKey] = new FieldOfViewTestResult
            {
                HorizontalFieldOfViewAngle = horizontal,
                VerticalFieldOfViewAngle = vertical,
                DiagonalFieldOfViewAngle = diagonal
            };
        }

        var rows = SzCsvProjector.CollectRows(result, null, UniformityDisplayFormat.Percentage);
        var angles = rows.Where(row => row.TestItem.EndsWith("View_Angle", StringComparison.Ordinal));
        Assert.Equal(new[]
        {
            $"{screen},Horizontal_Field_Of_View_Angle,24.1,degree,23.5,24.5,pass",
            $"{screen},Vertical_Field of_View_Angle,0,degree,0,0,pass",
            $"{screen},Diagonal_Field_of_View_Angle,30.1,degree,29.5,30.5,pass"
        }, angles.Select(row => row.ToCsvLine()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhiteExtremaUseSavedItemsAndSkipMissingLegacyValues(bool keyed)
    {
        string legacySnapshot = keyed
            ? """{"LuminanceChromaticityTestResults":{"White":{"PoixyuvDatas":[{"Name":"P1","Y":250}]}}}"""
            : """{"W255TestResult":{"PoixyuvDatas":[{"Name":"P1","Y":250}]}}""";
        var result = JsonConvert.DeserializeObject<ObjectiveTestResult>(legacySnapshot)!;
        var legacyRows = SzCsvProjector.CollectRows(result, null, UniformityDisplayFormat.Percentage);
        Assert.Contains(legacyRows, row => row.TestScreen == "W255" && row.TestItem == "P1(Lv)");
        Assert.DoesNotContain(legacyRows, row => row.TestItem is "Maximum_Luminance" or "Minimum_Luminance");

        var maximum = new ObjectiveTestItem { Name = "MaximumLuminance", Value = 501.5, Unit = "nit", LowLimit = 400, UpLimit = 600 };
        var minimum = new ObjectiveTestItem { Name = "MinimumLuminance", Value = 0, TestValue = "0.0000", Unit = "nit", LowLimit = 0.025, UpLimit = 100 };
        if (keyed)
        {
            var white = result.LuminanceChromaticityTestResults["White"];
            white.MaximumLuminance = maximum;
            white.MinimumLuminance = minimum;
        }
        else
        {
            result.W255TestResult.MaximumLuminance = maximum;
            result.W255TestResult.MinimumLuminance = minimum;
        }

        var rows = SzCsvProjector.CollectRows(result, null, UniformityDisplayFormat.Percentage);
        Assert.Equal("W255,Maximum_Luminance,501.5,cd/m^2,400,600,pass",
            Assert.Single(rows, row => row.TestItem == "Maximum_Luminance").ToCsvLine());
        Assert.Equal("W255,Minimum_Luminance,0,cd/m^2,0.025,100,fail",
            Assert.Single(rows, row => row.TestItem == "Minimum_Luminance").ToCsvLine());
    }

    [Theory]
    [InlineData(7, true, "7")]
    [InlineData(0, true, "0")]
    [InlineData(7, false, "")]
    public void ChessboardExportUsesSpatialGroupsAndLeavesUnrecoverableAveragesBlank(double dark, bool hasPositions, string expectedBlack)
    {
        var points = Enumerable.Range(0, 16).Reverse().Select(index => new
        {
            Name = $"P_{index + 1}",
            Y = (index / 4 + index % 4) % 2 == 0 ? dark : 420d,
            Point = hasPositions ? new { PixelX = index % 4, PixelY = index / 4 } : null
        });
        var step = new ProjectARVRReuslt
        {
            FlowStatus = FlowStatus.Completed,
            ProcessTypeFullName = typeof(ChessboardProcess).FullName,
            ViewResultJson = JsonConvert.SerializeObject(new
            {
                PoixyuvDatas = points,
                ChessboardContrast = new ObjectiveTestItem { Value = 60, LowLimit = 50 }
            })
        };

        var rows = SzCsvProjector.CollectRows(new(), [step], UniformityDisplayFormat.Percentage);
        var white = Assert.Single(rows, row => row.TestItem == "Average_White_Lunimance");
        var black = Assert.Single(rows, row => row.TestItem == "Average_Black_Lunimance");
        Assert.Equal(hasPositions ? "420" : "", white.TestValue);
        Assert.Equal(expectedBlack, black.TestValue);
        Assert.Equal(hasPositions ? "pass" : "fail", black.TestResult);
        Assert.Contains(rows, row => row.ToCsvLine() == "Chessborad_4x4,Contrast_radio,60,,50,0,pass");
    }
}
