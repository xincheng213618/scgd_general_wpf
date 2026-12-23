using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.TrailingWidth;
using ColorVision.Engine.Templates.POI;
using ColorVision.FileIO;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using Newtonsoft.Json.Linq;
using SqlSugar;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class LocalTrailingWidthTests
{
    [Fact]
    public void OldTwoEdgeResultsRemainViewableButCannotPassAsFourEdgeResults()
    {
        const string json = """
            {"imageWidth":90,"imageHeight":60,"rows":1,"columns":1,"blocks":[
              {"point":1,"x":20,"y":15,"width":40,"height":30,"sampleTop":22,"sampleHeight":15,
               "peak":0.9,"left30X":21,"left80X":27,"right80X":55,"right30X":57,"reason":""}]}
            """;
        var legacy = TrailingWidthHistory.Parse(json, "TrailingV1");
        Assert.Equal((0.3, 0.8), (legacy.LowRatio, legacy.HighRatio));
        var block = Assert.Single(legacy.Blocks);
        Assert.Equal(6, block.MaxPx);
        Assert.Null(block.TopPx);
        Assert.Null(block.BottomPx);
        var geometry = Assert.Single(TrailingWidthOverlayRenderer.CreateArtifacts(legacy).OfType<ColorVision.Algorithms.AlgorithmGeometryArtifact>());
        Assert.Equal(5, geometry.Geometries.Count);
        Assert.Throws<InvalidDataException>(() => TrailingWidthHistory.Read([new() { PId = 7, ResultJson = json }], 7));
        Assert.Throws<InvalidDataException>(() => TrailingWidthHistory.Parse(json.Replace("0.9", "230"), "TrailingV1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PoiRemapsToSearchRegionBeforePersistenceAndHistoryDisplay(bool explicitCorners)
    {
        using var files = new FusionFixture();
        var storage = new PoiTemplateStorage(new LocalTemplateStore(Path.Combine(files.Directory, "area.db")), () => false);
        var region = new PoiParam
        {
            Name = Guid.NewGuid().ToString("N"),
            PoiPoints = [new() { PointType = PoiShape.Rect, PixX = 60, PixY = 30, PixWidth = 100, PixHeight = 40 }]
        };
        storage.Save(region);
        var (area, template) = WpfTestHost.Invoke(() =>
        {
            var area = new TemplateModel<PoiParam>(region.Name, region);
            var canvas = new PoiParam { Width = 200, Height = 160 };
            int x = 0, y = 0;
            if (explicitCorners)
            {
                canvas.Width = 300;
                canvas.Height = 250;
                x = 20;
                y = 40;
                canvas.LeftTopX = canvas.LeftBottomX = x;
                canvas.LeftTopY = canvas.RightTopY = y;
                canvas.RightTopX = canvas.RightBottomX = x + 200;
                canvas.LeftBottomY = canvas.RightBottomY = y + 160;
            }
            var model = new TemplateModel<PoiParam>(Guid.NewGuid().ToString("N"), canvas);
            model.Value.PoiPoints.Add(new PoiPoint { PointType = PoiShape.Point, Name = "PointInt1" });
            model.Value.PoiPoints.Add(new PoiPoint { PointType = PoiShape.LeftTopRect, Name = "右块", PixX = x + 130, PixY = y + 40, PixWidth = 40, PixHeight = 80 });
            model.Value.PoiPoints.Add(new PoiPoint { PointType = PoiShape.Point, Name = "左块", PixX = x + 40, PixY = y + 80 });
            TemplatePoi.Params.Add(area);
            TemplatePoi.Params.Add(model);
            return (area, model);
        });
        try
        {
            var original = new LocalTrailingWidthNode
            {
                PoiTemplateName = template.Key, LowRatio = 0.2, HighRatio = 0.975,
                SearchRegion = new(800, 800, 100, 40), SearchRegionPoiTemplate = area.Key,
                Rows = 1, Columns = 2 // Even a matching grid must not reorder or reshape the POI list.
            };
            original.Create();
            var node = new LocalTrailingWidthNode();
            node.OnLoadNode(STNodeSavedState.Parse(original.GetSaveData()).Properties);
            var (measurement, history) = RunTwoBlocks(node, true, false, false)!.Value;
            Assert.True(measurement.UsePoi);
            Assert.Equal((2, 1), (measurement.Rows, measurement.Columns));
            Assert.Equal((0.2, 0.975), (measurement.LowRatio, measurement.HighRatio));
            Assert.Equal(("右块", "左块"), (measurement.Blocks[0].PoiName, measurement.Blocks[1].PoiName));
            Assert.True(measurement.Blocks[0].X > measurement.Blocks[1].X);
            var audit = JObject.Parse(history.AlgResultMasterModel.Params!);
            Assert.Equal(area.Key, audit.Value<string>("SearchRegionPoiTemplate"));
            Assert.Equal(template.Key, audit.Value<string>("PoiTemplateName"));
            Assert.Equal(85, audit["PoiPoints"]![0]!.Value<double>("X"));
            Assert.Equal(30, audit["PoiPoints"]![0]!.Value<double>("Y"));
            Assert.Equal(30, audit["PoiPoints"]![1]!.Value<double>("X"));
            Assert.Equal(10, audit["SearchRegion"]!.Value<int>("X"));
            Assert.Equal(PoiShape.LeftTopRect, template.Value.PoiPoints[1].PointType);

            node.LowRatio = 0.3;
            node.HighRatio = 0.8;
            WpfTestHost.Invoke(() =>
            {
                using var image = CalibratedRawDisplayTests.CreateView();
                var grid = new GridView();
                var context = new ViewResultContext
                {
                    ImageView = image, ListView = new ListView { View = grid }, LeftGridViewColumnVisibilitys = [], SideTextBox = new()
                };
                new ViewHandleTrailingWidth().Handle(context, history);
                var headers = grid.Columns.Select(c => c.Header).ToArray();
                Assert.Contains("POI 名称", headers);
                Assert.Contains("左 20% 列", headers);
                Assert.Contains($"下 {97.5:G12}% 行", headers);
            });
        }
        finally
        {
            WpfTestHost.Invoke(() =>
            {
                TemplatePoi.Params.Remove(area);
                TemplatePoi.Params.Remove(template);
            });
        }
    }

    [Fact]
    public void OnlyNamedRegionRevealsLayoutAndClearingItRestoresGrid() => WpfTestHost.Invoke(() =>
    {
        var node = new LocalTrailingWidthNode();
        DockPanel BindRow(string property)
        {
            var row = new DockPanel();
            PropertyEditorHelper.ApplyVisibilityBinding(row, typeof(LocalTrailingWidthNode).GetProperty(property)!, node);
            return row;
        }

        var converters = new ResourceDictionary
        {
            ["bool2VisibilityConverter"] = new BooleanToVisibilityConverter(),
            ["bool2VisibilityConverter1"] = new ColorVision.Themes.Converter.BooleanToVisibilityReConverter()
        };
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        dictionaries.Add(converters);
        DockPanel layout, rectangle, rows, columns;
        try
        {
            layout = BindRow(nameof(node.PoiTemplateName));
            rectangle = BindRow(nameof(node.SearchRegion));
            rows = BindRow(nameof(node.Rows));
            columns = BindRow(nameof(node.Columns));
        }
        finally { dictionaries.Remove(converters); }
        Assert.Equal(Visibility.Collapsed, layout.Visibility);
        node.SearchRegion = new(10, 10, 100, 40);
        Assert.Equal(Visibility.Collapsed, layout.Visibility);
        node.SearchRegionPoiTemplate = "区域";
        Assert.Equal(Visibility.Visible, layout.Visibility);
        Assert.Equal(Visibility.Collapsed, rectangle.Visibility);
        Assert.Equal(Visibility.Visible, rows.Visibility);
        node.PoiTemplateName = "布点";
        Assert.Equal(Visibility.Collapsed, rows.Visibility);
        Assert.Equal(Visibility.Collapsed, columns.Visibility);
        node.SearchRegionPoiTemplate = " ";
        Assert.Equal(Visibility.Collapsed, layout.Visibility);
        Assert.Equal(Visibility.Visible, rectangle.Visibility);
        Assert.Equal(Visibility.Visible, rows.Visibility);
        Assert.Equal(Visibility.Visible, columns.Visibility);
        Assert.Equal(new Int32Rect(10, 10, 100, 40), node.SearchRegion);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HiddenLayoutDoesNotRunOrAppearInMeasurementAfterReload(bool manualRectangle)
    {
        var original = new LocalTrailingWidthNode
        {
            Rows = 1, Columns = 2, SearchRegionPoiTemplate = "区域", PoiTemplateName = "unavailable",
            SearchRegion = manualRectangle ? new(10, 10, 100, 40) : Int32Rect.Empty
        };
        original.SearchRegionPoiTemplate = "";
        original.Create();
        var node = new LocalTrailingWidthNode();
        node.OnLoadNode(STNodeSavedState.Parse(original.GetSaveData()).Properties);
        var (measurement, history) = RunTwoBlocks(node, true, false, false)!.Value;
        Assert.False(measurement.UsePoi);
        Assert.Equal((1, 2), (measurement.Rows, measurement.Columns));
        var audit = JObject.Parse(history.AlgResultMasterModel.Params!);
        Assert.Equal("", audit.Value<string>("PoiTemplateName"));
        Assert.Equal(manualRectangle ? 10 : 0, audit["SearchRegion"]!.Value<int>("X"));
    }

    [Fact]
    public void LegacyEmptyRegionIgnoresHiddenTemplateAndBlankTemplateUsesTheSelectedRegion()
    {
        var original = new LocalTrailingWidthNode { Rows = 1, Columns = 2, PoiTemplateName = "unavailable" };
        original.Create();
        var saved = STNodeSavedState.Parse(original.GetSaveData()).Properties;
        saved.Remove(nameof(LocalTrailingWidthNode.SearchRegionPoiTemplate));
        var node = new LocalTrailingWidthNode();
        node.OnLoadNode(saved);
        Assert.False(node.HasSearchRegion);
        Assert.False(node.HasPoiTemplate);
        var (full, _) = RunTwoBlocks(node, true, false, false)!.Value;
        Assert.False(full.UsePoi);
        Assert.Equal((1, 2), (full.Rows, full.Columns));

        node = new LocalTrailingWidthNode { Rows = 1, Columns = 2, SearchRegion = new(10, 10, 100, 40), PoiTemplateName = " " };
        Assert.True(node.HasSearchRegion);
        Assert.False(node.HasPoiTemplate);
        var (selected, history) = RunTwoBlocks(node, true, false, false)!.Value;
        Assert.False(selected.UsePoi);
        Assert.Equal(10, JObject.Parse(history.AlgResultMasterModel.Params!)["SearchRegion"]!.Value<int>("X"));
    }

    [Fact]
    public void OnlyInputRequiresAnImage()
    {
        var node = new LocalTrailingWidthNode { SearchRegion = new(10, 10, 100, 40), PoiTemplateName = "unused" };
        node.Create();
        var input = Assert.Single(node.GetAllInputOptions());
        Assert.Equal("IN_IMG", input.Text);
        var output = Assert.Single(node.GetAllOutputOptions());
        var action = new CVStartCFC(Guid.NewGuid().ToString("N")) { PersistResults = false };
        using var resources = action.RuntimeResources;
        input.ReceiveData(action);
        Assert.True(SpinWait.SpinUntil(() => output.Data is CVStartCFC, TimeSpan.FromSeconds(10)));
        var completed = Assert.IsType<CVStartCFC>(output.Data);
        Assert.False(completed.IsRunning);
        Assert.Contains("原图", completed.Data["Msg"]?.ToString());
    }

    [Fact]
    public void HistoryAllowsBothSidesToReachTheSamePeakAtOneHundredPercent()
    {
        const string json = """
            {"imageWidth":90,"imageHeight":60,"rows":1,"columns":1,"lowRatio":0.2,"highRatio":1,"blocks":[
              {"point":1,"x":20,"y":15,"width":40,"height":30,"sampleTop":22,"sampleHeight":15,
               "peak":0.9,"left30X":21,"left80X":40,"right80X":40,"right30X":57,"reason":"",
               "sampleLeft":30,"sampleWidth":20,"verticalPeak":0.9,"top30Y":18,"top80Y":30,"bottom80Y":30,"bottom30Y":40}]}
            """;
        var point = Assert.Single(TrailingWidthHistory.Parse(json).Blocks);
        Assert.Equal((19, 17, 12, 10), (point.LeftPx, point.RightPx, point.TopPx, point.BottomPx));
        Assert.Throws<InvalidDataException>(() => TrailingWidthHistory.Parse(json.Replace("\"highRatio\":1", "\"highRatio\":0.2")));
        Assert.Throws<InvalidDataException>(() => TrailingWidthHistory.Parse(json.Replace("\"peak\":0.9", "\"peak\":\"Infinity\"")));
        Assert.Throws<InvalidDataException>(() => TrailingWidthHistory.Parse(json.Replace("\"verticalPeak\":0.9", "\"verticalPeak\":\"NaN\"")));
    }

    [Fact]
    public void StoredCieImagePreservesActualLuminancePeaksThroughFlowAndHistory()
    {
        var node = new LocalTrailingWidthNode { Rows = 1, Columns = 2 };
        var (measurement, history) = RunTwoBlocks(node, true, false, false, Input.CieFile)!.Value;
        Assert.EndsWith(".cvcie", history.AlgResultMasterModel.ImgFile);
        Assert.All(measurement.Blocks, block => Assert.Equal((230d, 230d), (block.Peak, block.VerticalPeak)));
    }

    [Fact]
    public void LegacyRawOptionsAreIgnoredWhileThresholdsStayEditableAndGreenFollowsTheResultOrientation()
    {
        var original = new LocalTrailingWidthNode { Rows = 1, Columns = 2, LowRatio = 0.2, HighRatio = 0.9 };
        original.Create();
        var saved = STNodeSavedState.Parse(original.GetSaveData()).Properties;
        saved[nameof(original.Channel)] = "2"u8.ToArray();
        saved[nameof(original.DecodeExponent)] = "4"u8.ToArray();
        var node = new LocalTrailingWidthNode();
        node.OnLoadNode(saved);
        var metadata = FlowNodePropertyMetadataProvider.Instance;
        var visible = node.GetType().GetProperties().Where(metadata.IsPropertyManaged).Where(metadata.IsBrowsable).Select(p => p.Name);
        Assert.DoesNotContain(nameof(node.Channel), visible);
        Assert.DoesNotContain(nameof(node.DecodeExponent), visible);
        Assert.Contains(nameof(node.LowRatio), visible);
        Assert.Contains(nameof(node.HighRatio), visible);
        var (measurement, _) = RunTwoBlocks(node, true, false, false, Input.MirroredGreen)!.Value;
        Assert.Equal((0.2, 0.9), (measurement.LowRatio, measurement.HighRatio));
        Assert.Equal((25, 80), (measurement.Blocks[0].X, measurement.Blocks[1].X));
        Assert.All(measurement.Blocks, block => Assert.Equal(230d / 255, block.Peak!.Value, 6));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void CompleteGridPersistsOnlyWhenEnabled(bool persist, bool clipped, bool rejectDetail) =>
        RunTwoBlocks(new LocalTrailingWidthNode { Rows = 1, Columns = 2 }, persist, clipped, rejectDetail);

    private enum Input { Gray, CieFile, MirroredGreen }

    private static (TrailingWidthMeasurement Measurement, ViewResultAlg History)? RunTwoBlocks(
        LocalTrailingWidthNode node, bool persist, bool clipped, bool rejectDetail, Input input = Input.Gray)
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
            var pixels = new byte[120 * 60];
            for (int y = 20; y < 40; y++)
            {
                Array.Fill(pixels, (byte)230, y * 120 + (clipped ? 0 : 20), 20);
                Array.Fill(pixels, (byte)230, y * 120 + 75, 20);
            }
            if (input == Input.CieFile)
            {
                var yPlane = pixels.Select(value => value == 0 ? -2f : value).ToArray();
                string file = path + ".cvcie";
                Assert.True(CVFileUtil.WriteCIEFile(file, MemoryMarshal.AsBytes(yPlane.AsSpan()).ToArray(), 60, 120, 32, 1));
                db.CodeFirst.InitTables(typeof(MeasureResultImgModel));
                int id = db.Insertable(new MeasureResultImgModel { BatchId = batch.Id, FileUrl = file }).ExecuteReturnIdentity();
                action.MasterValue(null!, id, (int)CVCommCore.CVResultType.Algorithm_Calibration);
            }
            else
            {
                bool green = input == Input.MirroredGreen;
                byte[] raw = green ? new byte[3 * pixels.Length] : pixels;
                if (green)
                    for (int i = 0; i < pixels.Length; i++) raw[3 * i + 1] = pixels[i];
                var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata
                {
                    Width = 120, Height = 60, SourceBpp = 8, Channels = green ? 3 : 1, PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
                    FlipMode = green ? CVImageFlipMode.Y : CVImageFlipMode.None
                }, raw.Length, 0);
                using (var lease = frame.Acquire()) Marshal.Copy(raw, 0, lease.RawPointer, raw.Length);
                action.SetCurrentFrame(frame);
            }
            node.Create();
            var output = Assert.Single(node.GetAllOutputOptions());
            Assert.Single(node.GetAllInputOptions()).ReceiveData(action);
            Assert.True(SpinWait.SpinUntil(() => output.Data is CVStartCFC, TimeSpan.FromSeconds(10)));
            var completed = Assert.IsType<CVStartCFC>(output.Data);
            Assert.True(completed.IsRunning == (!clipped && !rejectDetail), completed.Data.GetValueOrDefault("Msg")?.ToString());
            var masters = db.Queryable<AlgResultMasterModel>().ToList();
            var details = db.Queryable<DetailCommonModel>().ToList();
            if (!persist || clipped || rejectDetail)
            {
                Assert.Empty(masters);
                Assert.Empty(details);
                return null;
            }
            var master = Assert.Single(masters);
            var saved = JObject.Parse(Assert.Single(details).ResultJson!);
            Assert.Same(saved["blocks"], Assert.Single(saved.Descendants().OfType<JArray>()));
            Assert.Equal(batch.Id, master.BatchId);
            Assert.Equal(ViewResultAlgType.TrailingWidth, master.ImgFileType);
            Assert.Equal(TrailingWidthHistory.Version, master.version);
            Assert.Equal(0, master.ResultCode);
            var measurement = TrailingWidthHistory.Read(details, master.Id);
            Assert.Equal(2, measurement.Blocks.Length);
            Assert.All(measurement.Blocks, b => Assert.Equal((1, 1, 1, 1), (b.LeftPx, b.RightPx, b.TopPx, b.BottomPx)));
            master.DatabaseEndpoint = endpoint;
            var history = new ViewResultAlg { AlgResultMasterModel = master, Id = master.Id, ResultType = master.ImgFileType, Version = master.version };
            var view = new ViewHandleTrailingWidth();
            Assert.True(view.CanHandle1(history));
            view.Load(new ViewResultContext(), history);
            Assert.Equal(2, history.ViewResults.Count);
            return (measurement, history);
        }
        finally
        {
            if (input == Input.CieFile) File.Delete(path + ".cvcie");
            File.Delete(path);
        }
    }
}
