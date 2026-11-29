using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.POI;
using SqlSugar;
using System.Globalization;
using System.IO;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Tests;

public sealed class PoiDynamicProcessTests
{
    [Fact]
    public void ResultTextKeepsPointOrderFormattingAndLineBreaks()
    {
        using var batch = new PoiBatch();
        var context = batch.CreateContext();
        context.Result.ViewResultJson = JsonConvert.SerializeObject(new PoiDynamicTestResult
        {
            PoixyuvDatas =
            [
                new() { Name = "Top\r\nCenter\rPeak", X = 1.25, Y = -2.5, Z = 3.75, x = 0.25,
                    y = 0.5, u = 0.75, v = 1, CCT = 4_200, Wave = 610.5 },
                new() { Name = "Bottom", Y = 2 },
            ],
        });
        var process = new PoiDynamicProcess();
        process.Config.Name = "  Panel  ";
        process.Config.ShowConfig = "F2";

        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            CultureInfo previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var paragraph = new Paragraph();

                process.GenText(context, paragraph, Brushes.Goldenrod, 15.5);

                Run[] lines = paragraph.Inlines.OfType<Run>().ToArray();
                Assert.Equal(
                    [
                        "Panel 关注点结果", "Top", "Center",
                        "Peak X:1,25 Y:-2,50 Z:3,75 x:0,25 y:0,50 u:0,75 v:1,00 cct:4200,00 wave:610,50",
                        "Bottom X:0,00 Y:2,00 Z:0,00 x:0,00 y:0,00 u:0,00 v:0,00 cct:0,00 wave:0,00",
                        string.Empty,
                    ],
                    lines.Select(run => run.Text));
                Assert.Equal(lines.Length - 1, paragraph.Inlines.OfType<LineBreak>().Count());
                Assert.All(lines, run =>
                {
                    Assert.Same(Brushes.Goldenrod, run.Foreground);
                    Assert.Equal(15.5, run.FontSize);
                });
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        });
    }

    [Theory]
    [InlineData("front", false)]
    [InlineData("", true)]
    public async Task TemplateFilterSelectsOnlyMatchingXyzPoints(string templateName, bool includeOtherTemplates)
    {
        using var batch = new PoiBatch();
        batch.Add("Camera FRONT set", ViewResultAlgType.POI_XYZ, "Front", 42);
        batch.Add("Camera BACK set", ViewResultAlgType.POI_XYZ, "Back", 75);
        batch.Add(null, ViewResultAlgType.POI_XYZ, "Legacy", 31);
        batch.Add("Camera FRONT set", ViewResultAlgType.POI_Y, "Luminance-only", 100);

        var process = new PoiDynamicProcess();
        process.Config.TemplateName = templateName;
        process.Config.Name = "Panel";
        var context = batch.CreateContext();

        Assert.True(await process.Execute(context));

        var expectedNames = includeOtherTemplates ? new[] { "Back", "Front", "Legacy" } : new[] { "Front" };
        var aggregate = context.ObjectiveTestResult.DynamicPoixyuvDatas["Panel"];
        Assert.Equal(expectedNames, aggregate.Select(point => point.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(42d, Assert.Single(aggregate, point => point.Name == "Front").Y);
        var snapshot = JsonConvert.DeserializeObject<PoiDynamicTestResult>(context.Result.ViewResultJson!)!;
        Assert.Equal(aggregate.Select(point => point.Name), snapshot.ViewPoixyuvDatas.Select(point => point.Name));
        Assert.Equal(aggregate.Select(point => point.Name), snapshot.PoixyuvDatas.Select(point => point.Name));
    }

    [Theory]
    [InlineData("missing", true)]
    [InlineData("front", true)]
    [InlineData("front", false)]
    public async Task EmptyFilteredMeasurementHonorsTheConfiguredPolicy(string templateName, bool failWhenEmpty)
    {
        using var batch = new PoiBatch();
        batch.Add("Camera FRONT set", ViewResultAlgType.POI_XYZ);
        batch.Add("Camera BACK set", ViewResultAlgType.POI_XYZ, "Unrelated", 75);

        var process = new PoiDynamicProcess();
        process.Config.TemplateName = templateName;
        process.Config.Name = "Panel";
        process.Config.FailWhenEmpty = failWhenEmpty;
        var context = batch.CreateContext();
        context.Result.ViewResultJson = "old snapshot";
        var aggregate = context.ObjectiveTestResult.DynamicPoixyuvDatas;
        aggregate["Panel"] = [new PoixyuvData { Name = "Old" }];
        aggregate["Other"] = [new PoixyuvData { Name = "Keep" }];

        Assert.Equal(!failWhenEmpty, await process.Execute(context));

        Assert.Equal("Keep", Assert.Single(aggregate["Other"]).Name);
        Assert.Equal(!failWhenEmpty, context.Result.Result);
        Assert.Equal(!failWhenEmpty, context.ObjectiveTestResult.TotalResult);
        if (failWhenEmpty)
        {
            Assert.False(aggregate.ContainsKey("Panel"));
            Assert.Null(context.Result.ViewResultJson);
            Assert.Contains(templateName, context.Result.Msg);
        }
        else
        {
            Assert.Empty(aggregate["Panel"]);
            var snapshot = JsonConvert.DeserializeObject<PoiDynamicTestResult>(context.Result.ViewResultJson!)!;
            Assert.Empty(snapshot.ViewPoixyuvDatas);
            Assert.Empty(snapshot.PoixyuvDatas);
        }
    }

    private sealed class PoiBatch : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-dynamic-poi-");

        internal PoiBatch()
        {
            using var database = Open();
            database.CodeFirst.InitTables(typeof(MeasureResultImgModel), typeof(AlgResultMasterModel), typeof(PoiPointResultModel));
        }

        private SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(directory.FullName, "batch.db")};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        internal IProcessExecutionContext CreateContext() => new(Open)
        {
            Batch = new MeasureBatchModel { Id = 1 },
            Result = new ProjectARVRReuslt(),
            ObjectiveTestResult = new ObjectiveTestResult(),
        };

        internal void Add(string? templateName, ViewResultAlgType type, string? pointName = null, double luminance = 0)
        {
            using var database = Open();
            int masterId = database.Insertable(new AlgResultMasterModel
            {
                BatchId = 1, ImgFileType = type, TName = templateName, ResultCode = 0, CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
            if (pointName == null)
                return;

            database.Insertable(new PoiPointResultModel
            {
                Pid = masterId, PoiId = 1, PoiName = pointName, PoiX = 1, PoiY = 1, PoiWidth = 3, PoiHeight = 3,
                Value = JsonConvert.SerializeObject(new { X = 1, Y = luminance, Z = 1, x = 0.3, y = 0.4, u = 0.2, v = 0.4 }),
            }).ExecuteCommand();
        }

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }
}
