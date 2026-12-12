using ColorVision.Database;
using ColorVision.Engine.Templates.POI;
using ColorVision.ImageEditor;
using Newtonsoft.Json;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class PoiPolygonPersistenceTests
{
    private static PoiTemplateStorage Offline(FusionFixture files) =>
        new(new LocalTemplateStore(Path.Combine(files.Directory, "poi.db")), () => false,
            () => throw new InvalidOperationException("The test must use the local template store."));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyLayoutsKeepExplicitCountsAndApplyTheDefaultOnlyToMissingCounts(bool defaultFirst)
    {
        object[] nodes = [new { X = 10, Y = 20, SplitNumber = 0 }, new { X = 40, Y = 50 }, new { X = 10, Y = 20, SplitNumber = 2 }];
        object config = defaultFirst
            ? new { AreaPolygonLenNum = 4, Polygons = nodes }
            : new { Polygons = nodes, AreaPolygonLenNum = 4 };
        string json = JsonConvert.SerializeObject(config);
        object[] layouts = [new { CfgJson = json }, new { PoiConfig = config }, new { CfgJson = json, PoiConfig = config }];
        foreach (var layout in layouts)
        {
            var restored = JsonConvert.DeserializeObject<PoiParam>(JsonConvert.SerializeObject(layout))!.PoiConfig;
            Assert.Equal(4, restored.AreaPolygonLenNum);
            Assert.Equal([0, 4, 2], restored.Polygons.Select(node => node.SplitNumber));

            // Editing the global count in the UI still applies it to every segment.
            restored.AreaPolygonLenNum = 3;
            Assert.All(restored.Polygons, node => Assert.Equal(3, node.SplitNumber));
        }
    }

    [Fact]
    public void MissingSegmentAndGlobalCountsKeepTheOriginalSingleSplitDefault()
    {
        var config = JsonConvert.DeserializeObject<PoiConfig>("""{"Polygons":[{"X":1,"Y":2}]}""")!;
        Assert.Equal(1, Assert.Single(config.Polygons).SplitNumber);
    }

    [Fact]
    public void PortableSnapshotAndRepeatedLocalSavesKeepTheClosedPathAndItsOrder()
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = new PoiParam { Id = -1, Name = "path", Width = 240, Height = 180 };
        template.PoiConfig.IsAreaPolygon = true;
        template.PoiConfig.Polygons =
        [
            new(50.5, 40) { SplitNumber = 1 },
            new(160, 140) { SplitNumber = 0 },
            new(50.5, 40) { SplitNumber = 2 },
        ];
        static void AssertPath(PoiParam value) => Assert.Equal([(50.5, 40d, 1), (160d, 140d, 0), (50.5, 40d, 2)],
            value.PoiConfig.Polygons.Select(p => (p.X, p.Y, p.SplitNumber)));

        template = TemplatePoi.CreatePortableSnapshot(template);
        AssertPath(template);
        for (int i = 0; i < 2; i++)
        {
            storage.Save(template);
            template = Assert.Single(storage.Load());
            AssertPath(template);
        }
    }

    [Theory]
    [InlineData(GraphicTypes.Quadrilateral, 17, 11)]
    [InlineData(GraphicTypes.Quadrilateral, 18, 12)]
    [InlineData(GraphicTypes.Circle, 17, 11)]
    [InlineData(GraphicTypes.Circle, 18, 12)]
    [InlineData(GraphicTypes.Polygon, 17, 11)]
    [InlineData(GraphicTypes.Polygon, 18, 12)]
    public async Task RectanglesAlignedToTheRightAndBottomSurviveEditorSave(GraphicTypes area, int width, int height)
    {
        using var files = new FusionFixture();
        var storage = Offline(files);
        var template = new PoiParam { Id = -1, Name = "edge", Width = 240, Height = 180 };
        var config = template.PoiConfig;
        config.PointType = area;
        config.DefaultPointType = GraphicTypes.Rect;
        config.DefaultRectWidth = width;
        config.DefaultRectHeight = height;
        config.PointPosition = DrawingGraphicPosition.Internal;
        double dx = width / 2d, dy = height / 2d;
        Point[] expected;
        if (area == GraphicTypes.Quadrilateral)
        {
            config.Polygon1 = new Point(40, 40);
            config.Polygon2 = new Point(240, 40);
            config.Polygon3 = new Point(240, 180);
            config.Polygon4 = new Point(40, 180);
            config.AreaPolygonRow = 2;
            config.AreaPolygonCol = 3;
            expected = [new(40 + dx, 40 + dy), new(140, 40 + dy), new(240 - dx, 40 + dy),
                new(40 + dx, 180 - dy), new(140, 180 - dy), new(240 - dx, 180 - dy)];
        }
        else if (area == GraphicTypes.Circle)
        {
            config.Center = new Point(160, 100);
            config.AreaCircleRadius = 80;
            config.AreaCircleNum = 4;
            config.AreaCircleAngle = 0;
            expected = [new(240 - dx, 100), new(160, 180 - dy), new(80 + dx, 100), new(160, 20 + dy)];
        }
        else
        {
            config.AreaPolygonUsNode = true;
            config.Polygons = [new(240 - dx, 40) { SplitNumber = 1 }, new(240 - dx, 180 - dy) { SplitNumber = 0 }];
            expected = [new(240 - dx, (220 - dy) / 2), new(240 - dx, 40), new(240 - dx, 180 - dy)];
        }
        storage.Save(template);
        var selected = Assert.Single(storage.Load());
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
                editor = new EditPoiParam(selected);
                return editor.PoiLoadTask;
            });
            await WpfTestHost.Invoke(() =>
            {
                editor!.button2.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(expected.Length, editor.DrawingVisualLists.Count);
                return editor.SaveTemplateAsync();
            });
            var saved = Assert.Single(storage.Load()).PoiPoints;
            Assert.Equal(expected.Length, saved.Count);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].X, saved[i].PixX, 8);
                Assert.Equal(expected[i].Y, saved[i].PixY, 8);
                Assert.Equal((PoiShape.Rect, (double)width, (double)height), (saved[i].PointType, saved[i].PixWidth, saved[i].PixHeight));
            }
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
}
