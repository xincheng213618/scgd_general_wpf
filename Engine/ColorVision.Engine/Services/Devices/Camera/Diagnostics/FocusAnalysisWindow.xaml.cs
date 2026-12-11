using ColorVision.Core;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using cvColorVision;
using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.Camera.Diagnostics;

public partial class FocusAnalysisWindow : Window
{
    private readonly DeviceCamera device;
    private readonly int minimum, maximum;
    private readonly float exposure, gain;
    private FocusAnalysis? result;
    private CancellationTokenSource? cancellation;
    private bool closeRequested;

    internal FocusAnalysisWindow(DeviceCamera device)
    {
        this.device = device;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        this.ApplyCaption();
        var motor = device.PhyCamera?.Config.MotorConfig ?? device.Config.MotorConfig;
        minimum = motor.MinPosition;
        maximum = motor.MaxPosition;
        var display = device.DisplayConfig;
        exposure = (float)(device.Config.CameraMode == CameraMode.CV_MODE ? display.ExpTimeR : display.ExpTime);
        gain = display.Gain;
        var template = TemplateAutoFocus.Params.ElementAtOrDefault(display.AutoFocusTemplateIndex)?.Value;
        int start = Math.Max(minimum, template?.MinPosition ?? minimum);
        int end = Math.Min(maximum, template?.MaxPosition ?? maximum);
        // A disjoint template should prompt the operator to set a valid range, never expand to full travel.
        if (end <= start && template != null)
        {
            start = template.MinPosition;
            end = template.MaxPosition;
            Status.Text = Format("InvalidRange", minimum, maximum);
        }
        int step = (int)Math.Max(1, ((long)end - start) / 20);
        if (template != null && template.CurStep > 0 && 4L * template.CurStep <= (long)end - start) step = template.CurStep;
        StartBox.Text = start.ToString(CultureInfo.CurrentCulture);
        EndBox.Text = end.ToString(CultureInfo.CurrentCulture);
        StepBox.Text = step.ToString(CultureInfo.CurrentCulture);
        DeviceText.Text = Format("Device", device.Code, exposure, gain);
        RangeText.Text = Format("Range", minimum, maximum);
        if (!motor.IsUseMotor)
        {
            Status.Text = TextFor("Connect");
            RunButton.IsEnabled = false;
        }
        SpectrumPlotStyle.ApplyTheme(Chart.Plot, ThemeManager.Current.CurrentUITheme == Theme.Dark);
        Chart.Plot.XLabel(TextFor("Target"));
        Chart.Plot.YLabel(TextFor("Normalized"));
        Chart.Plot.Axes.Bottom.Label.FontName = ScottPlot.Fonts.Detect(TextFor("Target"));
        Chart.Plot.Axes.Left.Label.FontName = ScottPlot.Fonts.Detect(TextFor("Normalized"));
        Chart.Plot.Axes.SetLimitsY(-.05, 1.05);
    }

