using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.BuildPoi;
using ColorVision.ImageEditor;
using CVCommCore.CVAlgorithm;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class PoiLayoutCsvTests
{
    [Theory]
    [InlineData(96)]
    [InlineData(192)]
    public void EditorBoundsUseImagePixelsWhenSavingMeasuredRectangles(int dpi) => WpfTestHost.Invoke(() =>
    {
        var themes = Application.Current.Resources.MergedDictionaries;
        var theme = new ResourceDictionary { Source = new Uri("/ColorVision.Themes;component/Themes/Theme.xaml", UriKind.Relative) };
        var previousConfig = ConfigService.Instance;
        EditPoiParam? editor = null;
        try
        {
            themes.Add(theme);
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            editor = new EditPoiParam(new PoiParam { Id = -1, Width = 300, Height = 400 });
            var view = Assert.IsType<ImageView>(editor.FindName("ImageView"));
            view.SetImageSource(new WriteableBitmap(128, 110, dpi, dpi, PixelFormats.Gray8, null),
                enableEditorImageServices: false, configureDefaultLayerController: false);
            Assert.Equal((128, 110), (editor.PoiParam.Width, editor.PoiParam.Height));
        }
        finally
        {
            editor?.Close();
            themes.Remove(theme);
            TestEnvironment.SetConfig(previousConfig!);
        }
    });

    [Theory]
    [InlineData(POIPointTypes.Rect, 25, 19, 29, 52)]
    [InlineData(POIPointTypes.LTRect, 25, 19, 41.5, 61.5)]
    [InlineData(POIPointTypes.Circle, 16, 16, 33.5, 53.5)]
    public void FileOverlayUsesTheLayoutAnchorAndShape(POIPointTypes type, int width, int height, double left, double top)
    {
        WpfTestHost.Invoke(() =>
        {
            POIPointPosition[] points = [new(41.5, 61.5), new(81.5, 91.5)];
            var header = new POIHeaderInfo { PointType = type, Width = width, Height = height };
            var visual = ViewHandleBuildPoiFile.CreatePoiVisual(points, header, null);
            Assert.NotNull(visual);
            Assert.Same(points, visual.Attribute.Tag);
            var geometry = Assert.IsType<GeometryDrawing>(visual.VectorDrawing).Geometry;
            Assert.True(geometry.IsFrozen);
            var bounds = new Rect(left, top, width + 40, height + 30);
            Assert.Equal(bounds, visual.GetRect());
            Assert.Equal(bounds, geometry.Bounds);
            Assert.True(geometry.FillContains(new Point(left + width / 2d, top + height / 2d)));
            Assert.Equal(type != POIPointTypes.Circle, geometry.FillContains(new Point(left + 1, top + 1)));

            var image = new WriteableBitmap(128, 110, 192, 192, PixelFormats.Gray8, null);
            var onImage = ViewHandleBuildPoiFile.CreatePoiVisual(points, header, image);
            Assert.NotNull(onImage);
            Assert.Equal(new Rect(0, 0, 128, 110), onImage.GetRect());
            Assert.Equal(bounds, Assert.IsType<GeometryDrawing>(onImage.VectorDrawing).Geometry.Bounds);
        });
    }

    [Theory]
    [InlineData(GraphicTypes.Circle, POIPointTypes.Circle, 24, 24)]
    [InlineData(GraphicTypes.Rect, POIPointTypes.Rect, 17, 28)]
    public void QuadrilateralGridSnapshotsItsCentersAndFullWindowSize(GraphicTypes type, POIPointTypes saved, int width, int height)
    {
        var config = new PoiConfig
        {
            IsAreaMask = true, AreaPolygonRow = 1, AreaPolygonCol = 2,
            DefaultPointType = type, DefaultCircleRadius = 12, DefaultRectWidth = 17, DefaultRectHeight = 28,
        };
        var template = new PoiParam
        {
            PoiConfig = config,
            PoiPoints = EditPoiParam.CreateGridFilePoints(config, [new(20.5, 10), new(80.25, 60)]),
        };
        var data = ViewHandleBuildPoiFile.CreateFileLayout(template);
        template.PoiPoints.Clear();
        config.AreaPolygonCol = 5;
        Assert.Equal(saved, data.HeaderInfo.PointType);
        Assert.Equal(((float)width, (float)height), (data.HeaderInfo.Width, data.HeaderInfo.Height));
        Assert.Equal((1, 2), (data.HeaderInfo.Rows, data.HeaderInfo.Cols));
        Assert.Equal([(20.5f, 10f), (80.25f, 60f)], data.Positions.Select(p => (p.PixelX, p.PixelY)));
    }

    [Fact]
    public void SavingAGeneratedGridKeepsItsOriginalRowsUntilPointsAreRebuilt()
    {
        var config = new PoiConfig
        {
            IsAreaMask = true, AreaPolygonRow = 1, AreaPolygonCol = 2,
            DefaultPointType = GraphicTypes.Rect, DefaultRectWidth = 17, DefaultRectHeight = 11,
        };
        var template = new PoiParam
        {
            PoiConfig = config,
            PoiPoints = EditPoiParam.CreateGridFilePoints(config, [new(20, 30), new(80, 30)]),
        };
        var original = new ViewHandleBuildPoiFile.FileGrid(template.PoiPoints, 1, 2);
        config.AreaPolygonRow = 3;
        var saved = ViewHandleBuildPoiFile.CreateFileLayout(template, original);
        Assert.Equal((1, 2, 2), (saved.HeaderInfo.Rows, saved.HeaderInfo.Cols, saved.Positions.Count));

        // An independent or irregular point set must still use its own configuration.
        template.PoiPoints = new(template.PoiPoints);
        var replaced = ViewHandleBuildPoiFile.CreateFileLayout(template, original);
        Assert.Equal((3, 2, 2), (replaced.HeaderInfo.Rows, replaced.HeaderInfo.Cols, replaced.Positions.Count));

        // Saving a template rebuilds the same collection, possibly with the same count.
        var next = new ViewHandleBuildPoiFile.FileGrid(template.PoiPoints, 1, 2);
        config.AreaPolygonRow = 2;
        config.AreaPolygonCol = 1;
        template.PoiPoints.Clear();
        foreach (var point in EditPoiParam.CreateGridFilePoints(config, [new(20, 30), new(20, 80)]))
            template.PoiPoints.Add(point);
        var rebuilt = ViewHandleBuildPoiFile.CreateFileLayout(template, next);
        Assert.Equal((2, 1, 2), (rebuilt.HeaderInfo.Rows, rebuilt.HeaderInfo.Cols, rebuilt.Positions.Count));
    }

    [Theory]
    [InlineData(PoiShape.Rect, 25, 19, false)]
    [InlineData(PoiShape.Rect, 24.5, 18.5, true)]
    [InlineData(PoiShape.Circle, 16, 16, true)]
    [InlineData(PoiShape.LeftTopRect, 20, 15, false)]
    [InlineData(PoiShape.Point, 1, 1, false)]
    public void FileRoundTripRetainsShapeCoordinatesAndActiveGrid(PoiShape shape, double width, double height, bool mask)
    {
        using var files = new FusionFixture();
        string path = Path.Combine(files.Directory, "layout.csv");
        var source = new PoiParam();
        if (mask) source.PoiConfig.IsAreaMask = true;
        else source.PoiConfig.IsAreaRect = true;
        source.PoiConfig.AreaRectRow = 1;
        source.PoiConfig.AreaRectCol = 2;
        source.PoiConfig.AreaPolygonRow = 2;
        source.PoiConfig.AreaPolygonCol = 1;
        source.PoiPoints.Add(new PoiPoint { PointType = shape, PixX = 41.5, PixY = 61.5, PixWidth = width, PixHeight = height });
        source.PoiPoints.Add(new PoiPoint { PointType = shape, PixX = 120.25, PixY = 25.75, PixWidth = width, PixHeight = height });

        ViewHandleBuildPoiFile.CoverFile(source, path);
        string[] lines = File.ReadAllLines(path);
        Assert.Equal("PointType,Rows,Cols,Width,Height,Angle", lines[0]);
        Assert.Equal("PixelX,PixelY,PixelXAsInt,PixelYAsInt", lines[2]);
        Assert.Equal("41.5,61.5,42,62", lines[3]);

        var target = new PoiParam();
        if (mask) target.PoiConfig.IsAreaMask = true;
        else target.PoiConfig.IsAreaRect = true;
        target.PoiConfig.AreaRectRow = 7;
        target.PoiConfig.AreaPolygonRow = 8;
        ViewHandleBuildPoiFile.CovertPoiParam(target, path);
        Assert.Equal(source.PoiPoints.Select(Geometry), target.PoiPoints.Select(Geometry));
        if (mask)
        {
            Assert.Equal((2, 1), (target.PoiConfig.AreaPolygonRow, target.PoiConfig.AreaPolygonCol));
            Assert.Equal(7, target.PoiConfig.AreaRectRow);
        }
        else
        {
            Assert.Equal((1, 2), (target.PoiConfig.AreaRectRow, target.PoiConfig.AreaRectCol));
            Assert.Equal(8, target.PoiConfig.AreaPolygonRow);
        }

        static (PoiShape, double, double, double, double) Geometry(PoiPoint p) =>
            (p.PointType, p.PixX, p.PixY, p.PixWidth, p.PixHeight);
    }

    [Theory]
    [InlineData(PoiShape.Circle, 20, 10)]
    [InlineData(PoiShape.Rect, 21, 10)]
    [InlineData(PoiShape.Rect, double.NaN, 10)]
    [InlineData(PoiShape.Rect, 20, double.PositiveInfinity)]
    [InlineData(PoiShape.Rect, 20, 2147483647d)]
    public void InvalidLaterPointDoesNotOverwriteAnExistingFile(PoiShape shape, double size, double x)
    {
        using var files = new FusionFixture();
        string path = Path.Combine(files.Directory, "existing.csv");
        File.WriteAllText(path, "previous");
        var source = new PoiParam();
        source.PoiPoints.Add(new PoiPoint { PointType = PoiShape.Rect, PixX = 15, PixY = 15, PixWidth = 20, PixHeight = 20 });
        source.PoiPoints.Add(new PoiPoint { PointType = shape, PixX = x, PixY = 45, PixWidth = size, PixHeight = 20 });
        Assert.Throws<InvalidDataException>(() => ViewHandleBuildPoiFile.CoverFile(source, path));
        Assert.Equal("previous", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(files.Directory)));
    }

    [Fact]
    public void EmptyTemplateAndFailedReplacementLeaveTheDestinationIntact()
    {
        using var files = new FusionFixture();
        string path = Path.Combine(files.Directory, "old.csv");
        File.WriteAllText(path, "old content");
        var source = new PoiParam();
        Assert.Throws<InvalidDataException>(() => ViewHandleBuildPoiFile.CoverFile(source, path));
        source.PoiPoints.Add(new PoiPoint { PointType = PoiShape.Circle, PixX = 28, PixY = 28, PixWidth = 8, PixHeight = 8 });
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = Record.Exception(() => ViewHandleBuildPoiFile.CoverFile(source, path));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }
        Assert.Equal("old content", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(files.Directory)));
        ViewHandleBuildPoiFile.CoverFile(source, path);
        Assert.Equal(POIPointTypes.Circle, ViewHandleBuildPoiFile.ReadPOIPointFromCSV(path).HeaderInfo.PointType);
    }

    private const string Header = "PointType,Rows,Cols,Width,Height,Angle\n1,1,2,25,19,0\nPixelX,PixelY\n";

    [Theory]
    [InlineData("")]
    [InlineData(Header)]
    [InlineData(Header + "10,10\nNaN,20\n")]
    [InlineData(Header + "10,10\n20,2147483648\n")]
    public void InvalidImportPreservesExistingPointsAndGrid(string text)
    {
        using var files = new FusionFixture();
        string path = Path.Combine(files.Directory, "bad.csv");
        File.WriteAllText(path, text);
        var target = new PoiParam();
        var point = new PoiPoint { Name = "previous" };
        target.PoiPoints.Add(point);
        target.PoiConfig.AreaRectRow = 5;
        Assert.Throws<InvalidDataException>(() => ViewHandleBuildPoiFile.CovertPoiParam(target, path));
        Assert.Same(point, Assert.Single(target.PoiPoints));
        Assert.Equal(5, target.PoiConfig.AreaRectRow);
    }

    [Fact]
    public void LegacyNumericShapeAndTwoCoordinateColumnsRemainReadable()
    {
        using var files = new FusionFixture();
        string path = Path.Combine(files.Directory, "old.csv");
        File.WriteAllText(path, Header + "41.5,61.5\n85,123\n");
        var target = new PoiParam();
        ViewHandleBuildPoiFile.CovertPoiParam(target, path);
        Assert.Equal(2, target.PoiPoints.Count);
        var point = target.PoiPoints[0];
        Assert.Equal((PoiShape.Rect, 41.5, 61.5, 25d, 19d), (point.PointType, point.PixX, point.PixY, point.PixWidth, point.PixHeight));
    }
}
