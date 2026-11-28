using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.POI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class KeyboardTemplateSaveTests
{
    [Theory]
    [InlineData(0, 4, false, true)]
    [InlineData(5, 0, true, false)]
    [InlineData(0, 0, true, true)]
    public void SavedRectanglePreservesImageEdgeCoordinatesAndExecutionFlags(int x, int y, bool doKey, bool doHalo)
    {
        KBPoiConfig config = new() { DefaultDoKey = doKey, DefaultDoHalo = doHalo };
        var point = EditPoiParam1.CreateSavedKeyRectangle(new Rect(0, 0, 100, 80), new Rect(x, y, 20, 10), "key",
            new KBPoiVMParam(), config, out string? validationError);

        Assert.Null(validationError);
        Assert.NotNull(point);
        var template = new KBJson();
        template.KBKeyRects.Add(point);
        JToken saved = Assert.Single(JObject.Parse(JsonConvert.SerializeObject(template)).Value<JArray>("keyRect")!);
        Assert.Equal(x, saved.Value<int>("x"));
        Assert.Equal(y, saved.Value<int>("y"));
        Assert.Equal(doKey, saved.Value<bool>("doKey"));
        Assert.Equal(doHalo, saved.Value<bool>("doHalo"));
    }

    [Theory]
    [InlineData(-1, 1, 20, 10)]
    [InlineData(1, -1, 20, 10)]
    [InlineData(1, 1, 0, 10)]
    [InlineData(1, 1, 20, 0)]
    public void SaveStillRejectsNegativeCoordinatesAndEmptyRectangles(int x, int y, int width, int height)
    {
        Assert.Null(EditPoiParam1.CreateSavedKeyRectangle(new Rect(0, 0, 100, 80), new Rect(x, y, width, height), "key",
            new KBPoiVMParam(), new KBPoiConfig(), out string? validationError));
        Assert.False(string.IsNullOrWhiteSpace(validationError));
    }

    [Fact]
    public void SaveUpdatesOnlyJsonAndAcceptsAnUnchangedExistingRow()
    {
        using var db = CreateDatabase();
        const string originalJson = "{}";
        const string updatedJson = "{\"keyRect\":[]}";
        int id = db.Insertable(new ModMasterModel { Pid = 150, Name = "Current name", JsonVal = originalJson }).ExecuteReturnIdentity();
        var template = new TemplateJsonKBParam(new ModMasterModel { Id = id, Pid = 150, Name = "Editor name", JsonVal = originalJson });

        Assert.True(EditPoiParam1.TrySaveKeyboardTemplateJson(db, template, updatedJson));
        Assert.True(EditPoiParam1.TrySaveKeyboardTemplateJson(db, template, updatedJson));
        ModMasterModel persisted = db.Queryable<ModMasterModel>().Where(row => row.Id == id).Single();
        Assert.Equal(updatedJson, persisted.JsonVal);
        Assert.Equal("Current name", persisted.Name);
        Assert.Equal(updatedJson, template.TemplateJsonModel.JsonVal);
    }

    [Theory]
    [InlineData(150, true, false)]
    [InlineData(151, false, false)]
    [InlineData(150, false, true)]
    public void SaveFailureKeepsTheLoadedTemplateWhenTheRowIsUnavailable(int databaseCategory, bool softDeleted, bool removed)
    {
        using var db = CreateDatabase();
        const string originalJson = "{}";
        int id = db.Insertable(new ModMasterModel { Pid = databaseCategory, IsDelete = softDeleted, JsonVal = originalJson }).ExecuteReturnIdentity();
        if (removed) db.Deleteable<ModMasterModel>().Where(row => row.Id == id).ExecuteCommand();
        var template = new TemplateJsonKBParam(new ModMasterModel { Id = id, Pid = 150, JsonVal = originalJson });

        Assert.False(EditPoiParam1.TrySaveKeyboardTemplateJson(db, template, "{\"keyRect\":[]}"));
        Assert.Equal(originalJson, template.TemplateJsonModel.JsonVal);
        if (!removed) Assert.Equal(originalJson, db.Queryable<ModMasterModel>().Where(row => row.Id == id).Single().JsonVal);
    }

    private static SqlSugarClient CreateDatabase()
    {
        var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite, IsAutoCloseConnection = false
        });
        db.CodeFirst.InitTables<ModMasterModel>();
        return db;
    }
}
