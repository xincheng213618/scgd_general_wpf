using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Results;
using FlowEngineLib.Base;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class LocalImageDatabaseAffinityTests
{
    [Fact]
    public void LocalImageWritesAndPublishesTheBatchResult() => StaTest.Run(() =>
    {
        using var files = new FusionFixture();
        string imagePath = files.Add("source.png", value: 123);
        var endpoint = new MySqlConnectedEndpoint(_ => true, Connect);
        using (var db = endpoint.CreateDbClient()) Init(db);
        const string code = "test-image";
        var batch = new MeasureBatchModel { Code = code };
        FlowMeasurementBatch bound = FlowMeasurementBatch.Insert(batch, endpoint);

        var action = new CVStartCFC(code);
        bound.Bind(action.RuntimeResources);
        ResultMessage? message = null;
        using var subscription = ResultMessageBus.Default.Subscribe(value =>
        {
            if (value.SerialNumber == code) message = value;
        });
        try
        {
            LocalImageResultData result = new TestImageNode { ImageFileUrl = imagePath }.Run(action);
            Assert.True(result.HasRaw);
            using var db = endpoint.CreateDbClient();
            MeasureResultImgModel saved = Assert.Single(db.Queryable<MeasureResultImgModel>().ToList());
            Assert.Equal((result.MasterId, batch.Id, imagePath), (saved.Id, saved.BatchId, saved.FileUrl));
            Assert.Null(JObject.Parse(saved.Params!).Property("NDPort"));
            Assert.Equal(result.MasterId, Assert.IsType<ResultMessage>(message).Data.MasterId);
        }
        finally { action.RuntimeResources.Dispose(); }

        SqlSugarClient Connect() => new(new ConnectionConfig
        {
            DbType = DbType.Sqlite,
            ConnectionString = $"Data Source={Path.Combine(files.Directory, "results.db")};Pooling=False",
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });
    });

    private static void Init(SqlSugarClient db)
    {
        db.CodeFirst.InitTables<MeasureBatchModel>();
        db.CodeFirst.InitTables<MeasureResultImgModel>();
    }

    private sealed class TestImageNode : TestMessageBoxNode
    {
        public LocalImageResultData Run(CVStartCFC action) => Assert.IsType<LocalImageResultData>(ExecuteLocal(action).Data);
    }
}
