using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm.LocalMtf;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor.Algorithms.Mtf;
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
    [InlineData(4532, 3452, 72, 44)]
    [InlineData(4538, 3444, 60, 60)]
    [InlineData(4539, 3445, 63, 37)]
    [InlineData(0, 0, 81, 42)]
    [InlineData(9488, 6316, 80, 64)]
    public void PoiTemplateReusesTheHistoryMeasurementRectangle(int x, int y, int width, int height)
    {
        var item = new MTFItem { name = "Center_0F", id = 2, x = x, y = y, w = width, h = height };
        PoiPoint point = item.ToPoiPoint();
        Assert.Equal(item.id, point.Id);
        Assert.Equal(PoiShape.Rect, point.PointType);
        Assert.Equal((x + width / 2d, y + height / 2d), (point.PixX, point.PixY));

        var snapshot = TemplatePoi.CreatePortableSnapshot(new PoiParam { PoiPoints = { point } });
        var rectangle = Assert.Single(LocalMtfRoiAdapter.BuildRegions(snapshot.PoiPoints, 9568, 6380));
        Assert.Equal(new MtfRoi(item.name, x, y, width, height), rectangle);
    }

    [Fact]
    public void IntegerPoiStorageKeepsTheNonSquareMeasurementBounds()
    {
        var item = new MTFItem { name = "R", x = 13, y = 22, w = 72, h = 44 };
        var restored = new PoiPoint(new PoiDetailModel(1, item.ToPoiPoint()));
        var rectangle = Assert.Single(LocalMtfRoiAdapter.BuildRegions([restored], 85, 66));
        Assert.Equal(new MtfRoi("R", 13, 22, 72, 44), rectangle);
    }

    [Fact]
    public void FourPartPoiUsesChildIdsWithoutChangingHistoryOrCollidingWithExistingNames()
    {
        string[] names = ["A", "Solo", "A", "A", "A_3", "A_3_1", "a"];
        int[] ids = [3, 0, 0, 3, 1, 2, 0];
        var items = names.Select((name, i) => new MTFItem { name = name, id = ids[i], x = 10 * i, y = 1, w = 8, h = 6 }).ToArray();

        var points = ViewHandleMTF2.CreatePoiPoints(items);
        var regions = LocalMtfRoiAdapter.BuildRegions(points, 68, 7);
        Assert.Equal(["A_3_2", "Solo", "A_0", "A_3_3", "A_3", "A_3_1", "a"], regions.Select(r => r.name));
        Assert.Equal(items.Select(item => item.x), regions.Select(r => r.x));
        Assert.Equal(ids, points.Select(point => point.Id));
        Assert.Equal(names, items.Select(item => item.name));
        Assert.Equal(points.Select(p => p.Name), ViewHandleMTF2.CreatePoiPoints(items).Select(p => p.Name));
    }

    [Fact]
    public void DuplicateNamesFitPoiStorageWithoutSplittingUnicodeOrCollidingAfterTruncation()
    {
        string prefix = new string('字', 252) + "\U0001F4A1";
        var items = new[] { prefix + "A", prefix + "B", prefix + "A", prefix + "B" }
            .Select(name => new MTFItem { name = name, id = 0, w = 8, h = 6 });
        var points = ViewHandleMTF2.CreatePoiPoints(items);
        Assert.Equal(4, points.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count());
        var utf8 = new UTF8Encoding(false, true);
        Assert.All(points, point =>
        {
            Assert.InRange(point.Name.Length, 1, 255);
            Assert.Equal(point.Name, utf8.GetString(utf8.GetBytes(point.Name)));
        });
    }

    [Fact]
    public void EmptyPoiNamesAreNotReplacedWithFabricatedMeasurementNames()
    {
        string[] names = ["", "", " ", " "];
        var items = names.Select(name => new MTFItem { name = name, w = 8, h = 6 });
        Assert.Equal(names, ViewHandleMTF2.CreatePoiPoints(items).Select(p => p.Name));
    }

    [Fact]
    public void MissingChildIdsSkipReservedSuffixesInMeasurementOrder()
    {
        var items = Enumerable.Range(0, 512).Select(_ => new MTFItem { name = "Center", w = 16, h = 16 });
        var points = ViewHandleMTF2.CreatePoiPoints(items.Append(new MTFItem { name = "Center_0_256" }));

        Assert.Equal("Center_0", points[0].Name);
        Assert.Equal("Center_0_255", points[255].Name);
        Assert.Equal("Center_0_257", points[256].Name);
        Assert.Equal("Center_0_512", points[511].Name);
        Assert.Equal("Center_0_256", points[512].Name);
    }

    [Theory]
    [InlineData(true, 9568, 6380)]
    [InlineData(true, 1280, 720)]
    [InlineData(false, 9568, 6380)]
    public void MissingImageUsesCaptureDimensionsOrACanvasContainingAllMeasurements(bool sourceAvailable, int width, int height) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertCapture(width, height);
        history.SourceAvailable = sourceAvailable;
        MTFItem[] items =
        [
            new() { name = "Right", x = 9005, y = 2, w = 63, h = 37 },
            new() { name = "Bottom", x = 260, y = 6100, w = 60, h = 40 },
        ];
        var template = TemplatePoi.CreatePortableSnapshot(ViewHandleMTF2.CreatePoiTemplate(history.Result, items));
        if (sourceAvailable) Assert.Equal((Math.Max(width, 9068), Math.Max(height, 6140)), (template.Width, template.Height));
        var regions = LocalMtfRoiAdapter.BuildRegions(template.PoiPoints, template.Width, template.Height);
        Assert.Equal(items.Select(item => new MtfRoi(item.name, item.x, item.y, item.w, item.h)), regions);
        Assert.Equal(history.Result.FilePath, template.PoiConfig.BackgroundFilePath);
    });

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
    public void InvalidRectangleKeepsTheWholeCsvButCannotCreateAPartialTemplate() => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.JsonPath, """
            {"result":[{"name":"A","x":1,"y":2,"w":30,"h":40},{"name":"B","x":10,"y":20,"w":-5,"h":8}]}
            """);
        Assert.True(history.Save());
        Assert.Equal(1, CountPoiMenus(history.Result));
        using var csv = ReadCsv(history.CsvPath);
        Assert.Equal(Columns, csv.ReadFields());
        Assert.Equal("A", csv.ReadFields()![0]);
        Assert.Equal(["B", "10", "20", "-5", "8", ""], csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    [Theory]
    [InlineData(0, 0, 20, -1)]
    [InlineData(0, 0, 0, 4)]
    [InlineData(-1, 1, 20, 20)]
    [InlineData(int.MaxValue, 0, 1, 1)]
    [InlineData(0, int.MaxValue, 1, 1)]
    public void UnrepresentableRoiIsRejectedBeforeCreatingThePoiTemplate(int x, int y, int width, int height) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        MTFItem[] items = [new() { w = 16, h = 20 }, new() { x = x, y = y, w = width, h = height }];
        Assert.Throws<InvalidDataException>(() => ViewHandleMTF2.CreatePoiTemplate(history.Result, items));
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

        public void InsertCapture(int width, int height)
        {
            database.CodeFirst.InitTables<MeasureResultImgModel>();
            Result.AlgResultMasterModel.BatchId = 13;
            Result.FilePath = Path.Combine(files.Directory, "missing.cvraw");
            database.Insertable(new MeasureResultImgModel
            {
                BatchId = 13, RawFile = Result.FilePath, ImgFrameInfo = JsonSerializer.Serialize(new { width, height }),
            }).ExecuteCommand();
        }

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
