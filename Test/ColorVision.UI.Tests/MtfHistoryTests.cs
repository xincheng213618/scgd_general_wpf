using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using Microsoft.VisualBasic.FileIO;
using SqlSugar;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using Resources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.UI.Tests;

public sealed class MtfHistoryTests
{
    private static readonly string[] Columns = ["name", "x", "y", "w", "h", "mtfValue"];

    [Theory]
    [InlineData(null)]
    [InlineData("{bad")]
    [InlineData("{}")]
    [InlineData("{\"resultChild\":[null]}")]
    public void UnavailableHistoryRetriesAndEmptyGroupsExportTheFlatMeasurements(string? initialJson) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        if (initialJson != null) File.WriteAllText(history.JsonPath, initialJson);
        history.SourceAvailable = false;
        Assert.False(history.Save());
        Assert.Null(history.Result.ViewResults);

        history.SourceAvailable = true;
        Assert.False(history.Save());
        Assert.Null(history.Result.ViewResults);
        Assert.False(Directory.Exists(history.OutputDirectory));
        MenuItem rawFile = RawFileMenu(history.Result);
        Assert.Equal(history.JsonPath, rawFile.CommandParameter);
        Assert.Equal(initialJson != null, rawFile.Command.CanExecute(rawFile.CommandParameter));
        int menuCount = history.Result.ContextMenu.Items.Count;

        File.WriteAllText(history.JsonPath, """
            {"resultChild":[],"result":[{"name":"Left,\"top\"","x":1,"y":2,"w":3,"h":4,"mtfValue":0}]}
            """);
        Assert.True(history.Save());
        Assert.Same(rawFile, RawFileMenu(history.Result));
        Assert.True(rawFile.Command.CanExecute(rawFile.CommandParameter));
        Assert.Equal(menuCount + 1, history.Result.ContextMenu.Items.Count);
        Assert.Equal(2, CountPoiMenus(history.Result));

        using var csv = ReadCsv(history.CsvPath);
        Assert.Equal(Columns, csv.ReadFields());
        Assert.Equal(["Left,\"top\"", "1", "2", "3", "4", "0"], csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    [Fact]
    public void GroupedOnlyHistoryExportsWithoutFlatGeometryOrPoiCommand() => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.JsonPath, """
            {"resultChild":[{"name":"Group","childRects":[{"x":5,"y":6,"w":7,"h":8,"mtfValue":0,"id":9}],
            "Average":1,"horizontalAverage":2,"verticalAverage":3}]}
            """);
        var handler = new ViewHandleMTF2();
        history.Context.ListView.ItemsSource = new[] { "Previous result" };
        handler.Load(history.Context, history.Result);
        handler.Handle(history.Context, history.Result);

        Assert.Null(history.Context.ListView.ItemsSource);
        Assert.Single(history.Result.ViewResults);
        Assert.Equal(1, CountPoiMenus(history.Result));
        Assert.Equal(history.JsonPath, RawFileMenu(history.Result).CommandParameter);
        Assert.True(history.Save());
        Assert.True(history.Save());
        Assert.Equal(2, Directory.GetFiles(history.OutputDirectory).Length);
        using var csv = ReadCsv(history.CsvPath);
        Assert.Equal(Columns, csv.ReadFields());
        Assert.Equal(["Group", "5", "6", "7", "8", "0", "9"], csv.ReadFields());
        Assert.Equal(["Group", "", "", "", "HorizontalAverage", "2"], csv.ReadFields());
        Assert.Equal(["Group", "", "", "", "verticalAverage", "3"], csv.ReadFields());
        Assert.Equal(["Group", "", "", "", "Average", "1"], csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    [Theory]
    [InlineData("{\"result\":[]}")]
    [InlineData("{\"resultChild\":[]}")]
    public void ExplicitEmptyResultIsAHeaderOnlyExport(string json) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.JsonPath, json);

        Assert.True(history.Save());
        using var csv = ReadCsv(history.CsvPath);
        Assert.Equal(Columns, csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    private static MenuItem RawFileMenu(ViewResultAlg result) => Assert.Single(result.ContextMenu.Items.OfType<MenuItem>(),
        item => Equals(item.Header, string.Format(Resources.SelectResultSetFormat, "2.0")));

    private static int CountPoiMenus(ViewResultAlg result) => result.ContextMenu.Items.OfType<MenuItem>().Count(item => Equals(item.Header, Resources.CreateToPOI));

    private static TextFieldParser ReadCsv(string path)
    {
        TextFieldParser reader = new(path, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        reader.SetDelimiters(",");
        return reader;
    }

    private sealed class History : IDisposable
    {
        private readonly FusionFixture files = new();
        private readonly SqlSugarClient database;

        public History()
        {
            ConnectionConfig config = new()
            {
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                ConnectionString = $"Data Source={Path.Combine(files.Directory, "mtf.db")};Pooling=False",
            };
            database = new SqlSugarClient(config);
            database.CodeFirst.InitTables<DetailCommonModel>();
            Result = new ViewResultAlg
            {
                Id = 67, Batch = "Batch-A", Version = "2.0", ResultType = ViewResultAlgType.MTF,
                AlgResultMasterModel = new AlgResultMasterModel
                {
                    DatabaseEndpoint = new MySqlConnectedEndpoint(_ => false, () => SourceAvailable
                        ? new SqlSugarClient(config) : throw new IOException("Synthetic history source outage.")),
                },
            };
            Context = new ViewResultContext { ListView = new ListView { View = new GridView() }, LeftGridViewColumnVisibilitys = new() };
        }

        public bool SourceAvailable { get; set; } = true;
        public ViewResultAlg Result { get; }
        public ViewResultContext Context { get; }
        public string JsonPath => Path.Combine(files.Directory, "mtf.json");
        public string OutputDirectory => Path.Combine(files.Directory, "output");
        public string CsvPath => Path.Combine(OutputDirectory, "Batch-AMTF.csv");

        public void InsertDetail() => database.Insertable(new DetailCommonModel
        {
            PId = Result.Id, ResultJson = JsonSerializer.Serialize(new ResultFile { ResultFileName = JsonPath }),
        }).ExecuteCommand();

        public bool Save() => AlgorithmResultDataSaver.TrySave(Context, Result, OutputDirectory);

        public void Dispose()
        {
            database.Dispose();
            files.Dispose();
        }
    }
}
