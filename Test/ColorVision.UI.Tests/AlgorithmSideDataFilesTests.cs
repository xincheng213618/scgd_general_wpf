using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.Ghost2;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.Jsons.PoiAnalysis;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.Themes;
using Microsoft.VisualBasic.FileIO;
using SqlSugar;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class AlgorithmSideDataFilesTests
{
    [Theory]
    [InlineData(ViewResultAlgType.AOI, null)]
    [InlineData(ViewResultAlgType.ARVR_AAFindPoints, "AA")]
    public void DisplayOnlyResultCannotBeSavedAndDoesNotReadDetails(ViewResultAlgType resultType, string? version)
    {
        using var files = new ExportDirectory();
        bool detailsRequested = false;
        var endpoint = new MySqlConnectedEndpoint(_ => false, () =>
        {
            detailsRequested = true;
            throw new IOException("Display-only result details should not be requested for export.");
        });
        var result = new ViewResultAlg
        {
            Id = 21,
            ResultType = resultType,
            Version = version,
            AlgResultMasterModel = new AlgResultMasterModel { DatabaseEndpoint = endpoint },
        };

        Assert.Contains(ResultHandleRegistry.GetInstance().ResultHandles, handler => handler.CanHandle1(result));
        Assert.False(AlgorithmResultDataSaver.CanSave(result));
        Assert.False(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), result, files.OutputDirectory));
        Assert.False(detailsRequested);
        Assert.False(Directory.Exists(files.OutputDirectory));
    }

    [Fact]
    public void BoundGhostExportRetriesItsOriginalDatabaseWhenThatSourceComesBack() => StaTest.Run(() =>
    {
        using var files = new ExportDirectory();
        string source = Path.Combine(files.RootDirectory, "original-ghost.json");
        const string json = "{\"Analysis\":{\"message\":\"original\"}}";
        File.WriteAllText(source, json);
        ConnectionConfig config = new()
        {
            DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
            ConnectionString = $"Data Source={Path.Combine(files.RootDirectory, "original.db")};Pooling=False",
        };
        const int id = 21;
        using (var db = new SqlSugarClient(config))
        {
            db.CodeFirst.InitTables<DetailCommonModel>();
            db.Insertable(new DetailCommonModel { PId = id, ResultJson = JsonSerializer.Serialize(new ResultFile { ResultFileName = source }) }).ExecuteCommand();
        }

        bool available = false;
        var endpoint = new MySqlConnectedEndpoint(_ => false, () => available
            ? new SqlSugarClient(config)
            : throw new IOException("Synthetic original database outage."));
        var result = new ViewResultAlg(new AlgResultMasterModel
        {
            Id = id, ImgFileType = ViewResultAlgType.Ghost, version = "2.0", DatabaseEndpoint = endpoint,
        }, "original-batch");

        Assert.True(AlgorithmResultDataSaver.CanSave(result));
        Assert.False(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), result, files.OutputDirectory));
        Assert.Null(result.ViewResults);
        Assert.False(Directory.Exists(files.OutputDirectory));

        available = true;
        Assert.True(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), result, files.OutputDirectory));
        Assert.Equal(json, File.ReadAllText(Assert.Single(Directory.GetFiles(files.OutputDirectory))));
    });

    [Fact]
    public void GhostExportsKeepOneUnmodifiedJsonDocumentPerResult()
    {
        using var files = new ExportDirectory();
        const string firstJson = "{\r\n  \"Analysis\": {\"message\": \"First\"}\r\n}";
        const string secondJson = "{\"Analysis\": {\"message\": \"Second\"}}";
        ViewResultAlg first = CreateGhost(17, firstJson);
        ViewResultAlg second = CreateGhost(23, secondJson);

        Assert.Empty(AlgorithmResultDataSaver.SaveSelected(new ViewResultContext(), [first, second], files.OutputDirectory));

        AssertDocument(files.Output("Batch-AGhost.json"), firstJson, "First");
        AssertDocument(files.Output("Batch-AGhost_result-Ghost-23.json"), secondJson, "Second");
        Assert.IsType<GhostView>(Assert.Single(second.ViewResults)).Result = firstJson + secondJson;
        Assert.False(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), second, files.OutputDirectory));
        Assert.Equal(2, Directory.GetFiles(files.OutputDirectory).Length);

        ViewResultAlg CreateGhost(int id, string json)
        {
            string path = Path.Combine(files.RootDirectory, $"ghost-{id}.json");
            File.WriteAllText(path, json, Encoding.UTF8);
            return new ViewResultAlg
            {
                Id = id, Batch = "Batch-A", ResultType = ViewResultAlgType.Ghost, Version = "2.0",
                ViewResults = [new GhostView(new DetailCommonModel { ResultJson = JsonSerializer.Serialize(new ResultFile { ResultFileName = path }) })],
            };
        }

        static void AssertDocument(string path, string original, string message)
        {
            Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
            string saved = File.ReadAllText(path);
            Assert.Equal(original, saved);
            using var parsed = JsonDocument.Parse(saved);
            Assert.Equal(message, parsed.RootElement.GetProperty("Analysis").GetProperty("message").GetString());
        }
    }

    [Fact]
    public void PoiAnalysisAppendPreservesBothFieldsAndWritesOneHeader()
    {
        using var files = new ExportDirectory();
        const string content = "Center,\"left\"\r\nrecheck";
        var context = new ViewResultContext();
        ViewResultAlg MakeResult(int id, string text, double value) => new()
        {
            Id = id, Batch = "Batch-A", ResultType = ViewResultAlgType.PoiAnalysis, Version = "1.0",
            ViewResults = [new PoiAnalysisDetailViewReslut { PoiAnalysisResult = new() { result = new() { Content = text, Value = value } } }],
        };

        Assert.Empty(AlgorithmResultDataSaver.SaveSelected(context, [MakeResult(17, content, 1.25), MakeResult(23, "Right", 0)], files.OutputDirectory));

        string path = files.Output("PoiAnalysis_Batch-A.csv");
        Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        using var csv = OpenCsv(path);
        Assert.Equal(["Content", "Value"], csv.ReadFields());
        Assert.Equal([content, 1.25.ToString(CultureInfo.CurrentCulture)], csv.ReadFields());
        Assert.Equal(["Right", "0"], csv.ReadFields());
        Assert.True(csv.EndOfData);
    }

    [Fact]
    public void MtfExportsRetainFlatAndGroupedLegacyColumnsWithoutReplacingSameBatch()
    {
        using var files = new ExportDirectory();
        const string label = "center,\"left\"";
        ViewResultAlg MakeResult(int id, MTFResult data) => new()
        {
            Id = id, Batch = "Batch-A", ResultType = ViewResultAlgType.MTF, Version = "2.0",
            ViewResults = [new MTFDetailViewReslut { MTFResult = data }],
        };
        var first = MakeResult(17, new() { result = [new() { name = label, x = 1, y = 2, w = 3, h = 4, mtfValue = 0 }] });
        var second = MakeResult(23, new()
        {
            resultChild = [new() { name = label, childRects = [new() { x = 5, y = 6, w = 7, h = 8, mtfValue = 0, id = 9 }], Average = 1 }],
        });

        string[] headers = ["name", "x", "y", "w", "h", "mtfValue"];
        Assert.Empty(AlgorithmResultDataSaver.SaveSelected(new ViewResultContext(), [first, second], files.OutputDirectory));
        using var flat = OpenCsv(files.Output("Batch-AMTF.csv"));
        Assert.Equal(headers, flat.ReadFields());
        Assert.Equal([label, "1", "2", "3", "4", "0"], flat.ReadFields());
        Assert.True(flat.EndOfData);
        using var grouped = OpenCsv(files.Output("Batch-AMTF_result-MTF-23.csv"));
        Assert.Equal(headers, grouped.ReadFields());
        Assert.Equal([label, "5", "6", "7", "8", "0", "9"], grouped.ReadFields());
        Assert.Equal([label, "", "", "", "HorizontalAverage", "0"], grouped.ReadFields());
        Assert.Equal([label, "", "", "", "verticalAverage", "0"], grouped.ReadFields());
        Assert.Equal([label, "", "", "", "Average", "1"], grouped.ReadFields());
        Assert.True(grouped.EndOfData);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid JSON")]
    [InlineData("{\"result\":[{\"data\":[{\"frequency\":[1],\"domainSamplingData\":[]}]}]}")]
    public void SfrExportLeavesExistingCsvUnchangedUntilAUsableResultFileArrives(string? initialJson) => StaTest.Run(() =>
    {
        using var files = new ExportDirectory();
        string source = Path.Combine(files.RootDirectory, "sfr.json");
        var (result, database) = CreateFileBackedHistory(files, ViewResultAlgType.SFR);
        using (database)
        {
            database.Insertable(FileBackedDetail(result.Id, source)).ExecuteCommand();
            if (initialJson != null) File.WriteAllText(source, initialJson);
            const string existingCsv = "name,id,frequency,value\r\nExisting,9,0,1\r\n";
            Directory.CreateDirectory(files.OutputDirectory);
            string output = files.Output("Batch-ASFR.csv");
            File.WriteAllText(output, existingCsv, Encoding.UTF8);
            var context = new ViewResultContext();

            Assert.False(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            Assert.Equal(existingCsv, File.ReadAllText(output));
            int menuEntries = result.ContextMenu.Items.Count;

            File.WriteAllText(source, """
                {"result":[{"name":"center,\"left\"","data":[{"id":3,"frequency":[0.125,0.25,0.5],"domainSamplingData":[0.75,0.5]},
                {"id":4,"frequency":[1],"domainSamplingData":[]}]}]}
                """);
            Assert.True(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            Assert.Equal(menuEntries, result.ContextMenu.Items.Count);
            using var csv = OpenCsv(output);
            string[] header = ["name", "id", "frequency", "value"];
            Assert.Equal(header, csv.ReadFields());
            Assert.Equal(["Existing", "9", "0", "1"], csv.ReadFields());
            Assert.Equal(header, csv.ReadFields());
            Assert.Equal(["center,\"left\"", "3", 0.125.ToString(CultureInfo.CurrentCulture), 0.75.ToString(CultureInfo.CurrentCulture)], csv.ReadFields());
            Assert.Equal(["center,\"left\"", "3", 0.25.ToString(CultureInfo.CurrentCulture), 0.5.ToString(CultureInfo.CurrentCulture)], csv.ReadFields());
            Assert.True(csv.EndOfData);
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void SfrExportRejectsAndRetriesMissingOrDuplicateDetailRows(int detailCount) => StaTest.Run(() =>
    {
        using var files = new ExportDirectory();
        string source = Path.Combine(files.RootDirectory, "sfr.json");
        File.WriteAllText(source, """{"result":[{"name":"center","data":[{"id":1,"frequency":[0.5],"domainSamplingData":[0.25]}]}]}""");
        var (result, database) = CreateFileBackedHistory(files, ViewResultAlgType.SFR);
        using (database)
        {
            for (int i = 0; i < detailCount; i++) database.Insertable(FileBackedDetail(result.Id, source)).ExecuteCommand();
            var context = new ViewResultContext();

            Assert.False(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            Assert.False(Directory.Exists(files.OutputDirectory));
            Assert.Null(result.ViewResults);

            database.Deleteable<DetailCommonModel>().Where(row => row.PId == result.Id).ExecuteCommand();
            database.Insertable(FileBackedDetail(result.Id, source)).ExecuteCommand();
            Assert.True(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            Assert.Single(Directory.GetFiles(files.OutputDirectory));
        }
    });

    [Theory]
    [InlineData(null)]
    [InlineData("invalid JSON")]
    [InlineData("{\"result\":[{\"endPoint\":[{\"x\":1,\"y\":2}]}]}")]
    [InlineData("{\"result\":[{\"endPoint\":[{\"x\":1,\"y\":2},{\"y\":3}]}]}")]
    public void LedStripExportLeavesExistingCsvUnchangedUntilTheResultIsUsable(string? initialJson) => StaTest.Run(() =>
    {
        using var files = new ExportDirectory();
        string source = Path.Combine(files.RootDirectory, "led-strip.json");
        var (result, database) = CreateFileBackedHistory(files, ViewResultAlgType.LEDStripDetection);
        using (database)
        {
            database.Insertable(FileBackedDetail(result.Id, source)).ExecuteCommand();
            if (initialJson != null) File.WriteAllText(source, initialJson);
            const string existingCsv = "name,physicalLength,pixLength,x1,y1,x2,y2\r\nExisting,1,2,3,4,5,6\r\n";
            Directory.CreateDirectory(files.OutputDirectory);
            string output = files.Output("Batch-ALEDStripDetection_LEDStripV2.csv");
            File.WriteAllText(output, existingCsv, Encoding.UTF8);
            byte[] previousBytes = File.ReadAllBytes(output);
            var context = new ViewResultContext();

            Assert.False(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            Assert.Null(result.ViewResults);
            Assert.Equal(previousBytes, File.ReadAllBytes(output));
            var rawFileCommands = result.ContextMenu.Items.OfType<MenuItem>().Where(item => Equals(item.CommandParameter, source)).ToArray();
            Assert.Equal(2, rawFileCommands.Length);
            Assert.All(rawFileCommands, item => Assert.Equal(initialJson != null, item.Command.CanExecute(source)));

            File.WriteAllText(source, """
                {"result":[{"name":"Left,\"top\"","physicalLength":1.25,"pixLength":4,"endPoint":[{"x":0,"y":-1},{"x":2,"y":3},{}]}]}
                """);
            Assert.True(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            Assert.Equal(rawFileCommands, result.ContextMenu.Items.OfType<MenuItem>().Where(item => Equals(item.CommandParameter, source)).ToArray());
            Assert.True(File.ReadAllBytes(output).AsSpan().StartsWith(previousBytes));
            using var csv = OpenCsv(output);
            string[] header = ["name", "physicalLength", "pixLength", "x1", "y1", "x2", "y2"];
            Assert.Equal(header, csv.ReadFields());
            Assert.Equal(["Existing", "1", "2", "3", "4", "5", "6"], csv.ReadFields());
            Assert.Equal(header, csv.ReadFields());
            Assert.Equal(["Left,\"top\"", 1.25.ToString(CultureInfo.CurrentCulture), "4", "0", (-1).ToString(CultureInfo.CurrentCulture), "2", "3"], csv.ReadFields());
            Assert.True(csv.EndOfData);
        }
    });

    [Fact]
    public void LedStripExportAcceptsAnExplicitEmptyResult() => StaTest.Run(() =>
    {
        using var files = new ExportDirectory();
        string source = Path.Combine(files.RootDirectory, "led-strip.json");
        File.WriteAllText(source, """{"result":[]}""");
        var (result, database) = CreateFileBackedHistory(files, ViewResultAlgType.LEDStripDetection);
        using (database)
        {
            database.Insertable(FileBackedDetail(result.Id, source)).ExecuteCommand();
            Assert.True(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), result, files.OutputDirectory));
            using var csv = OpenCsv(files.Output("Batch-ALEDStripDetection_LEDStripV2.csv"));
            Assert.Equal(["name", "physicalLength", "pixLength", "x1", "y1", "x2", "y2"], csv.ReadFields());
            Assert.True(csv.EndOfData);
        }
    });

    [Theory]
    [InlineData("{broken")]
    [InlineData("""{"result":{}}""")]
    [InlineData("""{"result":{"D_Fov":0,"H_Fov":"NaN"}}""")]
    [InlineData("""{"result":{"D_Fov":0,"d_fov":12}}""")]
    public void FovExportValidatesAllDetailsBeforeWritingAndCanRetry(string? initialJson) => StaTest.Run(() =>
    {
        using var files = new ExportDirectory();
        string first = Path.Combine(files.RootDirectory, "first-fov.json");
        string second = Path.Combine(files.RootDirectory, "second-fov.json");
        File.WriteAllText(first, """{"result":{"D_Fov":0,"H_Fov":27.5}}""");
        if (initialJson != null) File.WriteAllText(second, initialJson);
        var (result, database) = CreateFileBackedHistory(files, ViewResultAlgType.FOV);
        using (database)
        {
            database.Insertable(FileBackedDetail(result.Id, first)).ExecuteCommand();
            database.Insertable(FileBackedDetail(result.Id, second)).ExecuteCommand();
            var context = new ViewResultContext();

            Assert.False(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            Assert.Null(result.ViewResults);
            Assert.False(Directory.Exists(files.OutputDirectory));

            File.WriteAllText(second, """{"Result":{"D_Fov":"14.75","clolorVisionH_Fov":24,"V_FOV":null}}""");
            Assert.True(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            Assert.True(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
            using var csv = OpenCsv(Assert.Single(Directory.GetFiles(files.OutputDirectory, "FOV_*.csv")));
            Assert.Equal(["WriteTime", "result", "D_Fov", "H_Fov", "V_FOV", "ClolorVisionH_Fov", "ClolorVisionV_Fov", "LeftDownToRightUp", "LeftUpToRightDown"], csv.ReadFields());
            for (int repeat = 0; repeat < 2; repeat++)
            {
                Assert.Equal(["0", 27.5.ToString(CultureInfo.CurrentCulture), "", "", "", "", ""], csv.ReadFields()![2..]);
                Assert.Equal([14.75.ToString(CultureInfo.CurrentCulture), "", "", "24", "", "", ""], csv.ReadFields()![2..]);
            }
            Assert.True(csv.EndOfData);
        }
    });

    [Fact]
    public void FovHistoryRendersRecordedZeroAndKeepsMissingAngleBlank() => StaTest.Run(() =>
    {
        using var files = new ExportDirectory();
        string source = Path.Combine(files.RootDirectory, "fov.json");
        File.WriteAllText(source, """{"result":{"D_Fov":0}}""");
        var (result, database) = CreateFileBackedHistory(files, ViewResultAlgType.FOV);
        using (database)
        {
            database.Insertable(FileBackedDetail(result.Id, source)).ExecuteCommand();
            var grid = new GridView();
            var list = new ListView { View = grid };
            var context = new ViewResultContext { ListView = list, LeftGridViewColumnVisibilitys = [] };
            var handler = new ViewHandleDFOV();
            handler.Load(context, result);
            handler.Handle(context, result);

            object row = Assert.Single(list.Items.Cast<object>());
            var actualAngle = new TextBlock { DataContext = row };
            var missingAngle = new TextBlock { DataContext = row };
            BindingOperations.SetBinding(actualAngle, TextBlock.TextProperty, grid.Columns[0].DisplayMemberBinding);
            BindingOperations.SetBinding(missingAngle, TextBlock.TextProperty, grid.Columns[1].DisplayMemberBinding);
            Assert.Equal("0", actualAngle.Text);
            Assert.Equal(string.Empty, missingAngle.Text);
        }
    });

    [Theory]
    [InlineData(null)]
    [InlineData(FovMeasurementMode.FourCorners)]
    [InlineData(FovMeasurementMode.CurvedBoundary)]
    [InlineData(FovMeasurementMode.CurvedBoundary, true)]
    public async Task LocalFovHistoryDrawsSavedGeometryAndRecordedAngles(FovMeasurementMode? mode, bool missingCoordinate = false)
    {
        bool curved = mode == FovMeasurementMode.CurvedBoundary;
        await WpfTestHost.Invoke(async () =>
        {
            var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
            foreach (ResourceDictionary dictionary in theme)
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
            try
            {
                using var files = new ExportDirectory();
                string imagePath = Path.Combine(files.RootDirectory, "fov-source.png");
                const int width = 240;
                const int height = 160;
                PngBitmapEncoder encoder = new();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 120, 144, PixelFormats.Gray8, null, new byte[width * height], width)));
                using (FileStream imageFile = File.Create(imagePath)) encoder.Save(imageFile);

                LuminousAreaPoint[] corners = [new(10, 20), new(210, 20), new(210, 120), new(10, 120)];
                string[] cornerNames = ["LT", "RT", "RB", "LB"];
                // A saved centre chord crosses the tilted sides well before their tips.
                // Replaying it must not substitute today's detected corner pair.
                FovBoundaryGeometry boundary = new()
                {
                    Center = new(110, 70), Left = new(35, 70), Right = new(185, 70), Top = new(110, 20), Bottom = new(110, 120),
                    DiagonalPoints = [corners[0], new(170, 40), corners[2], new(50, 100)],
                    Contour = [corners[0], new(160, 20), corners[2], new(60, 120)]
                };
                string sidePath = Path.Combine(files.RootDirectory, "fov-measurement.json");
                File.WriteAllText(sidePath, """{"result":{"D_Fov":26.125,"H_Fov":24.375,"V_FOV":10.625,"clolorVisionH_Fov":24.25,"clolorVisionV_Fov":9.75,"leftDownToRightUp":26,"leftUpToRightDown":26.25}}""");
                var (result, database) = CreateFileBackedHistory(files, ViewResultAlgType.FOV);
                using (database)
                using (ImageView image = new())
                {
                    result.FilePath = imagePath;
                    result.POITemplateName = "LocalFOV";
                    result.ResultCode = 0;
                    result.AlgResultMasterModel.ImgFile = imagePath;
                    result.AlgResultMasterModel.TName = "LocalFOV";
                    result.AlgResultMasterModel.ResultCode = 0;
                    result.AlgResultMasterModel.Params = JsonSerializer.Serialize(new
                    {
                        Algorithm = "LocalFOV2",
                        MeasurementMode = mode?.ToString(),
                        BoundaryMode = curved ? "CurvedBoundary" : "RobustV2",
                        FovDist = 9410d,
                        cameraDegrees = 74.2,
                        Boundary = curved ? boundary : null,
                        Corners = corners.Take(curved ? 0 : corners.Length).Select((point, index) => new { Name = cornerNames[index], point.X, point.Y })
                    });
                    if (missingCoordinate)
                    {
                        var saved = System.Text.Json.Nodes.JsonNode.Parse(result.AlgResultMasterModel.Params)!;
                        saved["Boundary"]!["Left"]!.AsObject().Remove("X");
                        result.AlgResultMasterModel.Params = saved.ToJsonString();
                    }
                    database.Insertable(FileBackedDetail(result.Id, sidePath)).ExecuteCommand();
                    var context = new ViewResultContext
                    {
                        ImageView = image,
                        ListView = new ListView { View = new GridView() },
                        LeftGridViewColumnVisibilitys = [],
                        SideTextBox = new TextBox()
                    };
                    ViewHandleDFOV handler = new();
                    handler.Load(context, result);
                    handler.Handle(context, result);
                    await image.ImageOpenCompletion.WaitAsync(TimeSpan.FromSeconds(10));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                    BitmapSource bitmap = Assert.IsAssignableFrom<BitmapSource>(image.ViewBitmapSource);
                    Assert.Equal(width, bitmap.PixelWidth);
                    Assert.Single(context.ListView.Items.Cast<object>());
                    DrawingVisualBase[] overlay = image.EditorContext.DrawEditorContext.DrawCanvas.Visuals.OfType<DrawingVisualBase>()
                        .Where(visual => Equals(visual.BaseAttribute.Tag, AlgorithmResultOverlay.FovTag)).ToArray();
                    if (missingCoordinate)
                    {
                        Assert.Empty(overlay);
                        return;
                    }
                    DVPolygon outline = Assert.Single(overlay.OfType<DVPolygon>());
                    double scaleX = 96 / bitmap.DpiX;
                    double scaleY = 96 / bitmap.DpiY;
                    Assert.Equal((curved ? boundary.Contour : corners).Select(point => new Point(point.X * scaleX, point.Y * scaleY)), outline.Attribute.Points);
                    Assert.Equal(4, overlay.OfType<DVLine>().Count());
                    var diagonal = curved ? boundary.DiagonalPoints : corners;
                    Assert.Contains(overlay.OfType<DVLine>(), line => line.Attribute.Points.SequenceEqual(
                        new[] { diagonal[3], diagonal[1] }.Select(p => new Point(p.X * scaleX, p.Y * scaleY))));
                    DVCircleText[] labels = overlay.OfType<DVCircleText>().ToArray();
                    Assert.Equal(curved ? 3 : 7, labels.Length);
                    Assert.Contains(labels, label => label.Attribute.Msg == $"H {24.25:F4}°");
                    Assert.Contains(labels, label => label.Attribute.Msg == $"V {9.75:F4}°");
                    Assert.Contains(labels, label => label.Attribute.Msg == $"D {26.125:F4}°");
                }
            }
            finally
            {
                foreach (ResourceDictionary dictionary in theme)
                    Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            }
        });
    }

    private static (ViewResultAlg Result, SqlSugarClient Database) CreateFileBackedHistory(ExportDirectory files, ViewResultAlgType type)
    {
        ConnectionConfig config = new()
        {
            DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
            ConnectionString = $"Data Source={Path.Combine(files.RootDirectory, "history.db")};Pooling=False",
        };
        var database = new SqlSugarClient(config);
        database.CodeFirst.InitTables<DetailCommonModel>();
        var endpoint = new MySqlConnectedEndpoint(_ => false, () => new SqlSugarClient(config));
        return (new ViewResultAlg(new AlgResultMasterModel
        {
            Id = 23, ImgFileType = type, version = "2.0", DatabaseEndpoint = endpoint,
        }, "Batch-A"), database);
    }

    private static DetailCommonModel FileBackedDetail(int id, string path) =>
        new() { PId = id, ResultJson = JsonSerializer.Serialize(new ResultFile { ResultFileName = path }) };

    [Theory]
    [InlineData(ViewResultAlgType.POI_Y_V2)]
    [InlineData(ViewResultAlgType.KB)]
    public void RawSideDataKeepsNameAndJsonInTwoOriginalCells(ViewResultAlgType type)
    {
        using var files = new ExportDirectory();
        string annotation = Path.Combine(files.RootDirectory, "annotation.png");
        if (type == ViewResultAlgType.KB) WriteKeyboardAnnotation(annotation, 10);
        const string name = "Shift,\"left\"\r\nrow";
        const string value = "[{\"Y\":0,\"PixNumber\":4},\r\nnull]";
        ViewResultAlg result = Result(type, 17, name, annotation);
        Assert.IsType<PoiPointResultModel>(Assert.Single(result.ViewResults)).Value = value;
        result.ViewResults.Add(new PoiPointResultModel { PoiName = "one\ntwo", Value = "three\rfour" });

        AlgorithmResultDataSaver.Save(new ViewResultContext(), result, files.OutputDirectory);

        string path = files.Output("Batch-A.csv");
        Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        string text = File.ReadAllText(path, Encoding.UTF8);
        Assert.StartsWith($"PoiName,Value{Environment.NewLine}", text);
        Assert.EndsWith(Environment.NewLine, text);
        using var csv = OpenCsv(path);
        Assert.Equal(["PoiName", "Value"], csv.ReadFields());
        Assert.Equal([name, value], csv.ReadFields());
        Assert.Equal(["one\ntwo", "three\rfour"], csv.ReadFields());
        Assert.True(csv.EndOfData);
    }

    [Fact]
    public void KeyboardCieSideDataKeepsItsHeaderOrderAndCultureFormattedValues()
    {
        using var files = new ExportDirectory();
        ViewResultAlg result = Result(ViewResultAlgType.KB_Output_CIE, 17, "Shift,\"left\"");
        Assert.IsType<PoiPointResultModel>(Assert.Single(result.ViewResults)).Value = """
            {"KeyLv":1.25,"HaloLv":7,
             "KeyCIE":{"U":0.1,"V":0.2,"X":0.3,"Y":0.4,"CCT":6500,"Wave":560},
             "HaloCIE":{"U":0.5,"V":0.6,"X":0.7,"Y":0.8,"CCT":6200,"Wave":580}}
            """;
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            AlgorithmResultDataSaver.Save(new ViewResultContext(), result, files.OutputDirectory);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }

        using var csv = OpenCsv(files.Output("Batch-A.csv"));
        Assert.Equal(
            ["PoiName", "KeyLv", "HaloLv", "KeyCIE_U", "KeyCIE_V", "KeyCIE_X", "KeyCIE_Y", "KeyCIE_CCT", "KeyCIE_Wave",
             "HaloCIE_U", "HaloCIE_V", "HaloCIE_X", "HaloCIE_Y", "HaloCIE_CCT", "HaloCIE_Wave"],
            csv.ReadFields());
        Assert.Equal(
            ["Shift,\"left\"", "1,25", "7", "0,1", "0,2", "0,3", "0,4", "6500", "560", "0,5", "0,6", "0,7", "0,8", "6200", "580"],
            csv.ReadFields());
        Assert.True(csv.EndOfData);
    }

    [Theory]
    [InlineData(ViewResultAlgType.POI_Y, "POI_Y_Batch-A")]
    [InlineData(ViewResultAlgType.POI_XYZ, "POI_XYZ_Batch-A")]
    [InlineData(ViewResultAlgType.POI_Y_V2, "Batch-A")]
    public void PoiHandlersPreserveLegacyOutputAndAllocateResultRevisions(ViewResultAlgType type, string legacyStem)
    {
        using var files = new ExportDirectory();
        IResultHandleBase handler = type switch
        {
            ViewResultAlgType.POI_Y => new ViewHanlePOIY(),
            ViewResultAlgType.POI_XYZ => new ViewHanlePOIXZY(),
            _ => new ViewHandleRealPOI(),
        };
        string legacyPath = files.Output($"{legacyStem}.csv");
        handler.SideSave(Result(type, 17, "First"), files.OutputDirectory);
        byte[] original = File.ReadAllBytes(legacyPath);

        handler.SideSave(Result(type, 23, "Second"), files.OutputDirectory);
        handler.SideSave(Result(type, 23, "Second revision"), files.OutputDirectory);

        Assert.Equal(original, File.ReadAllBytes(legacyPath));
        Assert.Contains("First", File.ReadAllText(legacyPath));
        Assert.Contains("Second", File.ReadAllText(files.Output($"{legacyStem}_result-{type}-23.csv")));
        Assert.Contains("Second revision", File.ReadAllText(files.Output($"{legacyStem}_result-{type}-23-2.csv")));
        Assert.Equal(3, Directory.GetFiles(files.OutputDirectory).Length);
    }

    [Fact]
    public void KeyboardHandlerUsesTheSameRevisionForCsvAndImageAfterStalePartial()
    {
        using var files = new ExportDirectory();
        var handler = new ViewHandleKB();
        string annotation = Path.Combine(files.RootDirectory, "annotation.png");
        byte[] firstImage = WriteKeyboardAnnotation(annotation, 10);
        handler.SideSave(Result(ViewResultAlgType.KB, 17, "First", annotation), files.OutputDirectory);
        string legacyCsv = files.Output("Batch-A.csv");
        byte[] original = File.ReadAllBytes(legacyCsv);

        string stale = files.Output("annotation_result-KB_Raw-23.png");
        File.WriteAllBytes(stale, [99]);
        byte[] secondImage = WriteKeyboardAnnotation(annotation, 40);
        handler.SideSave(Result(ViewResultAlgType.KB_Raw, 23, "Second", annotation), files.OutputDirectory);

        Assert.Equal(original, File.ReadAllBytes(legacyCsv));
        Assert.Equal(firstImage, File.ReadAllBytes(files.Output("annotation.png")));
        Assert.Equal(new byte[] { 99 }, File.ReadAllBytes(stale));
        Assert.Equal(secondImage, File.ReadAllBytes(files.Output("annotation_result-KB_Raw-23-2.png")));
        Assert.Contains("Second", File.ReadAllText(files.Output("Batch-A_result-KB_Raw-23-2.csv")));
        Assert.Equal(5, Directory.GetFiles(files.OutputDirectory).Length);
    }

    [Fact]
    public async Task ConcurrentPoiExportsDoNotReplaceEachOthersMeasurements()
    {
        using var files = new ExportDirectory();
        string[] markers = ["First", "Second", "Third", "Fourth"];
        Task[] saves = markers.Select((marker, index) => Task.Run(() => new ViewHandleRealPOI()
            .SideSave(Result(ViewResultAlgType.RealPOI, index + 1, marker), files.OutputDirectory))).ToArray();
        await Task.WhenAll(saves);

        string[] outputs = Directory.GetFiles(files.OutputDirectory);
        Assert.Equal(markers.Length, outputs.Length);
        Assert.Contains(files.Output("Batch-A.csv"), outputs);
        string[] contents = outputs.Select(File.ReadAllText).ToArray();
        foreach (string marker in markers)
            Assert.Single(contents, content => content.Contains(marker, StringComparison.Ordinal));
    }

    [Fact]
    public void FailedStagedWriteLeavesTheExistingExportAndNoTemporaryFiles()
    {
        using var files = new ExportDirectory();
        Directory.CreateDirectory(files.OutputDirectory);
        string existing = files.Output("Batch-A.csv");
        File.WriteAllText(existing, "previous export");

        Assert.Throws<InvalidDataException>(() =>
            AlgorithmSideDataFiles.Write(Result(ViewResultAlgType.RealPOI, 17, "Failed"), files.OutputDirectory, "Batch-A.csv", stagingPath =>
            {
                File.WriteAllText(stagingPath, "incomplete");
                throw new InvalidDataException("simulated export interruption");
            }));

        Assert.Equal("previous export", File.ReadAllText(existing));
        Assert.Equal(existing, Assert.Single(Directory.EnumerateFiles(files.OutputDirectory)));
    }

    [Fact]
    public void KeyboardHandlerRollsBackItsNewImageWhenTheCsvCannotBePromoted()
    {
        using var files = new ExportDirectory();
        string annotation = Path.Combine(files.RootDirectory, "annotation.png");
        byte[] originalImage = WriteKeyboardAnnotation(annotation, 10);
        ViewResultAlg result = Result(ViewResultAlgType.KB, 17, "Failed", annotation);
        result.Batch = new string('A', 280);

        Assert.ThrowsAny<IOException>(() => new ViewHandleKB().SideSave(result, files.OutputDirectory));

        Assert.Empty(Directory.EnumerateFiles(files.OutputDirectory));
        Assert.Equal(originalImage, File.ReadAllBytes(annotation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeyboardHandlerRejectsUnreadableAnnotationsAndCanRetryTheSamePath(bool isEmpty)
    {
        using var files = new ExportDirectory();
        string annotation = Path.Combine(files.RootDirectory, "annotation.png");
        byte[] originalImage = WriteKeyboardAnnotation(annotation, 10);
        var context = new ViewResultContext();
        Assert.True(AlgorithmResultDataSaver.TrySave(context, Result(ViewResultAlgType.KB, 17, "Original", annotation), files.OutputDirectory));
        string originalCsvPath = files.Output("Batch-A.csv");
        byte[] originalCsv = File.ReadAllBytes(originalCsvPath);

        byte[] invalidImage = isEmpty ? [] : [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        File.WriteAllBytes(annotation, invalidImage);
        ViewResultAlg next = Result(ViewResultAlgType.KB, 23, "Next", annotation);
        Assert.False(AlgorithmResultDataSaver.TrySave(context, next, files.OutputDirectory));
        Assert.Equal(2, Directory.GetFiles(files.OutputDirectory).Length);
        Assert.Equal(originalCsv, File.ReadAllBytes(originalCsvPath));
        Assert.Equal(originalImage, File.ReadAllBytes(files.Output("annotation.png")));
        Assert.Equal(invalidImage, File.ReadAllBytes(annotation));

        byte[] repairedImage = WriteKeyboardAnnotation(annotation, 40);
        Assert.True(AlgorithmResultDataSaver.TrySave(context, next, files.OutputDirectory));
        Assert.Contains("Next", File.ReadAllText(files.Output("Batch-A_result-KB-23.csv")));
        Assert.Equal(repairedImage, File.ReadAllBytes(files.Output("annotation_result-KB-23.png")));
        Assert.Equal(4, Directory.GetFiles(files.OutputDirectory).Length);
    }

    private static byte[] WriteKeyboardAnnotation(string path, byte pixel)
    {
        BitmapSource bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Gray8, null, new[] { pixel }, 1);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (FileStream stream = File.Create(path)) encoder.Save(stream);
        return File.ReadAllBytes(path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeyboardHandlerReportsMissingAnnotationWithoutPublishingPartialCsv(bool hasPath)
    {
        using var files = new ExportDirectory();
        string? annotation = hasPath ? Path.Combine(files.RootDirectory, "missing.png") : null;

        Assert.Throws<FileNotFoundException>(() => new ViewHandleKB()
            .SideSave(Result(ViewResultAlgType.KB, 17, "Failed", annotation), files.OutputDirectory));

        if (Directory.Exists(files.OutputDirectory))
            Assert.Empty(Directory.EnumerateFiles(files.OutputDirectory));
    }

    private static TextFieldParser OpenCsv(string path)
    {
        var csv = new TextFieldParser(path, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        csv.SetDelimiters(",");
        return csv;
    }

    private static ViewResultAlg Result(ViewResultAlgType type, int id, string marker, string? annotation = null)
    {
        IViewResult detail = type switch
        {
            ViewResultAlgType.POI_Y => new PoiResultCIEYData { Id = 1, Name = marker, Y = 5 },
            ViewResultAlgType.POI_XYZ => new PoiResultCIExyuvData { Id = 1, Name = marker, Y = 5 },
            _ => new PoiPointResultModel { PoiName = marker, Value = "5" },
        };
        return new ViewResultAlg
        {
            Id = id,
            ResultType = type,
            Batch = "Batch-A",
            ResultImagFile = annotation ?? string.Empty,
            ViewResults = [detail],
        };
    }

    private sealed class ExportDirectory : IDisposable
    {
        internal string RootDirectory { get; } = Directory.CreateTempSubdirectory("ColorVision-AlgorithmSideData-").FullName;
        internal string OutputDirectory => Path.Combine(RootDirectory, "exports");
        internal string Output(string fileName) => Path.Combine(OutputDirectory, fileName);

        public void Dispose()
        {
            if (Directory.Exists(OutputDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(OutputDirectory))
                    File.Delete(file);
                Directory.Delete(OutputDirectory);
            }
            foreach (string file in Directory.EnumerateFiles(RootDirectory))
                File.Delete(file);
            Directory.Delete(RootDirectory);
        }
    }
}
