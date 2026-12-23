using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.LineGhost;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using SqlSugar;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class LocalLineGhostTests
{
    private static byte[] Chart(bool missing = false)
    {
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
        return pixels;
    }

    private static CVStartCFC Run(LocalLineGhostNode node, CVStartCFC action)
    {
        var output = Assert.Single(node.GetAllOutputOptions());
        Assert.Single(node.GetAllInputOptions()).ReceiveData(action);
        Assert.True(SpinWait.SpinUntil(() => output.Data is CVStartCFC, TimeSpan.FromSeconds(10)));
        return Assert.IsType<CVStartCFC>(output.Data);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ReadsSignedYOrReplaysColorCalibrationEvenWhenGreenIsEmpty(bool hasCie, bool hasRaw)
    {
        var pixels = Chart();
        var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = 240, Height = 200, SourceBpp = 8, Channels = 3,
            PrimaryBufferKind = hasCie ? LocalFrameBufferKind.CvCie : LocalFrameBufferKind.CvRaw
        }, hasRaw ? 3 * pixels.Length : 0, hasCie ? 3 * pixels.Length * sizeof(float) : 0);
        var action = new CVStartCFC(Guid.NewGuid().ToString("N")) { PersistResults = false };
        using var resources = action.RuntimeResources;
        action.SetCurrentFrame(frame);
        if (!hasCie)
            frame.ColorCalibration = new ColorCalibrationSnapshot
            {
                Width = 240, Height = 200, Channels = 3, RawBpp = 8, Exposure = [50, 50, 50], Template = "test",
                CalibrationType = (int)cvColorVision.CalibrationType.LumFourColor, InterleavedBgr = true, TransformKind = 0,
                Coefficients = [1, 0, 0, -1, 2, 0.5, 0, 0, 1]
            };
        using (var lease = frame.Acquire())
        {
            if (hasRaw)
            {
                var bgr = new byte[3 * pixels.Length];
                if (!hasCie)
                    for (int i = 0; i < pixels.Length; i++) bgr[3 * i] = pixels[i];
                Marshal.Copy(bgr, 0, lease.RawPointer, bgr.Length);
            }
            if (hasCie)
            {
                var xyz = new float[3 * pixels.Length];
                for (int i = 0; i < pixels.Length; i++) xyz[pixels.Length + i] = pixels[i] / 20000f - 0.002f;
                Marshal.Copy(xyz, 0, lease.CiePointer, xyz.Length);
            }
        }
        var node = new LocalLineGhostNode { BoxWidth = 45, BoxHeight = 35 };
        node.Create();
        string? payload = null;
        node.nodeEndEvent += (_, args) => payload = args.RecvPayload;
        var completed = Run(node, action);
        Assert.True(completed.IsRunning, completed.Data.GetValueOrDefault("Msg")?.ToString());
        Assert.Equal(6, LineGhostHistory.Parse(payload!).Points[2].DistancePx, 6);
    }

    [Fact]
    public void LegacyChannelAndExponentAreHiddenAndIgnoredOnUncalibratedMirroredRaw()
    {
        var node = new LocalLineGhostNode { BoxWidth = 45, BoxHeight = 35 };
        node.Create();
        var saved = STNodeSavedState.Parse(node.GetSaveData()).Properties;
        saved[nameof(node.Channel)] = "0"u8.ToArray();
        saved[nameof(node.DecodeExponent)] = "5"u8.ToArray();
        node.OnLoadNode(saved);
        Assert.Equal((1, 1d), (node.Channel, node.DecodeExponent));
        var metadata = FlowNodePropertyMetadataProvider.Instance;
        var visible = node.GetType().GetProperties().Where(metadata.IsPropertyManaged).Where(metadata.IsBrowsable).Select(p => p.Name);
        Assert.DoesNotContain(nameof(node.Channel), visible);
        Assert.DoesNotContain(nameof(node.DecodeExponent), visible);

        var pixels = Chart();
        var raw = new byte[pixels.Length * 3];
        for (int i = 0; i < pixels.Length; i++) raw[3 * i + 1] = pixels[i];
        var action = new CVStartCFC(Guid.NewGuid().ToString("N")) { PersistResults = false };
        using var resources = action.RuntimeResources;
        var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = 240, Height = 200, SourceBpp = 8, Channels = 3, FlipMode = CVImageFlipMode.Y,
            PrimaryBufferKind = LocalFrameBufferKind.CvRaw
        }, raw.Length, 0);
        action.SetCurrentFrame(frame);
        using var lease = frame.Acquire();
        Marshal.Copy(raw, 0, lease.RawPointer, raw.Length);
        string? payload = null;
        node.nodeEndEvent += (_, args) => payload = args.RecvPayload;
        var completed = Run(node, action);
        Assert.True(completed.IsRunning, completed.Data.GetValueOrDefault("Msg")?.ToString());
        var center = LineGhostHistory.Parse(payload!).Points[2];
        Assert.Equal((119d, 113d), (center.Primary, center.Ghost));
        Assert.Equal(raw, lease.CopyRawToArray());
    }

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
            var pixels = Chart(missing);
            var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = 240, Height = 200, SourceBpp = 8, Channels = 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw
            }, pixels.Length, 0);
            using (var lease = frame.Acquire()) Marshal.Copy(pixels, 0, lease.RawPointer, pixels.Length);
            action.SetCurrentFrame(frame);
            var node = new LocalLineGhostNode { BoxWidth = 45, BoxHeight = 35 };
            node.Create();
            var completed = Run(node, action);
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
