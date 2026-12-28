using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI.Authorizations;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.ScreenDefects;
using ProjectARVRPro.Process.W51;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProjectARVRPro.Tests;

public sealed class ArvrDrawingOverlayCompatibilityTests
{
    private static readonly Lazy<Dispatcher> WpfDispatcher = new(CreateWpfDispatcher);

    [Fact]
    public void W51FovOverlayUsesSavedCornersAndCanBeDisabled()
    {
        RunOnStaThread(() =>
        {
            using ImageView imageView = new();
            IProcessExecutionContext context = new()
            {
                ImageView = imageView,
                Result = new ProjectARVRReuslt
                {
                    ViewResultJson = JsonConvert.SerializeObject(new W51ViewTestResult
                    {
                        AlgResultLightAreaModels =
                        [
                            new() { PosX = 210, PosY = 120 },
                            new() { PosX = 10, PosY = 20 },
                            new() { PosX = 10, PosY = 120 },
                            new() { PosX = 210, PosY = 20 }
                        ],
                        HorizontalFieldOfViewAngle = new ObjectiveTestItem { Value = 24.2096 },
                        VerticalFieldOfViewAngle = new ObjectiveTestItem { Value = 9.8688 },
                        DiagonalFieldOfViewAngle = new ObjectiveTestItem { Value = 26.0354 }
                    })
                }
            };
            White51Process process = new();

            Assert.True(process.Config.DrawFovOverlay);
            process.Render(context);

            Assert.Single(imageView.ImageShow.Visuals.OfType<DVPolygon>());
            Assert.Equal(4, imageView.ImageShow.Visuals.OfType<DVLine>().Count());
            Assert.Equal(7, imageView.ImageShow.Visuals.OfType<DVCircleText>().Count());

            process.Config.DrawFovOverlay = false;
            process.Render(context);

            Assert.Single(imageView.ImageShow.Visuals.OfType<DVPolygon>());
            Assert.Empty(imageView.ImageShow.Visuals.OfType<DVLine>());
            Assert.Empty(imageView.ImageShow.Visuals.OfType<DVCircleText>());
        });
    }

    [Fact]
    public void InvalidBusinessCoordinatesAreSkippedInsteadOfCreatingDefaultOverlays()
    {
        Assert.True(ProjectARVRPro.Process.ProcessExtensions.TryCreateOverlayPoint(12, 34, out Point point));
        Assert.Equal(new Point(12, 34), point);
        Assert.False(ProjectARVRPro.Process.ProcessExtensions.TryCreateOverlayPoint(double.NaN, 34, out point));
        Assert.Equal(default, point);

        Assert.True(ProjectARVRPro.Process.ProcessExtensions.TryCreateOverlayRect(10, 20, 30, 40, out Rect rect));
        Assert.Equal(new Rect(10, 20, 30, 40), rect);
        Assert.False(ProjectARVRPro.Process.ProcessExtensions.TryCreateOverlayRect(10, 20, -30, 40, out rect));
        Assert.Equal(Rect.Empty, rect);
        Assert.False(ProjectARVRPro.Process.ProcessExtensions.TryCreateOverlayRect(10, 20, 0, 40, out rect));
        Assert.False(ProjectARVRPro.Process.ProcessExtensions.TryCreateOverlayRect(double.NaN, 20, 30, 40, out rect));
        Assert.False(ProjectARVRPro.Process.ProcessExtensions.TryCreateOverlayRect(double.MaxValue, 20, double.MaxValue, 40, out rect));
    }

