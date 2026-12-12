using ColorVision.Engine;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.Engine.Templates.Flow.Versioning;
using Microsoft.Data.Sqlite;
using SqlSugar;

namespace ColorVision.UI.Tests;

public sealed class FlowTemplateIdentityTests
{
    [Fact]
    public void ExplicitWindowSaveConditionDoesNotUseSharedBaseline()
    {
        var flowParam = new FlowParam
        {
            LoadedContentHash = new string('b', 64),
        };
        var condition = new FlowTemplateSaveCondition(
            new string('a', 64));

        string? expected =
            TemplateFlow.ResolveExpectedContentHash(
                flowParam,
                condition);

        Assert.Equal(new string('a', 64), expected);
    }

    [Fact]
    public void GuidResourceCodeSurvivesTemplateAndResourceIdChanges()
    {
        const string code = "de782aa3dfe84fc482825c12bbb2df65";

        string? before = FlowTemplateIdentity.Create(12, 101, code);
        string? afterReorderOrImport = FlowTemplateIdentity.Create(
            99,
            404,
            "DE782AA3-DFE8-4FC4-8282-5C12BBB2DF65");

        Assert.Equal("flow:de782aa3dfe84fc482825c12bbb2df65", before);
        Assert.Equal(before, afterReorderOrImport);
    }

    [Fact]
    public void LegacyResourceIdentitySurvivesTemplateOrderSwap()
    {
        string? before = FlowTemplateIdentity.Create(12, 101, "legacy-name");
        string? afterReorder = FlowTemplateIdentity.Create(99, 101, "legacy-name");

        Assert.Equal("flow-resource:101", before);
        Assert.Equal(before, afterReorder);
    }

    [Fact]
    public void UnsavedFlowFallsBackToTemplateIdentity()
    {
        Assert.Equal(
            "flow-template:12",
            FlowTemplateIdentity.Create(12, null, null));
        Assert.Null(FlowTemplateIdentity.Create(0, null, null));
    }

