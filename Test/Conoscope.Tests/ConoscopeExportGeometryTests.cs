using ColorVision.Engine.Templates.POI;
using Conoscope.Core;
using OpenCvSharp;
using System.Globalization;
using System.IO;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Point = System.Windows.Point;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeExportGeometryTests
{
    [Fact]
    public Task SelectionSurvivesPreviewChangesButRejectsModelChangeAndTabClosure() =>
        ConoscopeTestWorkspace.WithImage(view =>
        {
            view.RefreshRenderingFromConfig();
            var selected = view.CaptureMeasurement();
            view.cbImageCoordinateSystem.SelectedIndex = 2;
            view.SetDisplayChannel(ExportChannel.X);
            Assert.True(selected.Matches(view.CaptureMeasurement(), ExportChannel.Y));
            view.ConoscopeConfig.CurrentModel = ConoscopeModelType.VA80;
            Assert.False(selected.Matches(view.CaptureMeasurement(), ExportChannel.Y));
            var latest = view.CaptureMeasurement();
            view.Dispose();
            Assert.False(latest.Matches(view.CaptureMeasurement(), ExportChannel.Y));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ImmediatePanAfterCircleFitSurvivesChannelRefreshButNotAProjectionChange(bool waitForLayout)
    {
        return ConoscopeTestWorkspace.WithImage(view =>
        {
            using var surface = new HwndSource(new HwndSourceParameters("Conoscope zoom test", 1240, 570)
            {
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            });
            // The first image can arrive while a tab has no presentation source.
            view.RefreshRenderingFromConfig();
            surface.RootVisual = view;
            void Layout()
            {
                view.Measure(new System.Windows.Size(1240, 570));
                view.Arrange(new System.Windows.Rect(0, 0, 1240, 570));
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            }
            Layout();
            var zoom = view.ImageView.Viewport;
            Assert.True(zoom.ActualHeight > 0);
            Assert.Equal(Math.Min(zoom.ActualWidth, zoom.ActualHeight) / 240, zoom.ContentMatrix.M11, 8);
            void Fit() => view.FocusTools.btnCircleFit.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
            if (waitForLayout) zoom.InvalidateArrange();
            Fit();
            var fitted = zoom.ContentMatrix;
            zoom.Pan(new System.Windows.Vector(17, 9));
            if (waitForLayout) zoom.Zoom(1.2);
            var manual = zoom.ContentMatrix;
            Assert.NotEqual(fitted, manual);
            // A second input can arrive before the dispatcher reaches ContextIdle.
            view.State.DisplayChannel = ExportChannel.X;
            view.RefreshRenderingFromConfig();
            Layout();
            Assert.Equal(manual, zoom.ContentMatrix);
            view.cbImageCoordinateSystem.SelectedIndex = 1;
            Layout();
            Assert.True(view.FocusTools.btnCircleFit.IsEnabled);
            Assert.False(view.FocusTools.tglFocusCircleMode.IsEnabled);
            Assert.NotEqual(manual, zoom.ContentMatrix);
            Assert.Equal(fitted.M11, zoom.ContentMatrix.M11, 8);
            zoom.Pan(new System.Windows.Vector(-1, 3));
            Fit();
            Layout();
            Assert.Equal(fitted, zoom.ContentMatrix);
            surface.RootVisual = null;
        });
    }

    [Fact]
    public Task SnapshotPreservesTheActualPreviewNameAndPolarSamplingAxisAcrossViewChanges()
    {
        return ConoscopeTestWorkspace.WithImage(view =>
        {
            view.RefreshRenderingFromConfig();
            view.SetReferenceMode(ConoscopeCoordinateReferenceMode.AzimuthLine);
            string[] names = ["Polar", "H/V", "North Polar", "East Polar", "Polar"];
            List<ConoscopeCurveSessionEntry> entries = [];
            foreach (int index in new[] { 0, 1, 2, 3, 0 })
            {
                view.cbImageCoordinateSystem.SelectedIndex = index;
                var snapshot = Assert.IsType<ConoscopeCurveSnapshot>(view.CreateCurrentCurveSnapshot());
                Assert.Equal("polar-diameter-angle", snapshot.AxisKey);
                entries.Add(new(snapshot, true, 0));
            }

            string file = Path.GetTempFileName();
            try
            {
                ConoscopeCurveSessionFile.Save(file, new(entries, 0));
                var restored = ConoscopeCurveSessionFile.Load(file);
                Assert.Equal(names, restored.Entries.Select(entry => entry.Snapshot.CoordinateSystemName));
                foreach (var entry in restored.Entries)
                {
                    using var writer = new StringWriter(CultureInfo.InvariantCulture);
                    entry.Snapshot.WriteCsv(writer);
                    Assert.Contains($"# CoordinateSystem,{entry.Snapshot.CoordinateSystemName}{writer.NewLine}", writer.ToString());
                    Assert.True(entry.Snapshot.IsCompatibleWith(entries[0].Snapshot));
                    Assert.Equal(entries[0].Snapshot.Values, entry.Snapshot.Values);
                }
            }
            finally { File.Delete(file); }
        });
    }

    [Fact]
    public Task ImportedEllipsesShowTheCircularSamplingRuleAndKeepTheHistoricalRoi()
    {
        return ConoscopeTestWorkspace.WithImage(view =>
        {
            view.YMat!.Set(128, 120, 101f);
            view.RefreshRenderingFromConfig();
            var host = view.ImageView;
            host.ReplaceFocusCirclesFromPoiPoints([new PoiPoint(1, 1, "P", PoiShape.Circle, 120, 120, 20, 10)]);
            Assert.Equal(System.Windows.Visibility.Visible, view.FocusTools.tbCircleSamplingNotice.Visibility);
            Assert.True(view.TryGetFocusPointMeasurementCapture("W", out var capture, out var error), error);
            // The bright pixel 8 px below center is outside the drawn ellipse but in the R=10 sampling disc.
            Assert.True(Assert.Single(capture.Points).Measurement.Y > 1);
            host.ReplaceFocusCirclesFromPoiPoints([new PoiPoint(1, 1, "P", PoiShape.Circle, 120, 120, 20, 20)]);
            Assert.Equal(System.Windows.Visibility.Collapsed, view.FocusTools.tbCircleSamplingNotice.Visibility);
        });
    }

    [Fact]
    public Task ImportedPointsWithDistinctIdsAndTheSameNameCannotSilentlyReuseTheFirstMeasurement()
    {
        return ConoscopeTestWorkspace.WithImage(view =>
        {
            view.RefreshRenderingFromConfig();
            view.ImageView.ReplaceFocusCirclesFromPoiPoints([
                new PoiPoint(1, 1, "A", PoiShape.Circle, 160, 120, 12, 12),
                new PoiPoint(2, 1, "A", PoiShape.Circle, 120, 80, 12, 12)
            ]);
            Assert.False(view.TryGetFocusPointMeasurementCapture("W", out var capture, out var error));
            Assert.Null(capture);
            Assert.Equal(string.Format(Properties.Resources.MsgMeasurementDuplicateFocusPoint, "W", "A"), error);
        });
    }

    [Theory]
    [InlineData(ConoscopeCoordinateSystem.HorizontalVertical, false)]
    [InlineData(ConoscopeCoordinateSystem.HorizontalVertical, true)]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar, false)]
    [InlineData(ConoscopeCoordinateSystem.NorthPolar, true)]
    [InlineData(ConoscopeCoordinateSystem.EastPolar, false)]
    [InlineData(ConoscopeCoordinateSystem.EastPolar, true)]
    public Task ModelSwitchUpdatesProjectedProbe(ConoscopeCoordinateSystem coordinateSystem, bool useMask)
    {
        return ConoscopeTestWorkspace.WithImage(view =>
        {
            view.State.UsePseudoColorRangeLimit = useMask;
            view.State.CoordinateSystem = coordinateSystem;
            view.RefreshRenderingFromConfig();

            // Halfway along the positive horizontal axis, the same source pixel changes from 30° to 40°.
            var probe = new ConoscopeCoordinateReferenceChangedEventArgs(ConoscopeCoordinateReferenceMode.AzimuthLine,
                0, 0, new Point(180, 120), false, false);
            string ReadProbe()
            {
                view.ShowCoordinateDragOverlay(probe);
                return view.CoordinateDragOverlayText.Text;
            }
            Assert.Contains("H=30.00°", ReadProbe());
            view.ConoscopeConfig.CurrentModel = ConoscopeModelType.VA80;
            string updated = ReadProbe();
            Assert.Contains("H=40.00°", updated);
            Assert.Contains("x=0.500000, y=0.250000", updated);
        });
    }

    [Theory]
    [InlineData(false, ConoscopeCoordinateReferenceMode.FixedHorizontal)]
    [InlineData(true, ConoscopeCoordinateReferenceMode.FixedVertical)]
    public Task NinetyDegreeModelRestoresPolarImageAndReferenceWithoutClamping(bool useMask, ConoscopeCoordinateReferenceMode mode)
    {
        return ConoscopeTestWorkspace.WithImage(view =>
        {
            var selector = Assert.IsType<ComboBox>(view.FindName("cbImageCoordinateSystem"));
            var host = Assert.IsType<ConoscopeImageHost>(view.FindName("ImageView"));
            view.State.UsePseudoColorRangeLimit = useMask;
            selector.SelectedIndex = 1;
            view.SetReferenceMode(mode);
            Assert.Equal(mode, view.State.CoordinateAxis.ReferenceMode);
            Assert.Equal(241, Assert.IsAssignableFrom<BitmapSource>(host.Source).PixelWidth);

            var profile = ConoscopeModelProfile.CreateDefault(ConoscopeModelType.VA80);
            profile.MaxAngle = 90;
            view.ConoscopeConfig.ModelProfiles.Add(profile);
            view.ConoscopeConfig.CurrentModel = profile.ModelType;
            Assert.Equal(90, view.CreateExportContext().MaxAngle);
            Assert.Equal(240, Assert.IsAssignableFrom<BitmapSource>(host.Source).PixelWidth);
            Assert.Equal(ConoscopeCoordinateSystem.Polar, view.State.CoordinateSystem);
            Assert.Equal(ConoscopeCoordinateReferenceMode.AzimuthLine, view.State.CoordinateAxis.ReferenceMode);
            Assert.Equal(0, selector.SelectedIndex);
            Assert.False(selector.IsEnabled);

            view.ConoscopeConfig.CurrentModel = ConoscopeModelType.VA60;
            Assert.True(selector.IsEnabled);
            selector.SelectedIndex = 2;
            Assert.Equal(ConoscopeCoordinateSystem.NorthPolar, view.State.CoordinateSystem);
        });
    }

    [Fact]
    public Task CappedProjectionsDoNotChangeSourcePixelsUsedByLineAndCircleExports()
    {
        return ConoscopeTestWorkspace.Run(() =>
        {
            using ConoscopeView view = new();
            const int sourceSize = 4096;
            const double maxAngle = 60;
            Point sourceCenter = new(2048, 2048);
            double sourceScale = sourceSize / (maxAngle * 2);
            Mat source = new(sourceSize, sourceSize, MatType.CV_32FC1, Scalar.All(0));
            ConoscopeTestWorkspace.SetDocumentProperty(view, nameof(ConoscopeDocument.Y), source);
            source.Set(2048, 0, 10f);
            source.Set(2048, 1024, 20f);
            source.Set(2048, 2048, 30f);
            source.Set(2048, 3072, 40f);
            source.Set(2048, 4095, 50f);
            source.Set(1024, 2048, 60f);
            source.Set(3072, 2048, 70f);
            view.State.UsePseudoColorRangeLimit = false;
            view.State.UsePseudoColor = false;
            view.RefreshRenderingFromConfig();

            ConoscopeExportContext polarContext = view.CreateExportContext();
            (double[] polarLine, double[] polarCircle) = ExportSamples(polarContext);
            Assert.Equal(new double[] { 10, 20, 30, 40, 50 }, polarLine);
            Assert.Equal(new double[] { 40, 60, 20, 70, 40 }, polarCircle);

            foreach (ConoscopeCoordinateSystem coordinateSystem in new[]
            {
                ConoscopeCoordinateSystem.HorizontalVertical,
                ConoscopeCoordinateSystem.NorthPolar,
                ConoscopeCoordinateSystem.EastPolar,
            })
            {
                view.cbImageCoordinateSystem.SelectedIndex = (int)coordinateSystem;
                Assert.Equal(2049, Assert.IsAssignableFrom<BitmapSource>(view.ImageView.Source).PixelWidth);
                Assert.Equal(1024, view.State.CoordinateAxis.CenterX);
                Assert.Equal(1024, view.State.CoordinateAxis.CenterY);
                Assert.NotEqual(sourceScale, view.State.CoordinateAxis.ConoscopeCoefficient);

                ConoscopeExportContext projectedContext = view.CreateExportContext();
                Assert.Equal(sourceSize, projectedContext.ImageWidth);
                Assert.Equal(sourceSize, projectedContext.ImageHeight);
                Assert.Equal(sourceCenter, projectedContext.Center);
                Assert.Equal(sourceScale, projectedContext.PixelsPerDegree);
                (double[] projectedLine, double[] projectedCircle) = ExportSamples(projectedContext);
                Assert.Equal(polarLine, projectedLine);
                Assert.Equal(polarCircle, projectedCircle);
            }
        });
    }

    private static (double[] Line, double[] Circle) ExportSamples(ConoscopeExportContext context)
    {
        string linePath = Path.GetTempFileName();
        string circlePath = Path.GetTempFileName();
        try
        {
            ConoscopeExportService.ExportAzimuthCrossSection(linePath, ExportChannel.Y, context, 0,
                new ConoscopeCrossSectionExportOptions { StepDegrees = 30, IncludeMetadata = false });
            ConoscopeExportService.ExportPolarCrossSection(circlePath, ExportChannel.Y, context, 30,
                new ConoscopeCrossSectionExportOptions { StepDegrees = 90, IncludeMetadata = false });
            return (ReadValues(linePath), ReadValues(circlePath));
        }
        finally
        {
            File.Delete(linePath);
            File.Delete(circlePath);
        }
    }

    private static double[] ReadValues(string path)
    {
        return File.ReadLines(path).Skip(1).Select(line => double.Parse(line.Split(',')[1], CultureInfo.InvariantCulture)).ToArray();
    }

}
