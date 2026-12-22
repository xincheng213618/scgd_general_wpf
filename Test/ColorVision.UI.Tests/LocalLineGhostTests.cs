using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.LineGhost;
using FlowEngineLib.Base;
using SqlSugar;
using System.IO;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class LocalLineGhostTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void CompleteChartPersistsOnlyWhenEnabled(bool persist, bool missing, bool rejectDetail)
    {
        string path = Path.GetTempFileName();
        try
        {
            var endpoint = new MySqlConnectedEndpoint(_ => true, () => new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite,
                InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true
            }));
            using var db = endpoint.CreateDbClient();
            db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(AlgResultMasterModel), typeof(DetailCommonModel));
            if (rejectDetail)
                db.Ado.ExecuteCommand("CREATE TRIGGER reject_detail BEFORE INSERT ON t_scgd_algorithm_result_detail_common BEGIN SELECT RAISE(ABORT, 'rejected detail'); END");
            var action = new CVStartCFC(Guid.NewGuid().ToString("N")) { PersistResults = persist };
            using var resources = action.RuntimeResources;
            var batch = new MeasureBatchModel { Name = action.SerialNumber, Code = action.SerialNumber };
            FlowMeasurementBatch.Insert(batch, endpoint).Bind(resources);
            var pixels = new byte[240 * 200];
            foreach (var (x, cy) in new[] { (40, 36), (200, 36), (120, 100), (40, 164), (200, 164) })
            {
                if (missing && x == 120) continue;
                for (int y = cy - 15; y <= cy + 15; y++)
                {
                    pixels[y * 240 + x] = 200;
                    if (x == 120) pixels[y * 240 + x + 6] = 50;
                }
            }
            var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = 240, Height = 200, SourceBpp = 8, Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw
            }, pixels.Length, 0);
            using (var lease = frame.Acquire()) Marshal.Copy(pixels, 0, lease.RawPointer, pixels.Length);
            action.SetCurrentFrame(frame);
            var node = new LocalLineGhostNode { BoxWidth = 45, BoxHeight = 35 };
            node.Create();
            var output = Assert.Single(node.GetAllOutputOptions());
            Assert.Single(node.GetAllInputOptions()).ReceiveData(action);
            Assert.True(SpinWait.SpinUntil(() => output.Data is CVStartCFC, TimeSpan.FromSeconds(10)));
            var completed = Assert.IsType<CVStartCFC>(output.Data);
            Assert.True(completed.IsRunning == (!missing && !rejectDetail), completed.Data.GetValueOrDefault("Msg")?.ToString());
            var masters = db.Queryable<AlgResultMasterModel>().ToList();
            var details = db.Queryable<DetailCommonModel>().ToList();
            if (!persist || missing || rejectDetail)
            {
                Assert.Empty(masters);
                Assert.Empty(details);
                return;
            }
            var master = Assert.Single(masters);
            Assert.Equal(batch.Id, master.BatchId);
            Assert.Equal(ViewResultAlgType.Ghost, master.ImgFileType);
            Assert.Equal(LineGhostHistory.Version, master.version);
            Assert.Equal(0, master.ResultCode);
            var measurement = LineGhostHistory.Read(details, master.Id);
            Assert.Equal(new double[] { 0, 0, 6, 0, 0 }, measurement.Points.Select(p => p.DistancePx));
            master.DatabaseEndpoint = endpoint;
            var history = new ViewResultAlg { AlgResultMasterModel = master, Id = master.Id, ResultType = master.ImgFileType, Version = master.version };
            var view = new ViewHandleLineGhost();
            Assert.True(view.CanHandle1(history));
            view.Load(new ViewResultContext(), history);
            Assert.Equal(5, history.ViewResults.Count);
        }
        finally { File.Delete(path); }
    }
}
