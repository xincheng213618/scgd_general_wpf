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