    [Fact]
    public void ProductionRenderPathsUseImageViewCommandPipelineAndSkipInvalidRectangles()
    {
        RunOnStaThread(() =>
        {
            using ImageView imageView = new();
            imageView.Config.IsLayoutUpdated = false;
            imageView.Config.DrawingTextFontSize = 10;
            imageView.Config.IsShowText = true;
            imageView.Config.IsShowMsg = true;

            IProcessExecutionContext context = new()
            {
                ImageView = imageView,
                Result = new ProjectARVRReuslt(),
            };

            context.Result.ViewResultJson = JsonConvert.SerializeObject(new DistortionViewTestResult
            {
                Points = [new DistortionPointResult { Point = 1, X = 640, Y = 360 }],
            });
            new DistortionProcess().Render(context);

            context.Result.ViewResultJson = JsonConvert.SerializeObject(new MTFViewTestResult
            {
                MTFDetailViewReslut = new MTFDetailViewReslut
                {
                    MTFResult = new MTFResult
                    {
                        result =
                        [
                            new MTFItem { name = "valid", x = 125, y = 80, w = 48, h = 32, mtfValue = 0.7364 },
                            new MTFItem { name = "invalid", x = 20, y = 30, w = 0, h = 10, mtfValue = 0.5 },
                        ],
                        resultChild = [],
                    },
                },
            });
            new MTFProcess().Render(context);

            context.Result.ViewResultJson = JsonConvert.SerializeObject(new ScreenDefectsData
            {
                DefectCount = 2,
                Defects =
                [
                    new ScreenDefectData
                    {
                        Id = 17,
                        Type = "line",
                        X = 15,
                        Y = 25,
                        Width = 36,
                        Height = 18,
                        Area = 12.34567,
                        Contrast = 0.12567,
                        MeanValue = 128.25,
                        LocalMean = 126.75,
                    },
                    new ScreenDefectData { Id = 18, Type = "point", X = 20, Y = 30, Width = 10, Height = 0 },
                ],
            });
            new DetectScreenDefectsProcess().Render(context);

            DVCircleText circle = Assert.Single(imageView.ImageShow.Visuals.OfType<DVCircleText>());
            Assert.Equal(new Point(640, 360), circle.Center);
            Assert.Equal(200, circle.Radius);
            Assert.Equal($"{Environment.NewLine} X:640{Environment.NewLine}Y:360", circle.Attribute.Text);
            Assert.NotNull(circle.Drawing);

            List<DVRectangleText> rectangles = imageView.ImageShow.Visuals.OfType<DVRectangleText>().ToList();
            Assert.Equal(2, rectangles.Count);

            DVRectangleText mtf = Assert.Single(rectangles, rectangle => rectangle.ID == 1);
            Assert.Equal(new Rect(125, 80, 48, 32), mtf.Attribute.Rect);
            Assert.Equal(0.7364.ToString("F3", CultureInfo.CurrentCulture), mtf.Attribute.Msg);
            Assert.Equal(string.Empty, mtf.Attribute.Text);
            Assert.NotNull(mtf.Drawing);

            DVRectangleText defect = Assert.Single(rectangles, rectangle => rectangle.ID == 17);
            Assert.Equal(new Rect(15, 25, 36, 18), defect.Attribute.Rect);
            Assert.Equal("17", defect.Attribute.Text);
            Assert.StartsWith("type:line", defect.Attribute.Msg, StringComparison.Ordinal);
            Assert.NotNull(defect.Drawing);
        });
    }

