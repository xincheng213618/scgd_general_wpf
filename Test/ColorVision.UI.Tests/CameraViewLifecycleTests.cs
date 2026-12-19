using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class CameraViewLifecycleTests
{
    [Fact]
    public void VidResultUsesOneCoordinateForTheReadoutCurveAndCsvAfterRejectedFit() => WpfTestHost.Invoke(() =>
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
    public void CompletedFocusResultExportsAllFilesWhileHiddenAndKeepsExistingResults() => WpfTestHost.Invoke(() =>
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
}
