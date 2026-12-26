using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.BuildPoi;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Rasterized;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class PoiEditorRoundTripTests
{
    private static PoiTemplateStorage Offline(FusionFixture files) =>
        new(new LocalTemplateStore(Path.Combine(files.Directory, "editor.db")), () => false,
            () => throw new InvalidOperationException("Unexpected access to the server."));

    private static PoiParam NewTemplate(params PoiPoint[] points) =>
        new() { Id = -1, Name = "region", Width = 240, Height = 180, PoiPoints = [.. points] };

    private static PoiPoint Point(string name, PoiShape shape, double x = 23, double y = 30, double w = 1, double h = 1) =>
        new() { Name = name, PointType = shape, PixX = x, PixY = y, PixWidth = w, PixHeight = h };

    private static void PressDelete(ListView list, int index)
    {
        list.SelectedIndex = index;
        Assert.Equal(index, list.SelectedIndex);
        using var source = new HwndSource(new HwndSourceParameters("POI list", 32, 32) { WindowStyle = 0 });
        list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Delete) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    private static Task EditAsync(PoiParam template, params Action<EditPoiParam>[] changes) =>
        WithEditorAsync(template, async editor =>
        {
            foreach (var change in changes)
            {
                change(editor);
                await editor.SaveTemplateAsync();
            }
        });

    private static async Task WithEditorAsync(PoiParam template, Func<EditPoiParam, Task> edit)
    {
        var previousConfig = ConfigService.Instance;
        ResourceDictionary? theme = null;
        EditPoiParam? editor = null;
        try
        {
            await WpfTestHost.Invoke(() =>
            {
                theme = new ResourceDictionary { Source = new Uri("/ColorVision.Themes;component/Themes/Theme.xaml", UriKind.Relative) };
                Application.Current.Resources.MergedDictionaries.Add(theme);
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                editor = new EditPoiParam(template);
                return editor.PoiLoadTask;
            });
            // Point loading can finish before WPF has bound the polygon list on a cold start.
            await editor!.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            await WpfTestHost.Invoke(() => edit(editor));
        }
        finally
        {
            WpfTestHost.Invoke(() =>
            {
                editor?.Close();
                if (theme != null) Application.Current.Resources.MergedDictionaries.Remove(theme);
                TestEnvironment.SetConfig(previousConfig!);
            });
        }
    }

    [Theory]
    [InlineData(GraphicTypes.Circle, PoiShape.Circle)]
    [InlineData(GraphicTypes.Rect, PoiShape.Rect)]
    public async Task LargeGeneratedGridRemainsOneUndoableItemAndRoundTripsAsIndividualPoints(GraphicTypes type, PoiShape shape)
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = NewTemplate(Point("corner", PoiShape.Point));
        storage.Save(template);
        await WithEditorAsync(Assert.Single(storage.Load()), async editor =>
        {
            var config = editor.PoiConfig;
            config.PointType = GraphicTypes.Quadrilateral;
            config.DefaultPointType = type;
            config.DefaultCircleRadius = 1;
            config.DefaultRectWidth = 3;
            config.DefaultRectHeight = 5;
            config.Polygon1 = new(10, 10);
            config.Polygon2 = new(220, 10);
            config.Polygon3 = new(220, 170);
            config.Polygon4 = new(10, 170);
            config.AreaPolygonRow = config.AreaPolygonCol = 100;
            editor.button2.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (editor.DrawingVisualLists.Count == 0) await Task.Delay(5, timeout.Token);
            var layer = Assert.IsAssignableFrom<RasterizedPoiLayer>(Assert.Single(editor.DrawingVisualLists));
            Assert.Equal(10000, layer.Points.Length);
            Assert.NotNull(layer.Drawing);
            ApplicationCommands.Undo.Execute(null, editor.ImageShow);
            Assert.Empty(editor.DrawingVisualLists);
            ApplicationCommands.Redo.Execute(null, editor.ImageShow);
            Assert.Same(layer, Assert.Single(editor.DrawingVisualLists));
            config.AreaPolygonRow = config.AreaPolygonCol = 1;
            editor.button2.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, editor.DrawingVisualLists.Count);
            Assert.Equal(10001, editor.DrawingVisualLists[1].BaseAttribute.Id);
            Assert.Equal(0, await editor.SaveTemplateAsync());
        });
        var saved = Assert.Single(storage.Load());
        var rows = storage.ReadPoints(saved.Id);
        Assert.Equal(10002, rows.Count);
        Assert.Equal("corner", rows[0].Name);
        Assert.Equal("P_10001", rows[^1].Name);
        Assert.Equal(shape, rows[1].PointType);
        Assert.Equal(shape == PoiShape.Rect ? 11.5 : 11, rows[1].PixX);
        Assert.Equal(shape == PoiShape.Rect ? 167.5 : 169, rows[10000].PixY);
        await EditAsync(saved, editor =>
        {
            Assert.IsAssignableFrom<RasterizedPoiLayer>(Assert.Single(editor.DrawingVisualLists));
            PressDelete(editor.ListView1, 0);
        });
        Assert.Equal("corner", Assert.Single(storage.ReadPoints(saved.Id)).Name);
    }

    [Theory]
    [InlineData(PoiShape.Rect, 1, false)]
    [InlineData(PoiShape.LeftTopRect, 1, false)]
    [InlineData(PoiShape.Quadrilateral, 4, false)]
    [InlineData(PoiShape.Point, 4, false)]
    [InlineData(PoiShape.Point, 4, true)]
    public async Task ResavingALuminousAreaKeepsTheSearchRegion(PoiShape shape, int count, bool enableCorners)
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = NewTemplate(Enumerable.Range(1, count).Select(i => Point($"PointInt{i}", shape)).ToArray());
        template.PoiConfig.IsPointInt = enableCorners;
        storage.Save(template);
        LocalLuminousAreaCorner[] corners =
        [
            new() { X = 22, Y = 30 }, new() { X = 81, Y = 30 },
            new() { X = 81, Y = 79 }, new() { X = 22, Y = 79 },
        ];
        new LocalFindLuminousAreaNodeServices(storage).UpdatePoiTemplate(template.Name, corners);
        var reader = new LocalFindCrossNodeServices(storage);
        var expected = new Int32Rect(22, 30, 60, 50);
        Assert.Equal(expected, reader.LoadSearchRegionTemplate(template.Name));
        var selected = Assert.Single(storage.Load());
        await EditAsync(selected, _ => { }, _ => { });
        Assert.Equal(count, selected.PoiPoints.Count);
        Assert.All(selected.PoiPoints, point => Assert.Equal(shape, point.PointType));
        Assert.Equal(expected, reader.LoadSearchRegionTemplate(template.Name));
    }

    [Fact]
    public async Task EditingAnOffsetRectangleKeepsItsAnchorAndInterleavedDetails()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = NewTemplate(
            Point("A", PoiShape.LeftTopRect, 10.5, 21.25, 40, 25),
            Point("B", PoiShape.LegacySolidPoint, 0, 0),
            Point("C", PoiShape.Rect, 120, 90, 20, 12),
            Point("D", PoiShape.Point, 110.25, 0),
            Point("E", PoiShape.Polygon));
        storage.Save(template);
        await EditAsync(Assert.Single(storage.Load()), editor =>
        {
            var rect = Assert.IsType<DVRectangleText>(editor.DrawingVisualLists.First());
            Assert.Equal(new Rect(10.5, 21.25, 40, 25), rect.Attribute.Rect);
            rect.Attribute.Rect = new Rect(12.25, 18.5, 41, 27);
        }, _ => { });
        var saved = Assert.Single(storage.Load()).PoiPoints;
        Assert.Equal(template.PoiPoints.Select(p => (p.Name, p.PointType)), saved.Select(p => (p.Name, p.PointType)));
        Assert.Equal((12.25, 18.5, 41d, 27d), (saved[0].PixX, saved[0].PixY, saved[0].PixWidth, saved[0].PixHeight));
        Assert.Equal(110.25, saved[3].PixX);
    }

    [Theory]
    [InlineData(PoiShape.Point)]
    [InlineData(PoiShape.LegacySolidPoint)]
    public async Task UneditedFractionalCornerCoordinatesSurviveEditingAnotherAxis(PoiShape shape)
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = NewTemplate(Enumerable.Range(1, 4).Select(i => Point($"PointInt{i}", shape, 10.25 + i, 20.75 + i)).ToArray());
        template.PoiConfig.IsPointInt = true;
        storage.Save(template);
        await EditAsync(Assert.Single(storage.Load()), editor =>
        {
            Assert.Equal(11, editor.PoiConfig.PointInt1.X);
            editor.PoiConfig.PointInt1.Y = 57;
        }, _ => { });
        var saved = Assert.Single(storage.Load()).PoiPoints;
        Assert.Equal(4, saved.Count);
        Assert.All(saved, p => Assert.Equal(shape, p.PointType));
        Assert.Equal((11.25, 57d, 24.75), (saved[0].PixX, saved[0].PixY, saved[3].PixY));
    }

    [Fact]
    public async Task ExplicitRemovalAndDisablingActiveCornersStillRemoveTheSelectedDetails()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = NewTemplate(Point("A", PoiShape.Rect, 33, 39, 20, 20),
            Point("B", PoiShape.Circle, 30, 40, 16, 16), Point("ordinary", PoiShape.Point, 0, 0));
        template.PoiConfig.IsPointInt = true;
        storage.Save(template);
        await EditAsync(Assert.Single(storage.Load()), _ => { }, editor =>
        {
            Assert.Equal(7, editor.PoiParam.PoiPoints.Count);
            editor.PoiConfig.IsPointInt = false;
            editor.DrawingVisualLists.RemoveAt(0);
        });
        Assert.Equal(["B", "ordinary"], Assert.Single(storage.Load()).PoiPoints.Select(p => p.Name));
    }

    [Fact]
    public async Task ADeletionBeforeAnUndrawnPointDoesNotMoveItBehindTheNextRectangle()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        storage.Save(NewTemplate(Point("A", PoiShape.Rect), Point("P", PoiShape.Point),
            Point("B", PoiShape.Rect), Point("C", PoiShape.LeftTopRect)));
        await EditAsync(Assert.Single(storage.Load()),
            editor => editor.DrawingVisualLists.RemoveAt(0),
            editor => editor.DrawingVisualLists.Move(0, 1));
        Assert.Equal(["P", "C", "B"], Assert.Single(storage.Load()).PoiPoints.Select(p => p.Name));
    }

    [Theory]
    [InlineData(PoiShape.LeftTopRect, 10.875, 21.875, 21.5, 19.5)]
    [InlineData(PoiShape.Rect, 40, 20, 81, 41)]
    public async Task UndoAfterSavingADeletionRestoresTheOriginalRectangle(PoiShape shape, double x, double y, double width, double height)
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        storage.Save(NewTemplate(Point("A", shape, x, y, width, height)));
        await EditAsync(Assert.Single(storage.Load()), editor =>
        {
            PressDelete(editor.ListView1, 0);
            Assert.Empty(editor.DrawingVisualLists);
        }, editor =>
        {
            Assert.Empty(editor.PoiParam.PoiPoints);
            ApplicationCommands.Undo.Execute(null, editor.ImageShow);
            Assert.Single(editor.DrawingVisualLists);
        });
        var saved = Assert.Single(Assert.Single(storage.Load()).PoiPoints);
        Assert.Equal((shape, x, y, width, height), (saved.PointType, saved.PixX, saved.PixY, saved.PixWidth, saved.PixHeight));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task DeleteInThePolygonVertexListDoesNotDeleteMeasurements(int index)
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = NewTemplate(Point("A", PoiShape.Rect, 60, 80, 20, 20));
        template.PoiConfig.IsAreaPolygon = true;
        template.PoiConfig.Polygons = [new(30, 40), new(210, 40), new(210, 160)];
        storage.Save(template);
        await EditAsync(Assert.Single(storage.Load()), editor => PressDelete(editor.ListViewPolygon, index));
        Assert.Equal("A", Assert.Single(Assert.Single(storage.Load()).PoiPoints).Name);
    }

    [Fact]
    public async Task SaveRemovesInvalidMeasurementsFromCanvasAndStorageButPreservesPointRowsAndEdgeBoxes()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        storage.Save(NewTemplate(
            Point("valid", PoiShape.Circle, 30, 40, 10, 10),
            Point("empty width", PoiShape.Rect, w: 0),
            Point("empty height", PoiShape.LeftTopRect, h: 0),
            Point("zero diameter", PoiShape.Circle, w: 0, h: 0),
            Point("single", PoiShape.Point, w: 0, h: 0),
            Point("corner", PoiShape.Quadrilateral, w: 0, h: 0),
            Point("outside", PoiShape.Rect, 2, 80, 10, 10),
            Point("outside circle", PoiShape.Circle, 238, 90, 10, 10),
            Point("outside left top", PoiShape.LeftTopRect, 236, 130, 10, 10),
            Point("legacy", PoiShape.Rect, 4, 160, 9, 9),
            Point("touch", PoiShape.Rect, 235, 175, 10, 10)));

        await EditAsync(Assert.Single(storage.Load()), editor => Assert.Equal(9, editor.DrawingVisualLists.Count),
            editor => Assert.Equal(3, editor.DrawingVisualLists.Count));

        var saved = Assert.Single(storage.Load()).PoiPoints;
        Assert.Equal(["valid", "single", "corner", "legacy", "touch"], saved.Select(point => point.Name));
    }

    [Fact]
    public async Task FailedSaveKeepsInvalidRegionsAvailableForCorrection()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        storage.Save(NewTemplate(Point("box", PoiShape.Rect, 45, 30, 20, 10)));
        var selected = Assert.Single(storage.Load());
        bool stillOnCanvas = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => EditAsync(selected, editor =>
        {
            var box = Assert.IsType<DVRectangleText>(Assert.Single(editor.DrawingVisualLists));
            box.Attribute.Rect = new Rect(20, 10, 0, 8);
            editor.Closing += (_, _) => stillOnCanvas = editor.DrawingVisualLists.Contains(box) && editor.ImageShow.ContainsVisual(box);
            selected.Id = -10000;
        }));
        Assert.True(stillOnCanvas);
        Assert.Equal(20, Assert.Single(Assert.Single(storage.Load()).PoiPoints).PixWidth);
    }

    [Fact]
    public async Task FailedStorageWriteLeavesTheLivePointCollectionIntact()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        storage.Save(NewTemplate(Point("saved", PoiShape.Rect, 45, 30, 20, 10)));
        var selected = Assert.Single(storage.Load());
        var points = selected.PoiPoints;
        await Assert.ThrowsAsync<InvalidDataException>(() => EditAsync(selected, editor =>
        {
            editor.DrawingVisualLists.Clear();
            selected.Id = -10000; // Missing row in the isolated database.
        }));
        Assert.Same(points, selected.PoiPoints);
        Assert.Equal("saved", Assert.Single(points).Name);
        Assert.Equal("saved", Assert.Single(Assert.Single(storage.Load()).PoiPoints).Name);
    }

    [Fact]
    public async Task FilePreviewCannotOverwriteStoredTemplateDetails()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = NewTemplate(Point("stored", PoiShape.Rect, 45, 30, 20, 10));
        template.PoiConfig.IsPoiCIEFile = true;
        storage.Save(template);
        await EditAsync(Assert.Single(storage.Load()), editor =>
        {
            Assert.Empty(editor.DrawingVisualLists);
            editor.PoiParam.PoiPoints = [Point("preview", PoiShape.Rect, 110, 55, 20, 10)];
        }, _ => { });
        Assert.Equal("stored", Assert.Single(Assert.Single(storage.Load()).PoiPoints).Name);
    }

    [Fact]
    public async Task RedrawingInTemplateModeReplacesTheGeneratedPreviewEvenWhenTheCountMatches()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = NewTemplate();
        template.PoiConfig.IsPoiCIEFile = true;
        template.PoiConfig.IsAreaMask = true;
        template.PoiConfig.AreaPolygonRow = 1;
        template.PoiConfig.AreaPolygonCol = 2;
        template.PoiConfig.PoiCIEFileName = Path.Combine(files.Directory, "grid.csv");
        File.WriteAllText(template.PoiConfig.PoiCIEFileName, "pending");
        storage.Save(template);
        var selected = Assert.Single(storage.Load());
        ObservableCollection<PoiPoint> preview =
            [Point("A", PoiShape.Rect, 20, 30, 20, 10), Point("B", PoiShape.Rect, 90, 30, 20, 10)];
        await EditAsync(selected, editor =>
        {
            editor.SetGeneratedFileGrid(preview, 1, 2);
            editor.PoiConfig.AreaPolygonRow = 2;
            editor.PoiConfig.AreaPolygonCol = 1;
        }, editor =>
        {
            Assert.Same(preview, selected.PoiPoints);
            Assert.Equal(90, preview[1].PixX);
            editor.SaveAsFile();
            var original = ViewHandleBuildPoiFile.ReadPOIPointFromCSV(editor.PoiConfig.PoiCIEFileName)!;
            Assert.Equal((1, 2), (original.HeaderInfo.Rows, original.HeaderInfo.Cols));
            editor.PoiConfig.IsPoiCIEFile = false;
            foreach (int y in new[] { 30, 90 })
            {
                var rectangle = new DVRectangleText();
                rectangle.Attribute.Rect = new Rect(10, y - 5, 20, 10);
                rectangle.Attribute.Text = $"P{y}";
                editor.DrawingVisualLists.Add(rectangle);
            }
        }, editor =>
        {
            Assert.Same(preview, selected.PoiPoints);
            editor.PoiConfig.IsPoiCIEFile = true;
            editor.SaveAsFile();
            var updated = ViewHandleBuildPoiFile.ReadPOIPointFromCSV(editor.PoiConfig.PoiCIEFileName)!;
            Assert.Equal((2, 1), (updated.HeaderInfo.Rows, updated.HeaderInfo.Cols));
            Assert.Equal([(20f, 30f), (20f, 90f)], updated.Positions.Select(p => (p.PixelX, p.PixelY)));
        });
        Assert.Equal([30d, 90d], Assert.Single(storage.Load()).PoiPoints.Select(p => p.PixY));
    }

    [Fact]
    public async Task TruncatedIntegerCentersAtTheOriginAreNotMistakenForDeletedRectangles()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        PoiPoint point = new(new PoiDetailModel(1, Point("odd", PoiShape.Rect, 40.5, 20.5, 81, 41)));
        Assert.Equal((40d, 20d), (point.PixX, point.PixY));
        storage.Save(NewTemplate(point, Point("outside", PoiShape.Rect, 0, 0, 10, 10)));
        await EditAsync(Assert.Single(storage.Load()), _ => { });
        var saved = Assert.Single(Assert.Single(storage.Load()).PoiPoints);
        Assert.Equal(("odd", 40d, 20d, 81d, 41d), (saved.Name, saved.PixX, saved.PixY, saved.PixWidth, saved.PixHeight));
    }
}
