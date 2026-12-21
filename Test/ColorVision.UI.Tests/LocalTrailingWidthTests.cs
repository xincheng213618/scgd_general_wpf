using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.TrailingWidth;
using FlowEngineLib.Base;
using SqlSugar;
using System.IO;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class LocalTrailingWidthTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void CompleteGridPersistsOnlyWhenEnabled(bool persist, bool clipped, bool rejectDetail)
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
            var pixels = new byte[120 * 60];
            for (int y = 20; y < 40; y++)
            {
                Array.Fill(pixels, (byte)230, y * 120 + (clipped ? 0 : 20), 20);
                Array.Fill(pixels, (byte)230, y * 120 + 75, 20);
            }
            var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = 120, Height = 60, SourceBpp = 8, Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw
            }, pixels.Length, 0);
            using (var lease = frame.Acquire()) Marshal.Copy(pixels, 0, lease.RawPointer, pixels.Length);
            action.SetCurrentFrame(frame);
            var node = new LocalTrailingWidthNode { Rows = 1, Columns = 2 };
            node.Create();
            var output = Assert.Single(node.GetAllOutputOptions());
            Assert.Single(node.GetAllInputOptions()).ReceiveData(action);
            Assert.True(SpinWait.SpinUntil(() => output.Data is CVStartCFC, TimeSpan.FromSeconds(10)));
            var completed = Assert.IsType<CVStartCFC>(output.Data);
            Assert.True(completed.IsRunning == (!clipped && !rejectDetail), completed.Data.GetValueOrDefault("Msg")?.ToString());
            var masters = db.Queryable<AlgResultMasterModel>().ToList();
            var details = db.Queryable<DetailCommonModel>().ToList();
            if (!persist || clipped || rejectDetail)
            {
                Assert.Empty(masters);
                Assert.Empty(details);
                return;
            }
            var master = Assert.Single(masters);
            Assert.Equal(batch.Id, master.BatchId);
            Assert.Equal(ViewResultAlgType.TrailingWidth, master.ImgFileType);
            Assert.Equal(TrailingWidthHistory.Version, master.version);
            Assert.Equal(0, master.ResultCode);
            var measurement = TrailingWidthHistory.Read(details, master.Id);
            Assert.Equal(2, measurement.Blocks.Length);
            Assert.All(measurement.Blocks, b => Assert.Equal((1, 1), (b.LeftPx, b.RightPx)));
            master.DatabaseEndpoint = endpoint;
            var history = new ViewResultAlg { AlgResultMasterModel = master, Id = master.Id, ResultType = master.ImgFileType, Version = master.version };
            var view = new ViewHandleTrailingWidth();
            Assert.True(view.CanHandle1(history));
            view.Load(new ViewResultContext(), history);
            Assert.Equal(2, history.ViewResults.Count);
        }
        finally { File.Delete(path); }
    }
}