    private static string TextFor(string key) => EngineLocalization.Get("FocusAnalysis_" + key);
    private static string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, TextFor(key), args);

    private FocusScan ReadSettings()
    {
        if (!int.TryParse(StartBox.Text, out int start) || !int.TryParse(EndBox.Text, out int end)
            || !int.TryParse(StepBox.Text, out int step) || !int.TryParse(RoundsBox.Text, out int rounds))
            throw new ArgumentException(Format("InvalidRange", minimum, maximum));
        RoiRect roi = default;
        if (!string.IsNullOrWhiteSpace(RoiBox.Text))
        {
            string[] parts = RoiBox.Text.Replace('，', ',').Split(',');
            if (parts.Length != 4 || !int.TryParse(parts[0], out roi.X) || !int.TryParse(parts[1], out roi.Y)
                || !int.TryParse(parts[2], out roi.Width) || !int.TryParse(parts[3], out roi.Height) || roi.Width < 3 || roi.Height < 3)
                throw new ArgumentException(TextFor("InvalidRoi"));
        }
        var scan = new FocusScan(start, end, step, rounds, exposure, gain, roi);
        scan.Validate(minimum, maximum);
        return scan;
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null) { Stop(); return; }
        FocusScan scan;
        try { scan = ReadSettings(); }
        catch (ArgumentException error) { Status.Text = error.Message; return; }

        using var source = new CancellationTokenSource();
        cancellation = source;
        Settings.IsEnabled = CsvButton.IsEnabled = PngButton.IsEnabled = false;
        RunButton.Content = TextFor("Stop");
        Status.Text = Format("Starting", scan.Points, scan.Frames);
        Summary.Text = TextFor("Principle");
        result = null;
        Results.ItemsSource = null;
        Chart.Plot.Clear();
        Chart.Plot.HideLegend();
        Chart.Refresh();
        EmptyText.Text = Status.Text;
        EmptyText.Visibility = Progress.Visibility = Visibility.Visible;
        Progress.Maximum = scan.Frames;
        Progress.Value = 0;
        try
        {
            void Report(int count, FocusSample sample) => Dispatcher.BeginInvoke(() =>
            {
                if (source != cancellation || source.IsCancellationRequested) return;
                Progress.Value = count;
                Status.Text = Format("Progress", sample.Round, scan.Rounds, count, scan.Frames, sample.Position, sample.Readback);
                EmptyText.Text = Status.Text;
            });

            var record = device.RunLocalCommand("FocusAnalysis", () =>
                device.LocalCameraSession.AnalyzeFocus(scan, source.Token, Report));
            var state = await record.LegacyNotificationCompletion;
            if (state == MsgRecordState.Success && record.MsgReturn.Data is FocusAnalysis analysis)
            {
                ShowResults(analysis);
                result = analysis;
                CsvButton.IsEnabled = PngButton.IsEnabled = true;
            }
            else
            {
                Status.Text = source.IsCancellationRequested && record.MsgReturn.Code == DeviceCamera.LocalAutoFocusCanceledCode
                    ? TextFor("Stopped") : record.MsgReturn.Message;
                EmptyText.Text = TextFor("Incomplete");
            }
        }
        catch (Exception error)
        {
            Status.Text = error.Message;
            EmptyText.Text = TextFor("Incomplete");
        }
        finally
        {
            cancellation = null;
            Settings.IsEnabled = RunButton.IsEnabled = true;
            RunButton.Content = TextFor("Run");
            Progress.Visibility = Visibility.Collapsed;
            if (closeRequested) Close();
        }
    }

    private void ShowResults(FocusAnalysis analysis)
    {
        var scan = analysis.Scan;
        var chart = Chart.Plot;
        string[] colors = ["#258AD8", "#E17D18", "#119B83", "#A364D7"];
        double[] x = analysis.Samples.Take(scan.Points).Select(s => (double)s.Position).ToArray();
        foreach (var curve in analysis.Curves)
        {
            var line = chart.Add.Scatter(x, curve.Normalized);
            line.Color = ScottPlot.Color.FromHex(colors[(int)curve.Method]);
            line.LineWidth = analysis.Recommendations.Contains(curve) ? 3 : 1.7f;
            line.MarkerSize = scan.Points <= 100 ? 4 : 0;
            line.LegendText = curve.Method.ToString();
        }
        chart.ShowLegend(ScottPlot.Alignment.UpperRight);
        chart.Axes.AutoScale();
        chart.Axes.SetLimitsY(-.05, 1.05);
        Chart.Refresh();
        EmptyText.Visibility = Visibility.Collapsed;
        Results.ItemsSource = analysis.Curves.Select(c => new
        {
            c.Method,
            Peak = c.Warning == "Flat" ? "—" : c.Peak.ToString(CultureInfo.CurrentCulture),
            Readback = c.Warning == "Flat" ? "—" : c.Readback.ToString("F1", CultureInfo.CurrentCulture),
            c.PeakScore,
            Spread = c.Warning == "Flat" ? "—" : c.Spread.ToString(CultureInfo.CurrentCulture),
            c.ContrastText,
            Verdict = TextFor(c.Warning ?? (analysis.Recommendations.Contains(c) ? "Best" : "Eligible"))
        }).ToArray();
        Status.Text = Format("Completed", scan.Rounds, scan.Points, scan.Frames, x[0], x[^1]);
        Summary.Text = analysis.Recommendations.FirstOrDefault() is { } best
            ? Format("Recommendation", analysis.RecommendedMethods, best.Spread, best.ContrastText)
            : TextFor("None");
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (result == null) return;
        bool csv = sender == CsvButton;
        var dialog = new SaveFileDialog
        {
            Filter = csv ? "CSV (*.csv)|*.csv" : "PNG (*.png)|*.png",
            FileName = $"FocusAnalysis_{DateTime.Now:yyyyMMdd_HHmmss}"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (csv)
            {
                using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
                writer.WriteLine("Round,MotorTarget,MotorReadback,Variance,Tenengrad,Laplace,CalResol,ExposureMs,Gain,RoiX,RoiY,RoiWidth,RoiHeight");
                var scan = result.Scan;
                var roi = scan.Roi;
                foreach (var p in result.Samples)
                    writer.WriteLine(FormattableString.Invariant($"{p.Round},{p.Position},{p.Readback},{p.Variance:R},{p.Tenengrad:R},{p.Laplace:R},{p.CalResol:R},{scan.Exposure:R},{scan.Gain:R},{roi.X},{roi.Y},{roi.Width},{roi.Height}"));
            }
            else Chart.Plot.SavePng(dialog.FileName, 1400, 760);
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, Title); }
    }

    private void Stop()
    {
        cancellation?.Cancel();
        RunButton.IsEnabled = false;
        Status.Text = EmptyText.Text = TextFor("Stopping");
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (cancellation == null) return;
        e.Cancel = closeRequested = true;
        Stop();
    }
}
