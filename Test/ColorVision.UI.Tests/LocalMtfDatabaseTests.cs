using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.ImageEditor.Algorithms.Mtf;
using CVCommCore.CVAlgorithm;
using FlowEngineLib.Base;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.IO;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class LocalMtfDatabaseTests
{
    [Theory]
    [InlineData(false, false, .5)]
    [InlineData(true, false, .75)]
    [InlineData(true, true, .75)]
    public void MtfPrefersTheMeasuredYPlaneAndKeepsTheUncalibratedRawPath(bool hasCie, bool cieOnly, double expected)
    {
        var metadata = new LocalFrameMetadata
        {
            Width = 2, Height = 1, SourceBpp = 8, CieBpp = 32, Channels = 3,
            PrimaryBufferKind = cieOnly ? LocalFrameBufferKind.CvCie : LocalFrameBufferKind.CvRaw
        };
        using var frame = LocalFlowFrame.Allocate(metadata, cieOnly ? 0 : 6, hasCie ? 6 * sizeof(float) : 0);
        using var lease = frame.Acquire();
        if (!cieOnly) Marshal.Copy(new byte[] { 30, 30, 30, 90, 90, 90 }, 0, lease.RawPointer, 6);
        if (hasCie) Marshal.Copy(new float[] { 4, 5, .125f, .875f, 72, 80 }, 0, lease.CiePointer, 6);
        var options = new StripeMtfParameters { Pattern = StripeMtfPattern.Horizontal, Method = StripeMtfMethod.TrimmedExtrema };
        var (result, calibrated) = LocalMtfNodeServices.Instance.Calculate(lease, options, [new("P1", 0, 0, 2, 1)]);
        Assert.Equal(hasCie, calibrated);
        Assert.Equal(expected, result["result"]![0]!.Value<double>("mtfValue"), 12);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void MtfPersistsImageAndPoiResultsOrRollsBackOnFailure(bool failDetailWrite, bool replacesCurrentImage)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-mtf-batch-db-");
        string results = Path.Combine(directory.FullName, "results");
        try
        {
            StaTest.Run(() =>
            {
                var endpoint = new MySqlConnectedEndpoint(_ => true,
                    () => new SqlSugarClient(new ConnectionConfig
                    {
                        ConnectionString = $"Data Source={Path.Combine(directory.FullName, "mtf.db")};Pooling=False",
                        DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                    }));
                using var db = endpoint.CreateDbClient();
                var action = new CVStartCFC("mtf-flow") { PersistResults = true };
                using var resources = action.RuntimeResources;
                string imagePath = Path.Combine(directory.FullName, "camera.cvraw");
                int imageId = Seed(db, imagePath);
                var batch = new MeasureBatchModel { Name = action.SerialNumber, Code = action.SerialNumber };
                FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
                if (failDetailWrite)
                    db.Ado.ExecuteCommand("CREATE TRIGGER reject_detail BEFORE INSERT ON t_scgd_algorithm_result_detail_common BEGIN SELECT RAISE(ABORT, 'synthetic detail failure'); END");

                var services = new TestMtfServices();
                var node = new LocalMtfNode(services) { ResultDirectory = results };
                node.Create();
                var image = new CVStartCFC(action);
                LocalFlowFrame? previous = null;
                if (replacesCurrentImage)
                {
                    previous = LocalFlowFrame.Allocate(new LocalFrameMetadata
                    {
                        Width = 9, Height = 8, SourceBpp = 8, Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
                    }, 72, 0);
                    previous.MasterId = imageId + 100;
                    previous.CvRawFilePath = Path.Combine(directory.FullName, "previous.cvraw");
                    image.SetCurrentFrame(previous);
                    image.MasterValue(null!, previous.MasterId, (int)CVCommCore.CVResultType.Camera_Img);
                }
                new CVTransAction(image).NodeFinished("Camera", JObject.FromObject(new
                {
                    MasterId = imageId, MasterResultType = (int)CVCommCore.CVResultType.Camera_Img,
                }));
                var poi = new CVStartCFC(action);
                poi.MasterValue(null!, 42, (int)ViewResultAlgType.POI_Y);
                using var execution = node.CreateCompatibilityExecution(new CVMQTTRequest { SerialNumber = action.SerialNumber }, null, image, poi);
                execution.Bind(action);
                List<ResultMessage> notifications = [];
                using var subscription = ResultMessageBus.Default.Subscribe(message =>
                {
                    if (message.EventName == "MTF" && message.SerialNumber == action.SerialNumber) notifications.Add(message);
                });

                if (failDetailWrite)
                {
                    Exception error = Assert.ThrowsAny<Exception>(execution.Execute);
                    Assert.Contains("synthetic detail failure", error.ToString());
                    Assert.Empty(db.Queryable<AlgResultMasterModel>().ToList());
                    Assert.Empty(db.Queryable<DetailCommonModel>().ToList());
                    Assert.Empty(Directory.EnumerateFiles(results));
                    Assert.Empty(notifications);
                    Assert.False(action.TryGetCurrentFrame(out _));
                    Assert.Throws<ObjectDisposedException>(() => Assert.IsType<LocalFlowFrame>(services.LoadedFrame).Acquire());
                }
                else
                {
                    execution.Execute();
                    LocalMtfNodeResultData result = Assert.IsType<LocalMtfNodeResultData>(execution.Complete(action));
                    Assert.Equal((imageId, 42, imagePath), (result.SourceMasterId, result.PoiSourceMasterId, result.ImageFilePath));
                    AlgResultMasterModel row = Assert.Single(db.Queryable<AlgResultMasterModel>().ToList());
                    Assert.Equal(result.MasterId, row.Id);
                    Assert.Equal(batch.Id, row.BatchId);
                    Assert.Equal(imagePath, row.ImgFile);
                    Assert.Equal("2.0", row.version);
                    Assert.True(JObject.Parse(row.Params!).Value<bool>("ImageRead"));
                    Assert.True(action.TryGetCurrentFrame(out LocalFlowFrame? measuredFrame));
                    Assert.Same(services.LoadedFrame, measuredFrame);
                    Assert.Equal(imageId, measuredFrame!.MasterId);
                    DetailCommonModel detail = Assert.Single(db.Queryable<DetailCommonModel>().ToList());
                    Assert.Equal(row.Id, detail.PId);
                    Assert.Equal(result.ResultFilePath, (string?)JObject.Parse(detail.ResultJson)["ResultFileName"]);
                    Assert.Equal("synthetic", (string?)JObject.Parse(File.ReadAllText(result.ResultFilePath))["source"]);
                    ResultMessage notification = Assert.Single(notifications);
                    Assert.Equal(row.Id, notification.Data.MasterId);
                }
                image.TryGetCurrentFrame(out LocalFlowFrame? originalFrame);
                Assert.Same(previous, originalFrame);
                Assert.Equal(imagePath, services.LoadedPath);
                Assert.Equal(8, services.DetectedWidth);
                Assert.Equal(new MtfRoi("POI A", 2, 2, 2, 2), Assert.Single(services.Rois));
            });
        }
        finally
        {
            if (Directory.Exists(results))
            {
                foreach (string file in Directory.EnumerateFiles(results)) File.Delete(file);
                Directory.Delete(results);
            }
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    private static int Seed(SqlSugarClient db, string filePath)
    {
        db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(MeasureResultImgModel), typeof(PoiPointResultModel),
            typeof(AlgResultMasterModel), typeof(DetailCommonModel));
        db.Insertable(new PoiPointResultModel { Pid = 42, PoiId = 1, PoiName = "POI A", PoiType = POIPointTypes.Rect,
            PoiX = 3, PoiY = 3, PoiWidth = 2, PoiHeight = 2, Value = "{}" }).ExecuteCommand();
        return db.Insertable(new MeasureResultImgModel { FileUrl = filePath }).ExecuteReturnIdentity();
    }

    private sealed class TestMtfServices : ILocalMtfNodeServices
    {
        public string? LoadedPath { get; private set; }
        public MtfRoi[] Rois { get; private set; } = [];
        public int DetectedWidth { get; private set; }
        public LocalFlowFrame? LoadedFrame { get; private set; }

        public LocalRealPoiParameters LoadPoi(int masterId, int resultType, MySqlConnectedEndpoint endpoint) =>
            LocalMtfNodeServices.Instance.LoadPoi(masterId, resultType, endpoint);

        public LocalFlowFrame LoadFrame(string path)
        {
            LoadedPath = path;
            var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 8, Height = 8, SourceBpp = 8,
                Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw }, 64, 0);
            frame.CvRawFilePath = path;
            LoadedFrame = frame;
            return frame;
        }

        public (JObject Result, bool Calibrated) Calculate(LocalFlowFrameLease frame, StripeMtfParameters parameters, MtfRoi[] regions)
        {
            Rois = regions;
            DetectedWidth = frame.Metadata.Width;
            return (new JObject { ["source"] = "synthetic" }, false);
        }

        public LocalMtfPersistenceResult Persist(LocalMtfPersistenceRequest request) => LocalMtfNodeServices.Instance.Persist(request);

        public void Publish(string serialNumber, string nodeId, int zIndex, int masterId, MySqlConnectedEndpoint endpoint) =>
            LocalMtfNodeServices.Instance.Publish(serialNumber, nodeId, zIndex, masterId, endpoint);
    }
}
