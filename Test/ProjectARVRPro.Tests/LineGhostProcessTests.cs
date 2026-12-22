using ColorVision.Algorithms;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.LineGhost;
using ColorVision.ImageEditor.Algorithms;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Ghost;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class LineGhostProcessTests
{
    [Fact]
    public async Task SingleImageStepsKeepSeparateKeysAndRejectWrongOrientationWithoutStaleNumbers()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var db = Open();
            db.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(DetailCommonModel));
            int Insert(int batch, LineGhostDirection direction, double center)
            {
                int id = db.Insertable(new AlgResultMasterModel
                {
                    BatchId = batch, ImgFileType = ViewResultAlgType.Ghost, ResultCode = 0,
                    version = LineGhostHistory.Version, CreateDate = DateTime.Now
                }).ExecuteReturnIdentity();
                var sites = new (int X, int Y)[] { (40, 40), (200, 40), (120, 120), (40, 200), (200, 200) };
                var points = sites.Select((s, i) =>
                {
                    int primary = direction == LineGhostDirection.Vertical ? s.X : s.Y;
                    int along = direction == LineGhostDirection.Vertical ? s.Y : s.X;
                    double distance = i == 2 ? center : 0;
                    return new LineGhostPoint(i + 1, s.X - 20, s.Y - 20, 41, 41, along - 12, 25, primary, primary + distance, 0, distance > 0 ? 5 : 0);
                }).ToArray();
                var data = new LineGhostMeasurement(240, 240, direction, points);
                db.Insertable(new DetailCommonModel { PId = id, ResultJson = AlgorithmJson.ToElement(data).GetRawText() }).ExecuteCommand();
                return id;
            }
            Insert(11, LineGhostDirection.Vertical, 6);
            Insert(12, LineGhostDirection.Horizontal, 8);
            var total = new ObjectiveTestResult { TotalResult = true };
            IProcessExecutionContext Step(int id) => new(Open)
            {
                Batch = new MeasureBatchModel { Id = id }, Result = new() { Result = true, BatchId = id }, ObjectiveTestResult = total
            };
            var process = new LineGhostProcess();
            process.Config.RecipeConfig.CenterLimitPx = 8;
            var v = Step(11);
            Assert.True(await process.Execute(v), v.Result.Msg);
            Assert.True(v.Result.Result);
            process.Config.Direction = LineGhostDirection.Horizontal;
            var h = Step(12);
            Assert.True(await process.Execute(h), h.Result.Msg);
            Assert.False(h.Result.Result);
            Assert.False(total.TotalResult);
            Assert.Equal(new double[] { 0, 0, 6, 0, 0 }, total.DynamicTestResults["LineGhostV"].Select(i => i.Value));
            Assert.Equal(new double[] { 0, 0, 8, 0, 0 }, total.DynamicTestResults["LineGhostH"].Select(i => i.Value));
            Assert.Equal("LineGhostV,P3,6,px,0,8,pass", process.GetObjectiveCsvRows(v.Result)[2].ToCsvLine());
            Assert.Equal("LineGhostH,P3,8,px,0,8,fail", process.GetObjectiveCsvRows(h.Result)[2].ToCsvLine());
            Assert.False(await process.Execute(Step(11)));
            Assert.All(total.DynamicTestResults["LineGhostH"], item => Assert.True(item.MeasurementUnavailable));
            Assert.Equal(6, total.DynamicTestResults["LineGhostV"][2].Value);
            Insert(12, LineGhostDirection.Horizontal, 0);
            Assert.False(await process.Execute(Step(12)));
        }
        finally { File.Delete(path); }

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite,
            InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true
        });
    }
}
