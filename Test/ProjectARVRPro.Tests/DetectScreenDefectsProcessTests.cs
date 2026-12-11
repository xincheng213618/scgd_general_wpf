using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.ScreenDefects;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class DetectScreenDefectsProcessTests
{
    [Theory]
    [InlineData("defects")]
    [InlineData("empty details")]
    [InlineData("unavailable table")]
    public async Task ProductionReadsKeepTheOwnedDatabaseWhenSameIdsExistElsewhere(string mode)
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("cv-screen-defect-source-");
        const int batchId = 37;
        try
        {
            int original = Seed("original", mode, """{"DefectCount":2}""", width: 17);
            int replacement = Seed("replacement", "defects", CleanResult, width: 63);
            Assert.Equal(original, replacement);
            Func<SqlSugarClient> active = () => Open("original");
            var context = new IProcessExecutionContext(active)
            {
                Batch = new MeasureBatchModel { Id = batchId, Code = "duplicate-batch" },
                Result = new ProjectARVRReuslt { BatchId = batchId, Result = true },
                ObjectiveTestResult = new ObjectiveTestResult { TotalResult = true }
            };
            active = () => Open("replacement");
            using (var db = active())
                Assert.Equal(CleanResult, Assert.Single(db.Queryable<DetailCommonModel>().ToList()).ResultJson);

            var process = new DetectScreenDefectsProcess();
            process.Config.Name = "Screen";
            process.Config.TemplateName = "Inspection";
            bool completed = await process.Execute(context);

            Assert.False(context.Result.Result);
            Assert.False(context.ObjectiveTestResult.TotalResult);
            Assert.Equal("original.tif", context.Result.FileName);
            Assert.True(context.TryPopulateResultImageDimensions());
            Assert.Equal(17, context.Result.ImageWidth);
            Assert.Equal(11, context.Result.ImageHeight);
            if (mode == "defects")
            {
                Assert.True(completed);
                Assert.Equal(2, context.ObjectiveTestResult.DynamicScreenDefectResults["Screen"].DefectCount);
            }
            else
            {
                Assert.False(completed);
                Assert.Contains(mode == "empty details" ? "缺少明细" : "无法读取", context.Result.Msg);
                Assert.Empty(context.Result.ViewResultJson!);
                Assert.False(context.ObjectiveTestResult.DynamicScreenDefectResults.ContainsKey("Screen"));
            }
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles()) file.Delete();
            files.Delete();
        }

        SqlSugarClient Open(string name) => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(files.FullName, name + ".db")};Pooling=False",
            DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
        });

        int Seed(string name, string scenario, string details, int width)
        {
            using var db = Open(name);
            db.CodeFirst.InitTables(typeof(MeasureResultImgModel), typeof(AlgResultMasterModel));
            string image = name + ".tif";
            db.Insertable(new MeasureResultImgModel
            {
                BatchId = batchId,
                FileUrl = image,
                ImgFrameInfo = JsonConvert.SerializeObject(new { width, height = 11 }),
                CreateDate = DateTime.Now
            }).ExecuteCommand();
            var master = Master(0);
            master.BatchId = batchId;
            master.ImgFile = image;
            master.CreateDate = DateTime.Now;
            int masterId = db.Insertable(master).ExecuteReturnIdentity();
            if (scenario != "unavailable table")
            {
                db.CodeFirst.InitTables<DetailCommonModel>();
                if (scenario == "defects")
                    db.Insertable(new DetailCommonModel { PId = masterId, ResultJson = details }).ExecuteCommand();
            }
            return masterId;
        }
    }

    [Fact]
    public async Task ExplicitlyUnavailableBatchDoesNotUseAnAmbientReader()
    {
        var context = new IProcessExecutionContext((Func<SqlSugarClient>?)null)
        {
            Batch = new MeasureBatchModel { Id = 37 },
            Result = new ProjectARVRReuslt { Result = true },
            ObjectiveTestResult = new ObjectiveTestResult { TotalResult = true }
        };

        Assert.False(await new DetectScreenDefectsProcess().Execute(context));

        Assert.Contains("缺少本轮流程的数据库连接", context.Result.Msg);
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
    }

    [Theory]
    [InlineData(null, "结果内容为空")]
    [InlineData("{}", "DefectCount")]
    [InlineData("""{"AvgBrightness":120}""", "DefectCount")]
    [InlineData("""{"DefectCount":null}""", "DefectCount")]
    [InlineData("""{"DefectCount":-1}""", "DefectCount")]
    [InlineData("""{"DefectCount":false}""", "DefectCount")]
    [InlineData("""{"DefectCount":0.5}""", "DefectCount")]
    [InlineData("""{"DefectCount":2147483648}""", "DefectCount")]
    [InlineData("""{"DefectCount":0,"Defects":[{"type":"line"}]}""", "矛盾")]
    public async Task MissingOrInvalidCountDoesNotProduceCleanInspection(string? json, string expectedMessage)
    {
        using var batch = new ScreenDefectBatch();
        var context = batch.CreateContext([Master(1)], [Detail(11, 1, json)]);
        var process = CreateProcess();

        Assert.False(await process.Execute(context));

        AssertRejected(context, expectedMessage);
        Assert.Contains("结果 1 明细 11", context.Result.Msg);
    }

    [Fact]
    public async Task NoMatchingInspectionCannotPassUsingOtherAlgorithmOrTemplate()
    {
        using var batch = new ScreenDefectBatch();
        var otherTemplate = Master(23, "OtherTemplate");
        var otherAlgorithm = Master(15);
        otherAlgorithm.ImgFileType = ViewResultAlgType.POI_XYZ;
        var context = batch.CreateContext([otherTemplate, otherAlgorithm]);
        var process = CreateProcess();

        Assert.False(await process.Execute(context));

        AssertRejected(context, "缺少匹配");
        Assert.Empty(batch.DetailReads);
        Assert.Equal("camera-preview.tif", context.Result.FileName);
    }

    [Fact]
    public async Task CorruptLatestDetailCannotReuseEarlierCleanInspection()
    {
        using var batch = new ScreenDefectBatch();
        var context = batch.CreateContext([Master(3), Master(9, "Screen_iNsPeCtIoN_Dark"), Master(12, "DifferentTemplate")],
            [Detail(31, 3, CleanResult), Detail(91, 9, CleanResult), Detail(95, 9, """{"DefectCount":"""), Detail(121, 12, CleanResult)]);
        var process = CreateProcess();

        Assert.False(await process.Execute(context));

        AssertRejected(context, "结果 9 明细 95");
        Assert.Equal([9], batch.DetailReads);
        Assert.Equal("inspection-9.tif", context.Result.FileName);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(17)]
    public async Task FailedLatestMasterCannotPassWithCleanDetails(int resultCode)
    {
        using var batch = new ScreenDefectBatch();
        var context = batch.CreateContext([Master(4, resultCode: 0), Master(9, resultCode: resultCode)],
            [Detail(41, 4, CleanResult), Detail(91, 9, CleanResult)]);
        var process = CreateProcess();

        Assert.False(await process.Execute(context));

        AssertRejected(context, $"结果 9 执行失败，ResultCode={resultCode}");
        Assert.Empty(batch.DetailReads);
        Assert.Equal("inspection-9.tif", context.Result.FileName);
    }

    [Theory]
    [InlineData(false, "缺少明细")]
    [InlineData(true, "无法读取")]
    public async Task LatestMasterWithoutUsableDetailsDoesNotReuseOlderCleanMaster(bool lookupFailed, string expectedMessage)
    {
        using var batch = new ScreenDefectBatch();
        var context = batch.CreateContext([Master(7), Master(4)], lookupFailed ? [] : [Detail(41, 4, CleanResult)],
            includeCommonDetailTable: !lookupFailed);
        var process = CreateProcess();

        Assert.False(await process.Execute(context));

        AssertRejected(context, expectedMessage);
        Assert.Equal([7], batch.DetailReads);
        Assert.Equal("inspection-7.tif", context.Result.FileName);
    }

    [Theory]
    [InlineData(CleanResult, 0, true, 0)]
    [InlineData("""{"defectcount":"0","Defects":null}""", 0, true, 0)]
    [InlineData("""{"DefectCount":2}""", 2, false, 0)]
    [InlineData("""{"DefectCount":2,"Defects":[{"type":"line","x":1,"y":2,"width":3,"height":4}]}""", 2, false, 1)]
    public async Task MeasuredCountKeepsSummaryAndOptionalOverlay(string json, int count, bool passed, int boxes)
    {
        using var batch = new ScreenDefectBatch();
        var context = batch.CreateContext([Master(1)], [Detail(11, 1, json)]);
        var process = CreateProcess();

        Assert.True(await process.Execute(context));

        Assert.Equal(passed, context.Result.Result);
        Assert.Equal(passed, context.ObjectiveTestResult.TotalResult);
        var output = context.ObjectiveTestResult.DynamicScreenDefectResults["Screen"];
        Assert.Equal(count, output.DefectCount);
        Assert.Equal(boxes, output.Defects.Count);
        if (boxes > 0)
        {
            var box = Assert.Single(output.Defects);
            Assert.Equal(1, box.Id);
            Assert.Equal("line", box.Type);
        }
        var snapshot = JsonConvert.DeserializeObject<ScreenDefectsData>(context.Result.ViewResultJson!);
        Assert.Equal(count, snapshot!.DefectCount);
    }

    [Fact]
    public async Task ReportPreservesTimestampTextAndMeasurementMetadata()
    {
        const string timestamp = "2026-08-01T13:15:47.123+08:00";
        const string json = """{"DefectCount":0,"AvgBrightness":92.3,"GradeLevel":"A","TimeStamp":"2026-08-01T13:15:47.123+08:00"}""";
        using var batch = new ScreenDefectBatch();
        var context = batch.CreateContext([Master(1)], [Detail(11, 1, json)]);
        var process = CreateProcess();

        Assert.True(await process.Execute(context));

        var snapshot = JsonConvert.DeserializeObject<ScreenDefectsData>(context.Result.ViewResultJson!);
        Assert.Equal(timestamp, snapshot!.TimeStamp);
        Assert.Equal(92.3, snapshot.AvgBrightness);
        Assert.Equal("A", snapshot.GradeLevel);
    }

    [Fact]
    public async Task FileBackedZeroPassesAndMissingFileFails()
    {
        var directory = Directory.CreateTempSubdirectory("CV-screen-defects-");
        string path = Path.Combine(directory.FullName, "result.json");
        try
        {
            using var batch = new ScreenDefectBatch();
            string pointer = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path });
            var context = batch.CreateContext([Master(1)], [Detail(11, 1, pointer)]);
            var process = CreateProcess();

            Assert.False(await process.Execute(context));
            AssertRejected(context, "结果文件");

            File.WriteAllText(path, CleanResult);
            context = batch.CreateContext([Master(1)], [Detail(11, 1, pointer)]);
            Assert.True(await process.Execute(context));
            Assert.True(context.Result.Result);
            Assert.Equal(0, context.ObjectiveTestResult.DynamicScreenDefectResults["Screen"].DefectCount);
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public async Task FlowFailureClearsOnlyOwnResultAndKeepsFailureMessage()
    {
        var context = CreateContext();
        context.Result.Msg = "检测服务不可用";
        var process = CreateProcess();

        Assert.False(await process.ExecuteFailure(context));

        AssertRejected(context, "检测服务不可用");
    }

    private const string CleanResult = """{"DefectCount":0,"Defects":[]}""";

    private static DetectScreenDefectsProcess CreateProcess()
    {
        var process = new DetectScreenDefectsProcess();
        process.Config.Name = " Screen ";
        process.Config.TemplateName = "Inspection";
        return process;
    }

    private static AlgResultMasterModel Master(int id, string template = "Screen_Inspection", int? resultCode = null) => new()
    {
        Id = id,
        TName = template,
        ImgFile = $"inspection-{id}.tif",
        ImgFileType = ViewResultAlgType.ARVR_DetectScreenDefects,
        ResultCode = resultCode,
    };

    private static DetailCommonModel Detail(int id, int masterId, string? json) =>
        new() { Id = id, PId = masterId, ResultJson = json! };

    private static IProcessExecutionContext CreateContext(Func<SqlSugarClient>? openDatabase = null) => new(openDatabase)
    {
        Batch = new MeasureBatchModel { Id = 1 },
        Result = new ProjectARVRReuslt { ViewResultJson = "old clean inspection" },
        ObjectiveTestResult = new ObjectiveTestResult
        {
            DynamicScreenDefectResults = new()
            {
                ["Screen"] = new(),
                ["Other"] = new() { DefectCount = 1 },
            },
        },
    };

    private sealed class ScreenDefectBatch : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-screen-defects-batch-");
        internal List<int> DetailReads { get; } = [];

        internal IProcessExecutionContext CreateContext(IEnumerable<AlgResultMasterModel> masters,
            IEnumerable<DetailCommonModel>? details = null, bool includeCommonDetailTable = true)
        {
            var openDatabase = ScopedProcessBatch.Create(directory, 1, masters, details,
                images: [new MeasureResultImgModel { FileUrl = "camera-preview.tif" }],
                observeDetailQuery: (_, id) => DetailReads.Add(id),
                includeCommonDetailTable: includeCommonDetailTable);
            return DetectScreenDefectsProcessTests.CreateContext(openDatabase);
        }

        public void Dispose() => ScopedProcessBatch.Delete(directory);
    }

    private static void AssertRejected(IProcessExecutionContext context, string reason)
    {
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        Assert.Contains(reason, context.Result.Msg);
        Assert.Empty(context.Result.ViewResultJson!);
        Assert.False(context.ObjectiveTestResult.DynamicScreenDefectResults.ContainsKey("Screen"));
        Assert.Equal(1, context.ObjectiveTestResult.DynamicScreenDefectResults["Other"].DefectCount);
    }
}
