using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.OpticCenter;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Tests;

public sealed class DragGhostProcessTests
{
    internal const string HistoricalProcessType = "ProjectARVRPro.Process.Ghost.DragGhostProcess";
    private const string SavedResult = """
        {
          "OutputKey": "LeftGhost",
          "Status": "FAIL",
          "Error": "",
          "SourceMasterId": 42,
          "CenterRegion": { "Name": "Center", "X": 10, "Y": 20, "Width": 7, "Height": 7, "IsCircle": false },
          "UpperRegion": { "Name": "Above", "X": 30, "Y": 40, "Width": 6, "Height": 6, "IsCircle": true },
          "CenterLuminance": { "Name": "中央色块亮度", "Value": 80, "TestValue": "80", "Unit": "nit", "TestResult": true },
          "UpperLuminance": { "Name": "上方 ROI 亮度", "Value": 2, "TestValue": "2", "Unit": "nit", "TestResult": true },
          "LuminanceRatio": { "Name": "拖影亮度比", "Value": 2.5, "TestValue": "2.5", "Unit": "%", "UpLimit": 2, "TestResult": false }
        }
        """;

    [Fact]
    public void HistoricalResultRetainsDetailAndSavedRegionsWithoutAnActiveProcessor()
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            ProjectARVRReuslt step = CreateStep(1, SavedResult);
            var otherProcess = new OpticCenterProcess();
            var currentMapping = new ProcessMeta { FlowTemplate = step.Model, Process = otherProcess };
            IProcess? viewer = ResultProcessResolver.ResolveForRender(step, [otherProcess], [currentMapping]);

            Assert.NotNull(viewer);
            Assert.NotSame(otherProcess, viewer);
            using var imageView = new ImageView();
            var context = new IProcessExecutionContext { ImageView = imageView, Result = step };
            viewer.Render(context);
            var text = new Paragraph();
            viewer.GenText(context, text, Brushes.Black, 12);

            Assert.Contains("拖影亮度比  2.5%  FAIL", new TextRange(text.ContentStart, text.ContentEnd).Text);
            var rectangle = Assert.Single(imageView.ImageShow.Visuals.OfType<DVRectangleText>());
            Assert.Equal(new Rect(10, 20, 7, 7), rectangle.Attribute.Rect);
            Assert.Equal("Center", rectangle.Attribute.Text);
            var circle = Assert.Single(imageView.ImageShow.Visuals.OfType<DVCircleText>());
            Assert.Equal(new Point(33, 43), circle.Center);
            Assert.Equal(3d, circle.Radius);
            Assert.Equal("Above", circle.Attribute.Text);
        });
    }

    [Fact]
    public void HistoricalCsvKeepsStepRowsAndUsesTheLatestMeasurementForBatchMetrics()
    {
        ProjectARVRReuslt measured = CreateStep(1, SavedResult);
        ProjectARVRReuslt missing = CreateStep(2, """
            {"OutputKey":"LeftGhost","Status":"DATA_ERROR","Error":"旧版实测亮度无效。"}
            """);
        var reader = new ProjectARVRResultCsvExporter.FlowCsvReader([]);

        var rows = reader.CollectRows([missing, measured]);

        Assert.Equal(6, rows.Count);
        Assert.All(rows, row => Assert.Equal("LeftGhost", row.TestScreen));
        Assert.Equal(new ObjectiveTestCsvRow("LeftGhost", "拖影亮度比", "2.5", "2.5", "%", "", "2", "FAIL"), rows[2]);
        Assert.All(rows.Skip(3), row => Assert.Equal("DATA_ERROR", row.TestResult));
        var metrics = reader.CollectMetrics([measured, missing], out _);
        Assert.Equal(3, metrics.Count);
        Assert.All(metrics, metric => Assert.Empty(metric.Value));
    }

    private static ProjectARVRReuslt CreateStep(int id, string resultJson) => new()
    {
        Id = id,
        Model = "GhostFlow",
        ProcessTypeFullName = HistoricalProcessType,
        ProcessConfigJson = """{"AutoDetect":true,"OutputKey":"LeftGhost","RecipeConfig":{"UpperLimitPercent":2}}""",
        ViewResultJson = resultJson,
    };
}
