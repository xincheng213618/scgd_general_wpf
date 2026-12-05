using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Sensor.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using OpenCvSharp;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.DemuraAOI;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class DemuraAoiParserTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StandardDemuraAoiCsvUsesPercentUnitsOnlyForW255Uniformity(bool streaming)
    {
        var process = new DemuraAoiProcess { Config = new() { Name = " CustomAOI " } };
        process.Config.RecipeConfig.W255Uniformity.Max = 0.85;
        var data = new DemuraAoiParseResult
        {
            W255 = new() { Success = true, Uniformity = 0.875 },
            Spectrometer = new() { BluePercent = 12.5 },
        };
        var evaluation = DemuraAoiEvaluator.Evaluate(data, process.Config.RecipeConfig);
        Assert.Equal(DemuraAoiOutcome.SpecificationNg, evaluation.Outcome);
        var resultData = new DemuraAoiViewTestResult { Items = evaluation.Items };
        string snapshot = JsonConvert.SerializeObject(resultData);
        var result = new ProjectARVRReuslt();
        ResultProcessResolver.Capture(result, process);
        using var text = streaming ? ResultJsonPayloadStorage.OpenGzipText(ResultJsonPayloadStorage.Compress(snapshot)!, false) : null;
        result.CsvJsonReader = text;
        result.ViewResultJson = streaming ? null : snapshot;

        var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([process]).CollectRows([result]);
        var uniformity = Assert.Single(rows, row => row.TestItem == "W255LuminanceUniformity");
        Assert.Equal("CustomAOI,W255LuminanceUniformity,87.5,%,75,85,fail", uniformity.ToCsvLine());
        Assert.Equal("87.5000%", uniformity.MetricValue);
        var blue = Assert.Single(rows, row => row.TestItem == "Spectrometer_Blue");
        Assert.Equal("CustomAOI,Spectrometer_Blue,12.5,%,0,0,pass", blue.ToCsvLine());

        var customer = Assert.Single(ObjectiveTestCsvRowCollector.FromObject(resultData, "CustomAOI"), row => row.TestItem == "W255LuminanceUniformity");
        Assert.Equal("CustomAOI,W255LuminanceUniformity,0.875,%,0.75,0.85,fail", customer.ToCsvLine());
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(17, false)]
    [InlineData(0, true)]
    [InlineData(null, true)]
    public async Task W255UsesTheSelectedMasterStatusBeforeEvaluatingItsImage(int? resultCode, bool required)
    {
        DirectoryInfo fixture = Directory.CreateTempSubdirectory("ProjectARVRPro-W255-");
        const int batchId = 31;
        try
        {
            string olderImage = Path.Combine(fixture.FullName, "W255_older.png");
            string selectedImage = Path.Combine(fixture.FullName, "W255_selected.png");
            using (var pixels = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(100)))
                Assert.True(Cv2.ImWrite(selectedImage, pixels));
            File.Copy(selectedImage, olderImage);

            int selectedMasterId = 0;
            ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
            {
                using var db = Open();
                db.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(AlgResultPoiCieFileModel),
                    typeof(SensorResultEntity), typeof(SpectumResultEntity));
                InsertImage(db, batchId, olderImage, 0);
                selectedMasterId = InsertImage(db, batchId, selectedImage, resultCode);
            });

            var config = new DemuraAoiProcessConfig
            {
                RequireW255 = required,
                RequireAoiGrading = false,
                RequireBlackResult = false,
                W255RoiRadius = 2,
                FileReadRetryCount = 1,
            };
            DemuraAoiParseResult result = await DemuraAoiParser.ParseAsync(batchId, config, Open);
            DemuraAoiEvaluationResult evaluation = DemuraAoiEvaluator.Evaluate(result, config.RecipeConfig);

            if (resultCode is int code && code != 0)
            {
                Assert.Null(result.W255);
                Assert.Contains(required ? result.DataErrors : result.Warnings,
                    issue => issue.Contains($"MasterId={selectedMasterId}, ResultCode={code}", StringComparison.Ordinal));
                Assert.Equal(required ? DemuraAoiOutcome.DataError : DemuraAoiOutcome.Pass, evaluation.Outcome);
                Assert.DoesNotContain(evaluation.Items, item => item.Name == "W255LuminanceUniformity");
            }
            else
            {
                Assert.Empty(result.DataErrors);
                var measured = Assert.IsType<W255UniformityResult>(result.W255);
                Assert.True(measured.Success, measured.ErrorMessage);
                Assert.Equal(selectedImage, measured.FilePath);
                Assert.Equal(1d, measured.Uniformity);
                Assert.Equal(DemuraAoiOutcome.Pass, evaluation.Outcome);
            }
        }
        finally
        {
            foreach (FileInfo file in fixture.EnumerateFiles())
                file.Delete();
            fixture.Delete();
        }

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(fixture.FullName, "batch.db")};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        static int InsertImage(SqlSugarClient db, int batchId, string image, int? code)
        {
            int masterId = db.Insertable(new AlgResultMasterModel
            {
                BatchId = batchId,
                ImgFileType = ViewResultAlgType.OLED_RebuildPixelsMem,
                ResultCode = code,
                CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
            db.Insertable(new AlgResultPoiCieFileModel
            {
                Pid = masterId,
                FileName = Path.GetFileName(image),
                FileUrl = image,
                FileType = "png",
            }).ExecuteCommand();
            return masterId;
        }
    }
}