    [Fact]
    public void ServerListReadsBoundedBatchesAndKeepsResourceIdentityAndOrder()
    {
        using var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite });
        db.CodeFirst.InitTables<ModDetailModel, SysResourceModel>();
        const string code = "de782aa3dfe84fc482825c12bbb2df65";
        int resource = db.Insertable(new SysResourceModel { Name = "canvas", Code = code, Value = "AQID" }).ExecuteReturnIdentity();
        var masters = Enumerable.Range(1, 501).Reverse().Select(id => new ModMasterModel { Id = id }).ToArray();
        db.Insertable(masters.Select(master => new ModDetailModel
        {
            Pid = master.Id, SysPid = 42, ValueA = resource.ToString(), ValueB = "old", IsDelete = true, IsEnable = false
        }).ToArray()).ExecuteCommand();
        int queries = 0;
        db.Aop.OnLogExecuting = (_, _) => queries++;

        var rows = TemplateFlow.ReadFlowRows(db, masters).ToArray();

        Assert.Equal(4, queries);
        Assert.Equal(masters, rows.Select(row => row.Master));
        Assert.All(rows, row =>
        {
            Assert.Equal(resource, row.ResourceId);
            Assert.Equal(code, row.Code);
            var detail = Assert.Single(row.Details);
            Assert.Equal(row.Master.Id, detail.Pid);
            Assert.Equal(42, detail.SysPid);
            Assert.Equal("AQID", detail.Value);
            Assert.Equal("old", detail.ValueB);
            Assert.True(detail.IsDelete);
            Assert.False(detail.IsEnable);
        });
    }

    [Fact]
    public void ServerListUsesOriginalFirstDetailAndPreservesMissingAndInvalidReferences()
    {
        using var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite });
        db.CodeFirst.InitTables<ModDetailModel, SysResourceModel>();
        int resource = db.Insertable(new SysResourceModel { Name = "legacy", Code = "existing", Value = "AQID" }).ExecuteReturnIdentity();
        db.Insertable(new[]
        {
            new ModDetailModel { Pid = 10, ValueA = resource.ToString() },
            new ModDetailModel { Pid = 10, ValueA = "99" },
            new ModDetailModel { Pid = 11, ValueA = "99" },
            new ModDetailModel { Pid = 12, ValueA = "bad" },
            new ModDetailModel { Pid = 14, ValueA = resource.ToString() }
        }).ExecuteCommand();
        var masters = Enumerable.Range(10, 4).Select(id => new ModMasterModel { Id = id }).ToArray();
        var original = TemplateFlow.ReadFlowRows(db, [masters[0]]).Single();
        var queries = new List<string>();
        db.Aop.OnLogExecuting = (sql, _) => queries.Add(sql);

        var rows = TemplateFlow.ReadFlowRows(db, masters).ToArray();

        Assert.Equal(3, queries.Count);
        Assert.Equal(4, rows.Length);
        Assert.Equal(original.Details.Select(d => (d.ValueA, d.Value)), rows[0].Details.Select(d => (d.ValueA, d.Value)));
        Assert.Equal((original.ResourceId, original.Code), (rows[0].ResourceId, rows[0].Code));
        Assert.Equal(99, rows[1].ResourceId);
        Assert.Null(rows[1].Code);
        Assert.Null(Assert.Single(rows[1].Details).Value);
        Assert.Null(rows[2].ResourceId);
        Assert.Null(rows[2].Code);
        Assert.Empty(rows[3].Details);
        Assert.Null(rows[3].ResourceId);
    }

    [Fact]
    public void RefreshReadsThePinnedServerTemplateAndRequiresItsOriginalIdentity()
    {
        string connectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        using var databaseLifetime = new SqliteConnection(connectionString);
        databaseLifetime.Open();
        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = connectionString, DbType = DbType.Sqlite, IsAutoCloseConnection = true,
        });
        using var db = Open();
        db.CodeFirst.InitTables<ModMasterModel, ModDetailModel, SysResourceModel>();
        int id = db.Insertable(new ModMasterModel { Name = "Stored flow", Pid = 11 }).ExecuteReturnIdentity();
        var endpoint = new TemplateDatabase(() => true, Open);
        var current = new FlowParam
        {
            Id = id, Name = "Old flow", DataBase64 = "c3RhbGU=", Database = endpoint,
            FlowKey = FlowTemplateIdentity.Create(id, null, null),
        };

        var reloaded = Assert.IsType<FlowParam>(TemplateFlow.ReadLatestSavedFlow(current));
        Assert.NotSame(current, reloaded);
        Assert.Same(endpoint, reloaded.Database);
        Assert.Equal(id, reloaded.Id);
        Assert.Equal("Stored flow", reloaded.Name);
        Assert.Empty(reloaded.DataBase64);
        Assert.Equal(FlowSemanticHash.ComputeBinaryHash([]), reloaded.LoadedContentHash);

        current.FlowKey = "flow-resource:456";
        Assert.Null(TemplateFlow.ReadLatestSavedFlow(current));
        db.Deleteable<ModMasterModel>().Where(item => item.Id == id).ExecuteCommand();
        Assert.Null(TemplateFlow.ReadLatestSavedFlow(reloaded));
    }

    [Fact]
    public void RuntimeVersionIdentityStaysOutOfTemplateJson()
    {
        var flow = new FlowParam
        {
            DataBase64 = "U1RORAE=",
            FlowKey = "flow:runtime-only",
            TemplateRevision = 8,
            TemplateContentHash = new string('a', 64),
            LoadedContentHash = new string('c', 64),
        };

        string newtonsoftJson =
            Newtonsoft.Json.JsonConvert.SerializeObject(flow);
        string systemTextJson =
            System.Text.Json.JsonSerializer.Serialize(flow);
        foreach (string json in new[]
                 {
                     newtonsoftJson,
                     systemTextJson,
                 })
        {
            Assert.DoesNotContain("FlowKey", json);
            Assert.DoesNotContain("TemplateRevision", json);
            Assert.DoesNotContain("TemplateContentHash", json);
            Assert.DoesNotContain("LoadedContentHash", json);
        }
    }
}
