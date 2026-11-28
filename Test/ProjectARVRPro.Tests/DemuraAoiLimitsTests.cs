using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Sensor.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.DemuraAOI;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class DemuraAoiLimitsTests
{
    [Theory]
    [InlineData(true, true, 0, 0, 0, true)]
    [InlineData(true, true, 1, 0, 0, false)]
    [InlineData(true, false, 1, 0, 0, false)]
    [InlineData(false, true, 1, 0, 0, true)]
    [InlineData(true, true, 1, 1, 0, true)]
    [InlineData(true, true, 0, 1, -1, false)]
    public async Task BlackBrightCountUsesRecipeBoundsInJudgmentAndCsv(bool enabled, bool enforce, int brightCount, int maximum,
        int bias, bool expectedPass)
    {
        const int batchId = 37;
        const string metric = "BlackBrightCount";
        DirectoryInfo fixture = Directory.CreateTempSubdirectory("ProjectARVRPro-DemuraAoiLimits-");
        try
        {
            string payloadPath = Path.Combine(fixture.FullName, "black-result.json");
            File.WriteAllText(payloadPath, JsonConvert.SerializeObject(new { BrightCount = brightCount, GradeLevel = "OK" }));
            using (var db = Open())
            {
                db.CodeFirst.InitTables(typeof(MeasureResultImgModel), typeof(AlgResultMasterModel), typeof(AlgResultPoiCieFileModel),
                    typeof(DetailCommonModel), typeof(SensorResultEntity), typeof(SpectumResultEntity));
                int masterId = db.Insertable(new AlgResultMasterModel
                {
                    BatchId = batchId,
                    ImgFileType = ViewResultAlgType.OLED_DetectBrightPixelsForBlackScreen,
                    ResultCode = 0,
                    CreateDate = DateTime.UnixEpoch,
                }).ExecuteReturnIdentity();
                db.Insertable(new DetailCommonModel { PId = masterId, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = payloadPath }) })
                    .ExecuteCommand();
            }

            var process = new DemuraAoiProcess { Config = new() { EnforceResult = enforce, RequireW255 = false, RequireAoiGrading = false } };
            process.Config.RecipeConfig.BlackBrightCount = new(0, maximum, enabled) { B = bias };
            var context = new IProcessExecutionContext(Open) { Batch = new() { Id = batchId }, Result = new() { Result = true }, ObjectiveTestResult = new() };

            Assert.True(await process.Execute(context));

            var snapshot = JsonConvert.DeserializeObject<DemuraAoiTestResult>(context.Result.ViewResultJson)!;
            Assert.Equal((expectedPass ? DemuraAoiOutcome.Pass : DemuraAoiOutcome.SpecificationNg).ToString(), snapshot.Outcome);
            Assert.Empty(snapshot.DataErrors);
            Assert.Equal(expectedPass || !enforce, context.Result.Result);
            Assert.Equal(expectedPass || !enforce, context.ObjectiveTestResult.TotalResult);
            var item = Assert.Single(context.ObjectiveTestResult.DynamicTestResults[process.Config.Name], item => item.Name == metric);
            Assert.Equal(brightCount + bias, item.Value);
            Assert.Equal(expectedPass, item.TestResult);
            Assert.Equal(expectedPass, Assert.Single(ObjectiveTestItemCollector.CollectFromJson(context.Result.ViewResultJson), item => item.Name == metric).TestResult);

            string verdict = expectedPass ? "pass" : "fail";
            var row = Assert.Single(process.GetObjectiveCsvRows(context.Result), row => row.TestItem == metric);
            Assert.Equal(FormattableString.Invariant($"DemuraAOI,{metric},{brightCount + bias},count,0,{maximum},{verdict}"), row.ToCsvLine());
            using var reader = new StringReader(context.Result.ViewResultJson!);
            context.Result.CsvJsonReader = reader;
            Assert.Equal(row, Assert.Single(process.GetObjectiveCsvRows(context.Result), row => row.TestItem == metric));

            string exportPath = Path.Combine(fixture.FullName, "summary.csv");
            ObjectiveTestResultCsvExporter.ExportToCsv(context.ObjectiveTestResult, exportPath);
            Assert.Contains(row.ToCsvLine(), File.ReadLines(exportPath));
        }
        finally
        {
            foreach (FileInfo file in fixture.EnumerateFiles()) file.Delete();
            fixture.Delete();
        }

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(fixture.FullName, "batch.db")};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });
    }

    [Fact]
    public void EnabledNonFiniteLimitsOrMeasurementsFailAndLegacyZeroBoundsRemainUnbounded()
    {
        var data = new DemuraAoiParseResult { Black = new() { GradeLevel = "OK", BrightCount = 1 } };
        var recipe = new DemuraAoiRecipeConfig { BlackBrightCount = new(0, 0, true) { Fix = double.NaN } };
        Assert.Equal(DemuraAoiOutcome.SpecificationNg, DemuraAoiEvaluator.Evaluate(data, recipe).Outcome);
        recipe.BlackBrightCount = new(0, double.PositiveInfinity, true);
        Assert.Equal(DemuraAoiOutcome.SpecificationNg, DemuraAoiEvaluator.Evaluate(data, recipe).Outcome);

        var legacy = new ObjectiveTestItem { Value = 10 };
        string json = JsonConvert.SerializeObject(legacy);
        Assert.DoesNotContain(nameof(ObjectiveTestItem.UseExplicitLimits), json);
        Assert.True(JsonConvert.DeserializeObject<ObjectiveTestItem>(json)!.TestResult);
    }
}
