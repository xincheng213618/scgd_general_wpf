using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Controls;
using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Testing;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class CameraViewLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FocusStopUsesTheStartButtonAndLocksOtherCameraControls(bool fineFocus) => WpfTestHost.Invoke(() =>
    {
        var resources = Application.Current.Resources;
        bool addConverter = !resources.Contains("bool2VisibilityConverter");
        bool addStyle = !resources.Contains("ComboBox.Small");
        if (addConverter) resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
        if (addStyle) resources["ComboBox.Small"] = new Style(typeof(ComboBox));
        try
        {
            var capture = new CameraCaptureControl();
            Button start = fineFocus ? capture.FineFocusButton : capture.AutoFocusButton;
            Button other = fineFocus ? capture.AutoFocusButton : capture.FineFocusButton;
            object original = start.Content;

            capture.SetFocusOperationState(operating: true, busy: true, start, canStop: true, stopping: false);
            Assert.Equal(EngineLocalization.Get("CameraPanel_StopAutoFocus"), start.Content);
            Assert.True(start.IsEnabled);
            Assert.False(other.IsEnabled);
            Assert.False(capture.MoveButton.IsEnabled);
            Assert.False(capture.TakePhotoButton.IsEnabled);
            Assert.False(capture.ComboxAutoFocus.IsEnabled);

            capture.SetFocusOperationState(operating: true, busy: true, start, canStop: false, stopping: true);
            Assert.Equal(EngineLocalization.Get("CameraPanel_AutoFocusStopping"), start.Content);
            Assert.False(start.IsEnabled);
            capture.ResetFocusButton(start);
            capture.SetFocusOperationState(operating: false, busy: false, null, canStop: false, stopping: false);
            Assert.Equal(original, start.Content);
            Assert.True(start.IsEnabled);
            Assert.True(other.IsEnabled);
            Assert.Equal(Visibility.Collapsed, capture.MotorPowerButton.Visibility);

            capture.SetFocusOperationState(operating: false, busy: false, null, canStop: false, stopping: false, motorPowerEnabled: false);
            Assert.Equal(Visibility.Visible, capture.MotorPowerButton.Visibility);
            Assert.Equal(EngineLocalization.Get("CameraPanel_MotorEnablePower"), capture.MotorPowerButton.Content);
            Assert.True(capture.ReadPositionButton.IsEnabled);
            Assert.False(capture.MoveButton.IsEnabled);
            Assert.False(start.IsEnabled);

            capture.SetFocusOperationState(operating: false, busy: false, null, canStop: false, stopping: false, motorPowerEnabled: true);
            Assert.Equal(EngineLocalization.Get("CameraPanel_MotorDisablePower"), capture.MotorPowerButton.Content);
            Assert.True(capture.MotorPowerButton.IsEnabled);
            Assert.True(capture.MoveButton.IsEnabled);
            Assert.True(start.IsEnabled);
        }
        finally
        {
            if (addConverter) resources.Remove("bool2VisibilityConverter");
            if (addStyle) resources.Remove("ComboBox.Small");
        }
    });

    [Fact]
    public void FocusCurveRespectsManualCloseAndResetsWhenVideoEnds() => StaTest.Run(() =>
    {
        var chart = new CameraFocusChart();
        var panel = (Border)chart.FindName("ChartPanel");
        var show = (Button)chart.FindName("ShowChartButton");
        var hide = (Button)chart.FindName("HideChartButton");
        var readout = (TextBlock)chart.FindName("ChartReadout");
        var detail = (TextBlock)chart.FindName("ChartDetailReadout");
        var host = (ContentControl)chart.FindName("PlotHost");
        Assert.Null(host.Content);

        chart.BeginAutoFocus();
        Assert.Equal(Visibility.Visible, panel.Visibility);
        Assert.Equal(TextWrapping.Wrap, readout.TextWrapping);
        hide.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        chart.AddAutoFocusSample(200, 5);
        chart.AddAutoFocusSample(100, 3);
        chart.CompleteAutoFocus(new LocalAutoFocusResult(200, 5, 2, 300) { VidPosition = 42 });
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        Assert.Equal(Visibility.Visible, show.Visibility);

        show.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Visible, panel.Visibility);
        Assert.Contains("VID 42", readout.Text);
        chart.MaxWidth = 260;
        chart.Measure(new Size(260, 240));
        chart.Arrange(new Rect(0, 0, 260, 240));
        Assert.InRange(hide.TranslatePoint(new Point(hide.ActualWidth, 0), chart).X, 1, chart.ActualWidth);
        var plot = Assert.IsType<WpfPlot>(host.Content).Plot;
        var focus = Assert.Single(plot.PlottableList.OfType<Scatter>());
        Assert.Equal(new double[] { 100, 200 }, focus.Data.GetScatterPoints().Select(point => point.X));
        var best = Assert.Single(plot.PlottableList.OfType<Marker>());
        Assert.Equal(200, best.Location.X);

        chart.BeginVideo(calculateFocus: true);
        string initialMetrics = readout.Text;
        hide.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        chart.AddVideoSample(7);
        chart.UpdateVideoDisplayMetrics(3.5, 123);
        chart.UpdateVideoCrossGuideStatus("PASS · ΔX 1.00 · ΔY 2.00 · d 2.24 px\nRz +1.00° · Rx 0.00° · Ry 0.00°");
        show.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Empty(plot.PlottableList.OfType<Marker>());
        Assert.Equal(7, Assert.Single(Assert.Single(plot.PlottableList.OfType<Scatter>()).Data.GetScatterPoints()).Y);
        Assert.Equal(TextWrapping.NoWrap, readout.TextWrapping);
        string activeMetrics = readout.Text;
        Assert.Contains(3.5.ToString("F1", CultureInfo.CurrentCulture), activeMetrics);
        Assert.Contains(123.ToString("N0", CultureInfo.CurrentCulture), activeMetrics);
        Assert.Contains(7.ToString("G6", CultureInfo.CurrentCulture), activeMetrics);
        Assert.DoesNotContain('\n', activeMetrics);
        Assert.Equal(Visibility.Visible, detail.Visibility);
        Assert.Contains("PASS", detail.Text);
        Assert.Contains("Rz +1.00°", detail.Text);

        chart.ResetVideoSamples(calculateFocus: false);
        Assert.Equal(Visibility.Collapsed, host.Visibility);
        Assert.Contains(3.5.ToString("F1", CultureInfo.CurrentCulture), readout.Text);
        Assert.Contains(123.ToString("N0", CultureInfo.CurrentCulture), readout.Text);
        Assert.Contains("—", readout.Text);
        chart.UpdateVideoCrossGuideStatus(null);
        Assert.Equal(Visibility.Collapsed, detail.Visibility);
        chart.EndVideo();
        chart.AddVideoSample(9);
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        Assert.Equal(Visibility.Collapsed, show.Visibility);
        chart.BeginVideo(calculateFocus: true);
        Assert.Empty(plot.PlottableList);
        Assert.Equal(Visibility.Visible, host.Visibility);
        Assert.Equal(initialMetrics, readout.Text);
        chart.EndVideo();
    });

    [Fact]
    public void FocusBoundaryStaysInTheChartAcrossPreviewRecoveryAndClearsOnTheNextRun() => StaTest.Run(() =>
    {
        var chart = new CameraFocusChart();
        var panel = (Border)chart.FindName("ChartPanel");
        var notice = (Border)chart.FindName("BoundaryNotice");
        var text = (TextBlock)chart.FindName("BoundaryReadout");
        chart.Resources["DangerBrush"] = Brushes.Crimson;
        void CheckMarker(ScottPlot.Color expected)
        {
            ((Button)chart.FindName("HideChartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)chart.FindName("ShowChartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var plot = Assert.IsType<WpfPlot>(((ContentControl)chart.FindName("PlotHost")).Content).Plot;
            Assert.Equal(expected, Assert.Single(plot.PlottableList.OfType<Marker>()).MarkerFillColor);
        }
        chart.BeginAutoFocus();
        chart.MotorPosition = 360004;
        chart.MotorVid = 6159.9;
        chart.CompleteAutoFocus(new LocalAutoFocusResult(360000, 65, 18, 100)
        {
            Boundary = FocusBoundary.Lower, ActualPosition = 360004, VidPosition = 6159.9
        });
        Assert.Equal(Visibility.Visible, notice.Visibility);
        Assert.Contains("360000", text.Text);
        Assert.Same(Brushes.Crimson, notice.BorderBrush);
        Assert.Same(Brushes.Crimson, text.Foreground);
        CheckMarker(ScottPlot.Colors.Red);
        Assert.Contains("360004", ((TextBlock)chart.FindName("ChartReadout")).Text);
        Assert.Equal(Visibility.Collapsed, ((TextBlock)chart.FindName("ChartDetailReadout")).Visibility);
        chart.MotorPosition = 360005;
        Assert.Equal(Visibility.Visible, ((TextBlock)chart.FindName("ChartDetailReadout")).Visibility);
        string lower = text.Text;
        ((Button)chart.FindName("HideChartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        chart.BeginVideo(calculateFocus: true, resumeAfterFocus: true);
        chart.UpdateVideoCrossGuideStatus("PASS");
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        ((Button)chart.FindName("ShowChartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Visible, notice.Visibility);
        Assert.Equal(lower, text.Text);

        chart.BeginAutoFocus();
        Assert.Equal(Visibility.Collapsed, notice.Visibility);
        chart.CompleteAutoFocus(new LocalAutoFocusResult(400000, 70, 20, 110) { Boundary = FocusBoundary.Upper });
        Assert.Contains("400000", text.Text);
        CheckMarker(ScottPlot.Colors.Red);
        chart.BeginVideo(calculateFocus: false);
        Assert.Equal(Visibility.Collapsed, notice.Visibility);
        chart.BeginAutoFocus();
        chart.CompleteAutoFocus(new LocalAutoFocusResult(356000, 72, 20, 100));
        Assert.Empty(text.Text);
        CheckMarker(ScottPlot.Colors.Orange);
        Assert.Equal(Visibility.Collapsed, notice.Visibility);
    });

    [Fact]
    public void FocusCurveShowsTheVerifiedScoreAndKeepsRepeatedMeasurements() => StaTest.Run(() =>
    {
        var chart = new CameraFocusChart();
        chart.BeginAutoFocus("Variance");
        ((Button)chart.FindName("HideChartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        chart.AddAutoFocusSample(80000, 28.5);
        chart.AddAutoFocusSample(90000, 28.6);
        chart.AddAutoFocusSample(80000, 28.4);
        chart.CompleteAutoFocus(new LocalAutoFocusResult(90000, 28.6, 3, 100)
        {
            Verification = new(80000, 28.9, 28.4, 90000, 28.6)
        });
        ((Button)chart.FindName("ShowChartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        string[] lines = ((TextBlock)chart.FindName("ChartReadout")).Text.Split('\n');
        Assert.Contains("90000", lines[0]);
        Assert.Contains(28.6.ToString("G6", CultureInfo.CurrentCulture), lines[0]);
        Assert.Contains("80000", lines[1]);
        Assert.Contains(28.9.ToString("G6", CultureInfo.CurrentCulture), lines[1]);
        Assert.Contains(28.4.ToString("G6", CultureInfo.CurrentCulture), lines[1]);
        var plot = Assert.IsType<WpfPlot>(((ContentControl)chart.FindName("PlotHost")).Content).Plot;
        var curve = Assert.Single(plot.PlottableList.OfType<Scatter>());
        Assert.Equal(new[] { 28.5, 28.4, 28.6 }, curve.Data.GetScatterPoints().Select(point => point.Y));
        var markers = plot.PlottableList.OfType<Marker>().ToArray();
        Assert.Equal((80000d, 28.4), (markers[0].Location.X, markers[0].Location.Y));
        Assert.Equal((90000d, 28.6), (markers[1].Location.X, markers[1].Location.Y));
    });

    [Fact]
    public void VidResultUsesOneCoordinateForTheReadoutCurveAndCsvAfterRejectedFit() => StaTest.Run(() =>
    {
        KeyValuePair<int, double>[] samples = [new(200, 8), new(200, 12), new(220, 7), new(198, 9)];
        var result = new LocalAutoFocusResult(200, 12, samples.Length, 40)
        {
            ActualPosition = 201, VidPointOverride = 202, VidPosition = 1234.5,
            Verification = new(198, 13, 9, 200, 12)
        };
        var chart = new CameraFocusChart();
        chart.BeginAutoFocus();
        ((Button)chart.FindName("HideChartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        foreach (var sample in samples) chart.AddAutoFocusSample(sample.Key, sample.Value);
        chart.MotorPosition = result.ResultPosition;
        chart.MotorVid = result.VidPosition;
        chart.CompleteAutoFocus(result);
        ((Button)chart.FindName("ShowChartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("202", ((TextBlock)chart.FindName("ChartReadout")).Text);
        Assert.Equal(Visibility.Collapsed, ((TextBlock)chart.FindName("ChartDetailReadout")).Visibility);
        var plot = Assert.IsType<WpfPlot>(((ContentControl)chart.FindName("PlotHost")).Content).Plot;
        var curve = Assert.Single(plot.PlottableList.OfType<Scatter>());
        Assert.Equal(new[] { 198d, 200, 202, 220 }, curve.Data.GetScatterPoints().Select(p => p.X));
        var marker = plot.PlottableList.OfType<Marker>().Last();
        Assert.Equal((202d, 12d), (marker.Location.X, marker.Location.Y));

        var frame = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray8, null, new byte[4], 2);
        var evidence = new CameraAutoFocusEvidence(frame, result, samples, "cam", "Variance");
        Assert.Equal(202, evidence.Position);
        Assert.Equal(1234.5, evidence.VidPosition);
        string path = Path.GetTempFileName();
        try
        {
            evidence.SaveSamplesCsv(path, default);
            Assert.Equal(new[] { "MotorPosition,Sharpness", "200,8", "202,12", "220,7", "198,9" }, File.ReadAllLines(path));
            Assert.Equal(200, samples[1].Key);
        }
        finally { File.Delete(path); }
    });

    [Fact]
    public void CompletedFocusResultExportsAllFilesWhileHiddenAndKeepsExistingResults() => StaTest.Run(() =>
    {
        var chart = new CameraFocusChart();
        var panel = (Border)chart.FindName("ChartPanel");
        var hide = (Button)chart.FindName("HideChartButton");
        KeyValuePair<int, double>[] samples = [new(300, 4.25), new(200, 4.75), new(100, 3.5), new(200, 5.12345678912345)];
        var best = new LocalAutoFocusResult(200, samples[^1].Value, samples.Length, 300)
        {
            VidPosition = 42, Verification = new(200, 5.5, samples[^1].Value, 200, 4.75)
        };
        chart.BeginAutoFocus("Variance");
        hide.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        foreach (var sample in samples) chart.AddAutoFocusSample(sample.Key, sample.Value);
        chart.CompleteAutoFocus(best);
        var bitmap = BitmapSource.Create(360, 240, 96, 96, PixelFormats.Gray8, null,
            Enumerable.Repeat((byte)180, 360 * 240).ToArray(), 360);
        bitmap.Freeze();
        var evidence = new CameraAutoFocusEvidence(bitmap, best, samples, "VID100", "Variance");

        DirectoryInfo output = Directory.CreateTempSubdirectory("ColorVision-AutoFocus-");
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var time = new DateTime(2026, 11, 11, 16, 30, 15, 123);
            string day = Path.Combine(output.FullName, "VID100", "2026-11-11");
            Directory.CreateDirectory(day);
            string legacy = Path.Combine(day, "20261111_163015_123.png");
            File.WriteAllText(legacy, "previous release");
            string path = Task.Run(() => evidence.SaveLocalResult(output.FullName, time, default)).GetAwaiter().GetResult();
            string duplicate = evidence.SaveLocalResult(output.FullName, time, default);
            Assert.Equal(Path.Combine(day, "20261111_163015_123"), path);
            Assert.Equal(Path.Combine(day, "20261111_163015_123_2"), duplicate);
            Assert.Equal("previous release", File.ReadAllText(legacy));
            Assert.Equal(2, Directory.GetDirectories(day).Length);
            Assert.Equal(3, Directory.GetFiles(path).Length);
            Assert.Equal(new[] { "MotorPosition,Sharpness", "300,4.25", "200,4.75", "100,3.5", "200,5.12345678912345" },
                File.ReadAllLines(Path.Combine(path, "FocusSamples.csv")));

            BitmapFrame curve = LoadPng("FocusCurve.png");
            Assert.Equal((1120, 660), (curve.PixelWidth, curve.PixelHeight));
            BitmapFrame image = LoadPng("FocusImage.png");
            Assert.Equal((360, 240), (image.PixelWidth, image.PixelHeight));
            var composed = new FormatConvertedBitmap(image, PixelFormats.Gray8, null, 0);
            var pixel = new byte[1];
            composed.CopyPixels(new Int32Rect(8, 8, 1, 1), pixel, 1, 0);
            Assert.Equal(0, pixel[0]);
            composed.CopyPixels(new Int32Rect(350, 230, 1, 1), pixel, 1, 0);
            Assert.Equal(180, pixel[0]);
            Assert.Equal(Visibility.Collapsed, panel.Visibility);

            BitmapFrame LoadPng(string name)
            {
                using var stream = File.OpenRead(Path.Combine(path, name));
                return Assert.Single(new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            output.Delete(recursive: true);
        }
    });

    [Fact]
    public void DetachResultListViewClearsSharedDataAndUiHandlersIdempotently()
    {
        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                ObservableCollection<string> items = ["first", "second"];
                ListView listView = new()
                {
                    ItemsSource = items,
                    ContextMenu = new ContextMenu(),
                };
                BindingOperations.SetBinding(listView, ListView.HeightProperty, new Binding { Source = 100d });
                listView.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy));

                int selectionNotifications = 0;
                SelectionChangedEventHandler selectionHandler = (_, _) => selectionNotifications++;
                KeyEventHandler previewKeyDownHandler = (_, _) => { };
                listView.SelectionChanged += selectionHandler;
                listView.PreviewKeyDown += previewKeyDownHandler;

                ViewCamera.DetachResultListView(listView, selectionHandler, previewKeyDownHandler);
                ViewCamera.DetachResultListView(listView, selectionHandler, previewKeyDownHandler);

                Assert.Null(listView.ItemsSource);
                selectionNotifications = 0;
                listView.ItemsSource = items;
                listView.SelectedIndex = 0;

                Assert.Equal(0, selectionNotifications);
                Assert.Null(BindingOperations.GetBindingExpression(listView, ListView.HeightProperty));
                Assert.Null(listView.ContextMenu);
                Assert.Empty(listView.CommandBindings);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        Assert.True(thread.TrySetApartmentState(ApartmentState.STA));
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "STA lifecycle test did not finish.");

        if (failure != null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
