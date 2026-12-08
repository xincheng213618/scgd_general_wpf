using ColorVision.Algorithms;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.ImageEditor.Algorithms;
using Newtonsoft.Json;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.OpticCenter;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class WhiteFrameChromaticAberrationProcessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsCurrentAndLegacyWhiteFrameRows(bool legacy)
    {
        string path = Path.GetTempFileName();
        try
        {
            var batch = new MeasureBatchModel { Id = 31 };
            using var db = Open();
            db.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(DetailCommonModel));
            int masterId = db.Insertable(new AlgResultMasterModel
            {
                BatchId = batch.Id, ImgFileType = ViewResultAlgType.WhiteFrameChromaticAberration, ResultCode = 0,
                version = legacy ? "LocalWhiteFrameChromaticAberrationV1" : LocalWhiteFrameChromaticAberrationNode.ResultVersion,
                CreateDate = new DateTime(2026, 1, 1)
            }).ExecuteReturnIdentity();
            var measurement = new WhiteFrameChromaticAberrationResult(100, 80, 39.5, 36, 43, 8, 100, 60, 49.5,
                new(20, 80, -15, 15), new(20, 80, -15, 15), new(19, 80, -15.12, 15));
            db.Insertable(new DetailCommonModel { PId = masterId, ResultJson = AlgorithmJson.ToElement(measurement).GetRawText() }).ExecuteCommand();
            var context = new IProcessExecutionContext(Open) { Batch = batch, Result = new(), ObjectiveTestResult = new() };
            var process = new WhiteFrameChromaticAberrationProcess();
            Assert.True(await process.Execute(context), context.Result.Msg);
            var result = Assert.Single(context.ObjectiveTestResult.DynamicTestResults["LCA"]);
            Assert.Equal(0.12, result.Value, 8);
            Assert.True(result.TestResult);
        }
        finally { File.Delete(path); }

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite,
            InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true
        });
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("OverTime")]
    [InlineData("Canceled")]
    public void FailedRetestReplacesSameSnPassAndSurvivesNextExport(string terminalEvent)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        var process = new WhiteFrameChromaticAberrationProcess();
        var pass = WhiteFrameChromaticAberrationProcess.CreateDeltaA(0.12, 0, new());
        var result = new ObjectiveTestResult { DynamicTestResults = { ["LCA"] = [pass] } };
        var context = new ObjectiveTestResultExportContext { Result = result, SerialNumber = "A1", BaseFileName = "A1", OutputDirectory = dir };
        var exporter = new LuxCsvExporter(LuxCsvFormat.Current);
        try
        {
            string path = exporter.Export(context);
            Assert.Contains("LCA,DeltaA,0.12,degree,0,0.18,pass", File.ReadAllLines(path));
            Assert.True(ARVRWindow.PrepareLuxFlowReport(terminalEvent, process, result));
            exporter.Export(context);
            const string failed = "LCA,DeltaA,,degree,0,0.18,fail";
            Assert.Equal(failed, Assert.Single(File.ReadAllLines(path), row => row.StartsWith("LCA,")));
            Assert.False(result.TotalResult);
            var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(result))!;
            Assert.True(saved.DynamicTestResults["LCA"].Single().MeasurementUnavailable);
            result.DynamicTestResults["OTHER"] = [new() { Name = "OK", Value = 3, Unit = "px", UpLimit = 4 }];
            Assert.True(ARVRWindow.PrepareLuxFlowReport("Completed", null, result));
            exporter.Export(context);
            Assert.Contains(failed, File.ReadAllLines(path));
            Assert.Contains("OTHER,OK,3,px,0,4,pass", File.ReadAllLines(path));
            ObjectiveTestResultCsvExporter.WriteCsv(saved, path);
            Assert.Contains(failed, File.ReadAllLines(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(WhiteFrameJudgmentSide.Maximum, 0.18, false)]
    [InlineData(WhiteFrameJudgmentSide.Left, 0.17, true)]
    [InlineData(WhiteFrameJudgmentSide.Right, 0.18, false)]
    public void SelectedSideAndExclusiveLimitSurviveSerializationAndLuxExport(WhiteFrameJudgmentSide side, double expected, bool pass)
    {
        var item = WhiteFrameChromaticAberrationProcess.CreateDeltaA(0.17, 0.18, new() { Side = side });
        var result = new ObjectiveTestResult { DynamicTestResults = { ["LCA"] = [item] } };
        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(result))!;
        var restored = Assert.Single(saved.DynamicTestResults["LCA"]);
        Assert.Equal(expected, restored.Value);
        Assert.Equal(pass, restored.TestResult);
        var row = Assert.Single(LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Current), row => row.TestItem == "DeltaA");
        Assert.Equal("LCA", row.TestScreen);
        Assert.Equal("degree", row.Unit);
        Assert.Equal(pass ? "pass" : "fail", row.TestResult);
    }

    [Fact]
    public void PixelOnlyMeasurementCannotPassAnAngularLimit()
    {
        Assert.Throws<InvalidDataException>(() => WhiteFrameChromaticAberrationProcess.CreateDeltaA(null, null, new()));
        Assert.True(new ObjectiveTestItem { Value = 0.18, UpLimit = 0.18 }.TestResult);
        Assert.False(new ObjectiveTestItem { Value = double.NaN }.TestResult);
    }

    [Fact]
    public void RecipeLinearCorrectionAppliesFixAndOffsetBeforeStrictJudgment()
    {
        Assert.Throws<InvalidDataException>(() => WhiteFrameChromaticAberrationProcess.CreateDeltaA(0.25, 0.20, new() { Fix = 0 }));
        Assert.Throws<InvalidDataException>(() => WhiteFrameChromaticAberrationProcess.CreateDeltaA(0.25, 0.20, new() { Fix = -1, B = 0.3 }));
        var correctedPass = WhiteFrameChromaticAberrationProcess.CreateDeltaA(0.16, 0.20,
            new() { Side = WhiteFrameJudgmentSide.Maximum, Fix = 0.85, B = 0.005, UpperLimitDegrees = 0.18 });
        Assert.Equal(0.175, correctedPass.Value, 8);
        Assert.True(correctedPass.TestResult);

        var correctedFail = WhiteFrameChromaticAberrationProcess.CreateDeltaA(0.16, 0.20,
            new() { Side = WhiteFrameJudgmentSide.Maximum, Fix = 0.85, B = 0.01, UpperLimitDegrees = 0.18 });
        Assert.Equal(0.18, correctedFail.Value, 8);
        Assert.False(correctedFail.TestResult);
    }
}
