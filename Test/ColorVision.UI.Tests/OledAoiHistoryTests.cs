using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.OLEDAOI;
using SqlSugar;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.UI.Tests;

public sealed class OledAoiHistoryTests
{
    private const string Header = "name,x,y,w,h,mtfValue";
    private const string FlatResult = """{"result":[{"name":"center","x":1,"y":2,"w":3,"h":4,"mtfValue":0}],"resultChild":[]}""";
    private const string FlatCsvRow = "center,1,2,3,4,0";

    [Fact]
    public void EmptyGroupsUseFlatRowsAndKeepTheLegacyRepeatedHeader() => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.JsonPath, FlatResult);

        Assert.True(history.TrySave());
        MenuItem poi = Assert.Single(history.MenuItems, item => Equals(item.Header, EngineResources.CreateToPOI)
            && !ReferenceEquals(item.Command, history.Result.ExportToPoiCommand));
        Assert.True(poi.Command.CanExecute(poi.CommandParameter));
        Assert.True(history.TrySave());

        Assert.Equal([Header, FlatCsvRow, Header, FlatCsvRow], File.ReadAllLines(history.CsvPath));
        Assert.Same(poi, Assert.Single(history.MenuItems, item => Equals(item.Header, EngineResources.CreateToPOI)
            && !ReferenceEquals(item.Command, history.Result.ExportToPoiCommand)));
    });

    [Fact]
    public void PopulatedGroupsTakePriorityAndKeepDetailIdAndAverageRows() => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.JsonPath, """
            {"result":[{"name":"flat","x":1,"y":2,"w":3,"h":4,"mtfValue":0}],
             "resultChild":[{"name":"group","childRects":[{"x":5,"y":6,"w":7,"h":8,"mtfValue":0,"id":9}],
                             "horizontalAverage":1,"verticalAverage":2,"Average":3}]}
            """);

        Assert.True(history.TrySave());
        Assert.Equal([Header, "group,5,6,7,8,0,9", "group,,,,HorizontalAverage,1", "group,,,,verticalAverage,2", "group,,,,Average,3"],
            File.ReadAllLines(history.CsvPath));
    });

    [Fact]
    public void GroupOnlyResultCanBeSelectedAndExported() => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.JsonPath, """{"resultChild":[{"name":"region","horizontalAverage":0,"verticalAverage":2,"Average":1}]}""");
        var handler = new ViewHandleOLEDAOI();

        handler.Load(history.Context, history.Result);
        handler.Handle(history.Context, history.Result);
        Assert.Null(history.Context.ListView.ItemsSource);
        Assert.True(history.TrySave());
        Assert.Equal([Header, "region,,,,HorizontalAverage,0", "region,,,,verticalAverage,2", "region,,,,Average,1"], File.ReadAllLines(history.CsvPath));
    });

    [Theory]
    [InlineData("""{"result":[]}""")]
    [InlineData("""{"resultChild":[]}""")]
    [InlineData("""{"result":[],"resultChild":[]}""")]
    public void ExplicitEmptyInspectionKeepsTheHeaderOnlyExport(string json) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.JsonPath, json);

        Assert.True(history.TrySave());
        Assert.Equal([Header], File.ReadAllLines(history.CsvPath));
    });

    [Theory]
    [InlineData(null)]
    [InlineData("{bad")]
    [InlineData("{}")]
    [InlineData("""{"result":null,"resultChild":null}""")]
    [InlineData("""{"result":{"name":"not an array"}}""")]
    [InlineData("""{"result":[{"unknown":1}],"resultChild":[]}""")]
    [InlineData("""{"result":[null]}""")]
    [InlineData("""{"result":[{"name":"bad dimension","w":-1}]}""")]
    [InlineData("""{"resultChild":[{"name":"group","childRects":[null]}]}""")]
    [InlineData("""{"resultChild":[{}]}""")]
    public void UnusableResultPreservesExistingCsvAndCanRetry(string? initialJson) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        if (initialJson != null) File.WriteAllText(history.JsonPath, initialJson);
        File.WriteAllLines(history.CsvPath, [Header, "old,3,4,5,6,7"], Encoding.UTF8);
        byte[] oldCsv = File.ReadAllBytes(history.CsvPath);

        Assert.True(AlgorithmResultDataSaver.CanSave(history.Result));
        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.Equal(oldCsv, File.ReadAllBytes(history.CsvPath));
        Assert.Single(history.MenuItems, item => Equals(item.Header, EngineResources.Debug));
        MenuItem raw = history.OpenResultMenu;
        Assert.Equal(history.JsonPath, raw.CommandParameter);
        Assert.Equal(initialJson != null, raw.Command.CanExecute(raw.CommandParameter));

        File.WriteAllText(history.JsonPath, FlatResult);
        Assert.True(history.TrySave());
        Assert.Same(raw, history.OpenResultMenu);
        Assert.True(raw.Command.CanExecute(raw.CommandParameter));
        Assert.Single(history.MenuItems, item => Equals(item.Header, EngineResources.Debug));
        Assert.Equal([Header, "old,3,4,5,6,7", Header, FlatCsvRow], File.ReadAllLines(history.CsvPath));
    });

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void MissingOrAmbiguousDetailDoesNotCreateCsvAndCanRetry(int detailCount) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        File.WriteAllText(history.JsonPath, FlatResult);
        for (int i = 0; i < detailCount; i++) history.InsertDetail();

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.False(File.Exists(history.CsvPath));
        Assert.Single(history.MenuItems, item => Equals(item.Header, EngineResources.Debug));

        history.Database.Deleteable<DetailCommonModel>().Where(row => row.PId == history.Result.Id).ExecuteCommand();
        history.InsertDetail();

        Assert.True(history.TrySave());
        Assert.Single(history.MenuItems, item => Equals(item.Header, EngineResources.Debug));
        Assert.Equal([Header, FlatCsvRow], File.ReadAllLines(history.CsvPath));
    });

    private sealed class History : IDisposable
    {
        private readonly FusionFixture files = new();

        public History()
        {
            ConnectionConfig config = new()
            {
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                ConnectionString = $"Data Source={Path.Combine(files.Directory, "oled-aoi.db")};Pooling=False",
            };
            Database = new SqlSugarClient(config);
            Database.CodeFirst.InitTables<DetailCommonModel>();
            Result = new ViewResultAlg
            {
                Id = 73, Batch = "Batch-A", Version = "2.0", ResultType = ViewResultAlgType.OLEDAOI,
                AlgResultMasterModel = new AlgResultMasterModel { DatabaseEndpoint = new MySqlConnectedEndpoint(_ => false, () => new SqlSugarClient(config)) },
            };
        }

        public ViewResultContext Context { get; } = new()
        {
            ListView = new ListView { View = new GridView() },
            LeftGridViewColumnVisibilitys = [],
        };
        public SqlSugarClient Database { get; }
        public ViewResultAlg Result { get; }
        public string JsonPath => Path.Combine(files.Directory, "oled-aoi.json");
        public string CsvPath => Path.Combine(files.Directory, "Batch-AOLEDAOI.csv");
        public IEnumerable<MenuItem> MenuItems => Result.ContextMenu.Items.OfType<MenuItem>();
        public MenuItem OpenResultMenu => Assert.Single(MenuItems, item => Equals(item.Header, string.Format(EngineResources.OpenResultSetFormat, "2.0")));

        public void InsertDetail() => Database.Insertable(new DetailCommonModel
        {
            PId = Result.Id, ResultJson = JsonSerializer.Serialize(new ResultFile { ResultFileName = JsonPath }),
        }).ExecuteCommand();

        public bool TrySave() => AlgorithmResultDataSaver.TrySave(Context, Result, files.Directory);

        public void Dispose()
        {
            Database.Dispose();
            files.Dispose();
        }
    }
}
