using ColorVision.Algorithms;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.RingGhost;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Base;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.IO;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class LocalRingGhostDatabaseTests
{
    private const string SaturationWarning = "主像测量环存在存储满量程像素，亮度比仅供参考。";

    [Theory]
    [InlineData(false, false, null, false)]
    [InlineData(true, false, null, false)]
    [InlineData(false, true, null, false)]
    [InlineData(false, false, SaturationWarning, false)]
    [InlineData(false, false, null, true)]
    public void FlowPersistsRingGhostResultAndSideData(
        bool rejectDetail, bool replacesCurrentImage, string? warning, bool overlapping)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-ring-ghost-db-");
        string resultDirectory = Path.Combine(directory.FullName, "results");
        try
        {
            StaTest.Run(() =>
            {
                var endpoint = new MySqlConnectedEndpoint(_ => true,
                    () => new SqlSugarClient(new ConnectionConfig
                    {
                        ConnectionString = $"Data Source={Path.Combine(directory.FullName, "ring-ghost.db")};Pooling=False",
                        DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                    }));
                using var db = endpoint.CreateDbClient();
                var action = new CVStartCFC(directory.Name);
                using var resources = action.RuntimeResources;
                var batch = new MeasureBatchModel { Name = action.SerialNumber, Code = action.SerialNumber };
                string imagePath = Path.Combine(directory.FullName, "input.cvraw");
                int imageId = Seed(db, imagePath);
                FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
                if (rejectDetail)
                    db.Ado.ExecuteCommand("CREATE TRIGGER reject_detail BEFORE INSERT ON t_scgd_algorithm_result_detail_common BEGIN SELECT RAISE(ABORT, 'synthetic ghost detail failure'); END");

                var services = new SyntheticServices(warning, overlapping);
                var node = new LocalRingGhostNode(services) { ResultDirectory = resultDirectory };
                node.Create();
                action.Data["InitialGMR2Percent"] = 10d;
                if (overlapping) action.Data["GMR2"] = .5;
                if (replacesCurrentImage)
                {
                    LocalFlowFrame previous = LocalFlowFrame.Allocate(new LocalFrameMetadata
                    {
                        Width = 20, Height = 16, SourceBpp = 8, Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
                    }, 320, 0);
                    previous.MasterId = imageId + 100;
                    previous.CvRawFilePath = Path.Combine(directory.FullName, "previous.cvraw");
                    action.SetCurrentFrame(previous);
                    action.MasterValue(null!, previous.MasterId, (int)CVCommCore.CVResultType.Camera_Img);
                }
                new CVTransAction(action).NodeFinished("Camera", JObject.FromObject(new
                {
                    MasterId = imageId, MasterResultType = (int)CVCommCore.CVResultType.Camera_Img,
                }));
                List<ResultMessage> messages = [];
                using var subscription = ResultMessageBus.Default.Subscribe(message =>
                {
                    if (message.SerialNumber == action.SerialNumber && message.EventName == "Ghost") messages.Add(message);
                });

                if (rejectDetail)
                {
                    Exception error = Assert.ThrowsAny<Exception>(() => node.ExecuteSynchronously(action));
                    Assert.Contains("synthetic ghost detail failure", error.ToString());
                    Assert.Empty(db.Queryable<AlgResultMasterModel>().ToList());
                    Assert.Empty(db.Queryable<DetailCommonModel>().ToList());
                    Assert.Empty(Directory.EnumerateFiles(resultDirectory));
                    Assert.Empty(messages);
                    Assert.False(action.TryGetCurrentFrame(out _));
                    Assert.False(action.Data.ContainsKey("GMR1"));
                }
                else
                {
                    var (saved, measurement) = node.ExecuteSynchronously(action);
                    AlgResultMasterModel master = Assert.Single(db.Queryable<AlgResultMasterModel>().ToList());
                    Assert.Equal(saved.MasterId, master.Id);
                    Assert.Equal(batch.Id, master.BatchId);
                    Assert.Equal(imagePath, master.ImgFile);
                    Assert.Equal(imageId, JObject.Parse(master.Params!).Value<int>("SourceMasterId"));
                    Assert.Equal(LocalRingGhostResult.ResultVersion, master.version);
                    Assert.Equal(warning != null || overlapping ? 1 : 0, master.ResultCode);
                    Assert.Equal(warning ?? (overlapping ? $"二阶初测 {.16857:0.##}%。" : "SECOND_NOT_DETECTED"), master.Result);
                    DetailCommonModel detail = Assert.Single(db.Queryable<DetailCommonModel>().ToList());
                    Assert.Equal(master.Id, detail.PId);
                    Assert.Equal(saved.ResultFilePath, (string?)JObject.Parse(detail.ResultJson)["ResultFileName"]);
                    Assert.Equal(saved.ResultFilePath, Assert.Single(Directory.EnumerateFiles(resultDirectory)));
                    Assert.Equal((.75, 0d), (measurement.GMR1, measurement.GMR2));
                    Assert.Equal(16, measurement.ImageWidth);
                    var persisted = LocalRingGhostResult.Read(saved.ResultFilePath);
                    Assert.Equal(.75, persisted.GMR1);
                    Assert.Equal(warning, persisted.PrimarySaturationWarning);
                    if (overlapping)
                    {
                        Assert.NotNull(persisted.UnresolvedInnerRing);
                        Assert.Equal("SECOND_DETECTED", persisted.MeasurementStatus);
                        Assert.Equal(.16857, persisted.InitialGMR2Percent);
                        Assert.Equal(.75, action.Data["GMR1"]);
                        Assert.Equal(.16857, action.Data["InitialGMR2Percent"]);
                        Assert.DoesNotContain("GMR2", action.Data.Keys);
                        Assert.DoesNotContain("GMR2", persisted.GetOutputRatios().Keys);
                    }
                    else
                    {
                        Assert.Equal(.75, action.Data["ReferenceRatio1Percent"]);
                        Assert.False(action.Data.ContainsKey("GMR1"));
                        Assert.DoesNotContain("InitialGMR2Percent", action.Data.Keys);
                    }
                    ResultMessage notice = Assert.Single(messages);
                    Assert.Equal((ResultRoutes.LocalFlow, ResultKinds.Algorithm, master.Id, (int)ViewResultAlgType.Ghost),
                        (notice.Route, notice.ResultKind, notice.Data.MasterId, notice.Data.MasterResultType));
                }
                Assert.Equal(imagePath, services.LoadedPath);
            });
        }
        finally
        {
            if (Directory.Exists(resultDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(resultDirectory)) File.Delete(file);
                Directory.Delete(resultDirectory);
            }
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    private static int Seed(SqlSugarClient db, string imagePath)
    {
        db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(MeasureResultImgModel), typeof(AlgResultMasterModel), typeof(DetailCommonModel));
        File.WriteAllText(imagePath, "synthetic frame source");
        return db.Insertable(new MeasureResultImgModel { FileUrl = imagePath }).ExecuteReturnIdentity();
    }

    private sealed class SyntheticServices(string? primarySaturationWarning, bool overlapping) : ILocalRingGhostNodeServices
    {
        private readonly LocalRingGhostNodeServices production = new();
        public string? LoadedPath { get; private set; }

        public LocalFlowFrame LoadFrame(string path)
        {
            LoadedPath = path;
            var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = 16, Height = 16, SourceBpp = 8, Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
            }, 256, 0);
            frame.CvRawFilePath = path;
            return frame;
        }

        public MeasureResultImgModel? GetImageResult(int id, MySqlConnectedEndpoint? endpoint) =>
            production.GetImageResult(id, endpoint);

        public AlgorithmResult Detect(LocalFlowFrameLease frame, AlgorithmInvocation invocation)
        {
            List<AlgorithmArtifact> artifacts =
            [
                new AlgorithmTableArtifact("ring-ghost-candidates", [],
                    [new Dictionary<string, JsonElement> { ["平均信号比_%"] = JsonSerializer.SerializeToElement(.75) }]),
                new AlgorithmGeometryArtifact("display-regions", AlgorithmCoordinateSpace.Pixel,
                    new[] { "primary-inner", "primary-outer", "ghost-inner", "ghost-outer" }.Select(Region).ToArray()),
                new AlgorithmStructuredDataArtifact("ring-ghost-measurement", "colorvision.ring-ghost/v1",
                    JsonSerializer.SerializeToElement(new
                    {
                        primarySaturationWarning,
                        signalUnit = overlapping ? "luminance" : "code-8bit",
                        initialGmr2Percent = overlapping ? .16857 : (double?)null
                    })),
            ];
            if (overlapping)
                artifacts.Add(new AlgorithmGeometryArtifact(DisplayMetrologyProvider.UnresolvedInnerRingArtifact,
                    AlgorithmCoordinateSpace.Pixel, [Region("diagnostic-inner-contour")]));
            return new()
            {
                AlgorithmId = DisplayMetrologyIds.RingGhost,
                AlgorithmVersion = new(1, 0, 0),
                Status = AlgorithmResultStatus.Succeeded,
                Artifacts = artifacts,
            };
        }

        private static AlgorithmGeometry Region(string id) =>
            new(id, AlgorithmGeometryKind.Polyline, [new(1, 1), new(4, 1), new(1, 4)]);

        public LocalRingGhostSavedResult Save(LocalRingGhostSaveRequest request) => production.Save(request);

        public void Publish(string serialNumber, string nodeId, int zIndex, int masterId, MySqlConnectedEndpoint? endpoint) =>
            production.Publish(serialNumber, nodeId, zIndex, masterId, endpoint);
    }
}