    [Fact]
    public void DistortionCircleKeepsBusinessGeometryAndCoordinateText()
    {
        RunOnStaThread(() =>
        {
            Point center = new(640, 360);
            string text = $"{Environment.NewLine} X:{center.X:F0}{Environment.NewLine}Y:{center.Y:F0}";
            CircleTextProperties properties = new()
            {
                Center = center,
                Radius = 200,
                Brush = Brushes.Transparent,
                Pen = new Pen(Brushes.Red, 1),
                Text = text,
            };
            DVCircleText circle = new(properties);

            Assert.Equal(center, circle.Attribute.Center);
            Assert.Equal(200, circle.Attribute.Radius);
            Assert.Equal(200, circle.Attribute.RadiusY);
            Assert.Equal(text, circle.Attribute.Text);
            Assert.Null(circle.Attribute.Msg);
            Assert.Equal(new Rect(440, 160, 400, 400), circle.GetRect());

            using DrawCanvas canvas = CreateArvrOverlayCanvas();
            canvas.AddVisual(circle);

            List<Drawing> drawings = GetDrawings(circle);
            GeometryDrawing shape = Assert.Single(drawings.OfType<GeometryDrawing>());
            EllipseGeometry geometry = Assert.IsType<EllipseGeometry>(shape.Geometry);
            Assert.Equal(center, geometry.Center);
            Assert.Equal(200, geometry.RadiusX);
            Assert.Equal(200, geometry.RadiusY);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DistortionGridIsAppendedAfterSavedPointMarkersAndCanBeDisabled(bool dynamic)
    {
        RunOnStaThread(() =>
        {
            List<Point> points =
            [
                new(100, 100), new(600, 90), new(1100, 100),
                new(90, 600), new(600, 600), new(1110, 600),
                new(100, 1100), new(600, 1110), new(1100, 1100)
            ];
            // Historical snapshots serialized WPF points directly, before structured X/Y/D.
            var saved = new { Points = points };
            using ImageView imageView = new();
            imageView.Config.IsLayoutUpdated = false;
            var context = new IProcessExecutionContext
            {
                ImageView = imageView,
                Result = new ProjectARVRReuslt
                {
                    ViewResultJson = JsonConvert.SerializeObject(dynamic
                        ? (object)new { DistortionViewTestResult = saved }
                        : saved)
                }
            };

            if (dynamic) new DistortionDynamicProcess().Render(context);
            else new DistortionProcess().Render(context);

            var visuals = imageView.ImageShow.Visuals.OfType<DrawingVisualBase>().ToList();
            Assert.Equal(points, visuals.Take(9).Cast<DVCircleText>().Select(circle => circle.Center));
            Assert.All(visuals.Take(9).Cast<DVCircleText>(), circle => Assert.Equal(200, circle.Radius));
            Assert.All(visuals.Skip(9), visual => Assert.IsType<DVLine>(visual));
            var lines = visuals.OfType<DVLine>().ToList();
            Assert.Equal(new[] { points[0], points[2] }, lines[^4].Points);

            if (dynamic)
            {
                var process = new DistortionDynamicProcess();
                process.Config.DrawGridOverlay = false;
                process.Render(context);
            }
            else
            {
                var process = new DistortionProcess();
                process.Config.DrawGridOverlay = false;
                process.Render(context);
            }

            Assert.Empty(imageView.ImageShow.Visuals.OfType<DVLine>());
            Assert.Equal(points, imageView.ImageShow.Visuals.OfType<DVCircleText>().Select(circle => circle.Center));
            context.Result.ViewResultJson = "{}";
            new DistortionProcess().Render(context);
            Assert.Empty(imageView.ImageShow.Visuals.OfType<DVCircleText>());
        });
    }

    [Theory]
    [InlineData(5, 7)]
    [InlineData(15, 15)]
    public void LocalDistortionRendersEveryMeasuredRowAndColumnAndClearsWhenTvIsMissing(int rows, int columns)
    {
        RunOnStaThread(() =>
        {
            var points = Enumerable.Range(0, rows * columns).Select(i => new Point(100 + i % columns * 80, 50 + i / columns * 75)).ToList();
            using ImageView imageView = new();
            imageView.Config.IsLayoutUpdated = false;
            var context = new IProcessExecutionContext
            {
                ImageView = imageView,
                Result = new ProjectARVRReuslt { ViewResultJson = JsonConvert.SerializeObject(new DistortionViewTestResult
                    {
                        Points = points.Select((p, i) => new DistortionPointResult { Point = i + 1, X = p.X, Y = p.Y }).ToList(),
                        GridRows = rows, GridColumns = columns
                    }) }
            };
            var process = new DistortionProcess();
            process.Render(context);
            Assert.Equal(points, imageView.ImageShow.Visuals.OfType<DVCircleText>().Select(circle => circle.Center));
            var lines = imageView.ImageShow.Visuals.OfType<DVLine>().ToArray();
            Assert.Equal(rows + columns + 4, lines.Length);
            for (int r = 0; r < rows; r++)
                Assert.Equal(points.Skip(r * columns).Take(columns), lines[r].Points);
            for (int c = 0; c < columns; c++)
                Assert.Equal(points.Where((_, i) => i % columns == c), lines[rows + c].Points);

            context.Result.ViewResultJson = "{}";
            process.Render(context);
            Assert.Empty(imageView.ImageShow.Visuals.OfType<DVLine>());
            Assert.Empty(imageView.ImageShow.Visuals.OfType<DVCircleText>());
        });
    }

    [Fact]
    public void MtfRectangleKeepsRegionIdAndMessageOnlyRendering()
    {
        RunOnStaThread(() =>
        {
            Rect region = new(125, 80, 48, 32);
            string message = 0.7364.ToString("F3", CultureInfo.CurrentCulture);
            DVRectangleText rectangle = new(new RectangleTextProperties
            {
                Rect = region,
                Brush = Brushes.Transparent,
                Pen = new Pen(Brushes.Red, 1),
                Id = 3,
                Msg = message,
            });

            Assert.Equal(region, rectangle.Attribute.Rect);
            Assert.Equal(region, rectangle.GetRect());
            Assert.Equal(3, rectangle.Attribute.Id);
            Assert.Equal(string.Empty, rectangle.Attribute.Text);
            Assert.Equal(message, rectangle.Attribute.Msg);

            using DrawCanvas canvas = CreateArvrOverlayCanvas();
            canvas.AddVisual(rectangle);

            List<Drawing> drawings = GetDrawings(rectangle);
            GeometryDrawing shape = Assert.Single(drawings.OfType<GeometryDrawing>());
            RectangleGeometry geometry = Assert.IsType<RectangleGeometry>(shape.Geometry);
            Assert.Equal(region, geometry.Rect);
        });
    }

    [Fact]
    public void ScreenDefectRectangleKeepsIdTextAndMultilineDiagnosticMessage()
    {
        RunOnStaThread(() =>
        {
            Rect region = new(15, 25, 36, 18);
            const int defectId = 17;
            string message =
                $"type:line{Environment.NewLine}" +
                $"area:{12.34567.ToString("F4", CultureInfo.InvariantCulture)}{Environment.NewLine}" +
                $"contrast:{0.12567.ToString("F4", CultureInfo.InvariantCulture)}{Environment.NewLine}" +
                $"mean:{128.25.ToString("F4", CultureInfo.InvariantCulture)}{Environment.NewLine}" +
                $"local:{126.75.ToString("F4", CultureInfo.InvariantCulture)}";
            DVRectangleText rectangle = new(new RectangleTextProperties
            {
                Rect = region,
                Brush = Brushes.Transparent,
                Pen = new Pen(Brushes.OrangeRed, 1),
                Id = defectId,
                Text = defectId.ToString(CultureInfo.InvariantCulture),
                Msg = message,
            });

            Assert.Equal(region, rectangle.Attribute.Rect);
            Assert.Equal(region, rectangle.GetRect());
            Assert.Equal(defectId, rectangle.Attribute.Id);
            Assert.Equal("17", rectangle.Attribute.Text);
            Assert.Equal(message, rectangle.Attribute.Msg);

            using DrawCanvas canvas = CreateArvrOverlayCanvas();
            canvas.AddVisual(rectangle);

            List<Drawing> drawings = GetDrawings(rectangle);
            GeometryDrawing shape = Assert.Single(drawings.OfType<GeometryDrawing>());
            RectangleGeometry geometry = Assert.IsType<RectangleGeometry>(shape.Geometry);
            Assert.Equal(region, geometry.Rect);
        });
    }

    private static List<Drawing> GetDrawings(DrawingVisual visual)
    {
        DrawingGroup root = Assert.IsType<DrawingGroup>(visual.Drawing);
        Assert.NotEmpty(root.Children);
        Assert.False(root.Bounds.IsEmpty);

        List<Drawing> drawings = [];
        AddDrawings(root, drawings);
        return drawings;
    }

    private static void AddDrawings(Drawing drawing, List<Drawing> drawings)
    {
        if (drawing is DrawingGroup group)
        {
            foreach (Drawing child in group.Children)
                AddDrawings(child, drawings);
            return;
        }

        drawings.Add(drawing);
    }

    private static DrawCanvas CreateArvrOverlayCanvas()
    {
        return new DrawCanvas
        {
            IsLayoutUpdated = false,
            Scale = 1,
            TextFontSizeOverride = 8,
        };
    }

    internal static void RunOnStaThread(Action action)
    {
        Dispatcher dispatcher = WpfDispatcher.Value;
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Invoke(action);
    }

    internal static Task RunAsyncOnStaThread(Func<Task> action) => WpfDispatcher.Value.Invoke(action);

    private static Dispatcher CreateWpfDispatcher()
    {
        Dispatcher? dispatcher = null;
        Exception? startupFailure = null;
        using ManualResetEventSlim ready = new();
        Thread thread = new(() =>
        {
            try
            {
                Application application = Application.Current ?? new Application();
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Authorization.Instance ??= new Authorization();
                application.Resources["TextBox.Small"] = new Style(typeof(TextBox));
                application.Resources["ComboBox.Small"] = new Style(typeof(ComboBox));
                application.Resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
                application.Resources["ToolBarImage"] = new Style(typeof(Image));
                application.Resources["BaseStyle"] = new Style(typeof(Control));
                application.Resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
                application.Resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
                dispatcher = Dispatcher.CurrentDispatcher;
            }
            catch (Exception ex)
            {
                startupFailure = ex;
            }
            finally
            {
                ready.Set();
            }

            if (dispatcher != null)
                Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "ProjectARVRPro Tests WPF Host",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();

        if (startupFailure != null)
            throw new InvalidOperationException("Unable to start the ProjectARVRPro WPF test host.", startupFailure);
        return dispatcher ?? throw new InvalidOperationException("The ProjectARVRPro WPF test host did not create a dispatcher.");
    }
}
