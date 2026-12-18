using ColorVision.Core;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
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
    private readonly MotorConfig motor;
    private readonly DeviceCamera.MotorSettingsTarget? travelTarget;
    private readonly int connectionVersion;
    private readonly int minimum, maximum;
    private readonly float exposure, gain;
    private FocusAnalysis? result;
    private FocusAnalysis? Displayed => CoarseButton.IsChecked == true && result?.Coarse != null ? result.Coarse : result;
    private CancellationTokenSource? cancellation;
    private bool closeRequested;

    internal FocusAnalysisWindow(DeviceCamera device)
    {
        this.device = device;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        this.ApplyCaption();
        motor = device.PhyCamera?.Config.MotorConfig ?? device.Config.MotorConfig;
        travelTarget = device.CaptureMotorSettingsTarget();
        connectionVersion = device.LocalCameraSession.ConnectionVersion;
        minimum = motor.MinPosition;
        maximum = motor.MaxPosition;
        var display = device.DisplayConfig;
        exposure = (float)(device.Config.CameraMode == CameraMode.CV_MODE ? display.ExpTimeR : display.ExpTime);
        gain = display.Gain;
        var template = LocalAutoFocusParameters.ReadDevice(display);
        int start = Math.Max(minimum, template?.Minimum ?? minimum);
        int end = Math.Min(maximum, template?.Maximum ?? maximum);
        // A disjoint template should prompt the operator to set a valid range, never expand to full travel.
        if (end <= start && template != null)
        {
            start = template.Minimum;
            end = template.Maximum;
        }
        int step = (int)Math.Max(1, ((long)end - start) / 20);
        if (template != null && template.InitialStep > 0 && 4L * template.InitialStep <= (long)end - start) step = template.InitialStep;
        StartBox.Text = start.ToString(CultureInfo.CurrentCulture);
        EndBox.Text = end.ToString(CultureInfo.CurrentCulture);
        StepBox.Text = step.ToString(CultureInfo.CurrentCulture);
        DeviceText.Text = Format("Device", device.Code, exposure, gain);
        string source = TextFor(device.PhyCamera == null ? "Logical" : "Physical");
        RangeText.Text = Format("Range", source, minimum, maximum, template == null
            ? TextFor("NoFocusRange") : Format("FocusRange", template.Minimum, template.Maximum));
        Settings.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdatePlan()));
        AutoFineBox.Checked += (_, _) => UpdatePlan();
        AutoFineBox.Unchecked += (_, _) => UpdatePlan();
        UpdatePlan();
        SpectrumPlotStyle.ApplyTheme(Chart.Plot, ThemeManager.Current.CurrentUITheme == Theme.Dark);
        Chart.Plot.XLabel(TextFor("Target"));
        Chart.Plot.YLabel(TextFor("Normalized"));
        Chart.Plot.Axes.Bottom.Label.FontName = ScottPlot.Fonts.Detect(TextFor("Target"));
        Chart.Plot.Axes.Left.Label.FontName = ScottPlot.Fonts.Detect(TextFor("Normalized"));
        Chart.Plot.Axes.SetLimitsY(-.05, 1.05);
    }

    private static string TextFor(string key) => EngineLocalization.Get("FocusAnalysis_" + key);
    private static string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, TextFor(key), args);

    private bool TravelChanged => connectionVersion != device.LocalCameraSession.ConnectionVersion
        || !ReferenceEquals(motor, device.PhyCamera?.Config.MotorConfig ?? device.Config.MotorConfig)
        || (minimum, maximum) != (motor.MinPosition, motor.MaxPosition);

    private FocusScan? UpdatePlan()
    {
        if (cancellation != null || TravelEditor.Visibility == Visibility.Visible) return null;
        StepLabel.Text = TextFor(AutoFineBox.IsChecked == true ? "CoarseStep" : "Step");
        var status = device.LocalCameraSession.MotorStatus;
        bool reconnect = TravelChanged || status.State == LocalMotorState.Reconnect;
        TravelButton.IsEnabled = travelTarget?.IsCurrent(device) == true && !reconnect;
        RunButton.IsEnabled = false;
        PlanText.SetResourceReference(TextBlock.ForegroundProperty, "EditorSyntaxErrorBrush");
        if (reconnect || !status.CanRead)
        {
            PlanText.Text = reconnect ? TextFor("Reconnect") : status.Detail ?? TextFor("Connect");
            return null;
        }
        try
        {
            var scan = ReadSettings();
            PlanText.Text = Format(scan.AutoRefine ? "AutoPlan" : "Plan", scan.Start, scan.LastTarget, scan.Points, scan.Rounds, scan.Frames);
            PlanText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            RunButton.IsEnabled = true;
            return scan;
        }
        catch (ArgumentException error) { PlanText.Text = error.Message; return null; }
    }

    private void Travel_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || !TravelButton.IsEnabled || travelTarget == null) return;
        if (TravelChanged || !travelTarget.IsCurrent(device)) { UpdatePlan(); return; }
        Settings.IsEnabled = TravelButton.IsEnabled = RunButton.IsEnabled = false;
        MotorMinBox.Text = minimum.ToString(CultureInfo.CurrentCulture);
        MotorMaxBox.Text = maximum.ToString(CultureInfo.CurrentCulture);
        TravelHint.Text = TextFor("EditTravelHint");
        TravelHint.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        TravelEditor.Visibility = Visibility.Visible;
        MotorMinBox.Focus();
    }

    private void CancelTravel_Click(object sender, RoutedEventArgs e)
    {
        TravelEditor.Visibility = Visibility.Collapsed;
        Settings.IsEnabled = true;
        UpdatePlan();
    }

    private void SaveTravel_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || TravelEditor.Visibility != Visibility.Visible || travelTarget == null) return;
        try
        {
            if (!int.TryParse(MotorMinBox.Text, out int lower) || !int.TryParse(MotorMaxBox.Text, out int upper))
                throw new ArgumentException(TextFor("InvalidTravel"));
            if ((lower, upper) == (minimum, maximum)) { CancelTravel_Click(sender, e); return; }
            device.SaveMotorTravel(travelTarget, lower, upper);
            MQTTServiceBase.log.Info($"[FocusAnalysis] Travel saved Camera={device.Code} Port={travelTarget.Port} Previous=[{minimum},{maximum}] Next=[{lower},{upper}] ReconnectRequired=True");
            TravelEditor.Visibility = Visibility.Collapsed;
            RangeText.Text = Format("SavedTravel", lower, upper);
            // The connected motor still uses its original limits. Never reopen a camera or move it here.
            UpdatePlan();
        }
        catch (Exception error)
        {
            TravelHint.Text = error.Message;
            TravelHint.SetResourceReference(TextBlock.ForegroundProperty, "EditorSyntaxErrorBrush");
        }
    }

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
        var scan = new FocusScan(start, end, step, rounds, exposure, gain, roi) { AutoRefine = AutoFineBox.IsChecked == true };
        scan.Validate(minimum, maximum);
        return scan;
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null) { Stop(); return; }
        if (UpdatePlan() is not { } scan) return;
        if ((scan.Start == minimum || scan.LastTarget == maximum)
            && MessageBox1.Show(this, Format("ConfirmBoundary", scan.Start, scan.LastTarget, minimum, maximum),
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        if (TravelChanged) { UpdatePlan(); return; }

        using var source = new CancellationTokenSource();
        cancellation = source;
        Settings.IsEnabled = TravelButton.IsEnabled = CsvButton.IsEnabled = PngButton.IsEnabled = false;
        MQTTServiceBase.log.Info($"[FocusAnalysis] Requested Camera={device.Code} Controller={motor.eFOCUSCOMMUN} Port={motor.SzComName} MotorRange=[{minimum},{maximum}] Range=[{scan.Start},{scan.End}] LastTarget={scan.LastTarget} Step={scan.Step} Rounds={scan.Rounds} AutoRefine={scan.AutoRefine}");
        RunButton.Content = TextFor("Stop");
        string phase = scan.AutoRefine ? TextFor("Coarse") + " · " : string.Empty;
        Status.Text = phase + Format("Starting", scan.Points, scan.Frames);
        Summary.Visibility = Stages.Visibility = Visibility.Collapsed;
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
            void FineStarting(FocusScan fine) => Dispatcher.BeginInvoke(() =>
            {
                if (source != cancellation || source.IsCancellationRequested) return;
                phase = TextFor("Fine") + " · ";
                PlanText.Text = Format("FinePlan", fine.Start, fine.LastTarget, fine.Step, fine.Points, fine.Rounds, fine.Frames);
                Progress.Value = 0;
                Progress.Maximum = fine.Frames;
                EmptyText.Text = Status.Text = phase + Format("Starting", fine.Points, fine.Frames);
            });

            void Report(int count, FocusSample sample) => Dispatcher.BeginInvoke(() =>
            {
                if (source != cancellation || source.IsCancellationRequested) return;
                Progress.Value = count;
                Status.Text = phase + Format("Progress", sample.Round, scan.Rounds, count, Progress.Maximum, sample.Position, sample.Readback);
                EmptyText.Text = Status.Text;
            });

            var record = device.RunLocalCommand("FocusAnalysis", () =>
                device.LocalCameraSession.AnalyzeFocus(scan, source.Token, Report, FineStarting));
            var state = await record.LegacyNotificationCompletion;
            if (state == MsgRecordState.Success && record.MsgReturn.Data is FocusAnalysis analysis)
            {
                FineButton.IsChecked = true;
                ShowResults(analysis);
                result = analysis;
                if (analysis.Coarse != null) Stages.Visibility = Visibility.Visible;
                CsvButton.IsEnabled = PngButton.IsEnabled = true;
            }
            else
            {
                Status.Text = source.IsCancellationRequested && record.MsgReturn.Code == DeviceCamera.LocalAutoFocusCanceledCode
                    ? TextFor("Stopped") : record.MsgReturn.Message;
                if (record.MsgReturn.Code != DeviceCamera.LocalAutoFocusCanceledCode)
                    MQTTServiceBase.log.Warn($"[FocusAnalysis] Command failed Camera={device.Code} Error={Status.Text}");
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
            Settings.IsEnabled = true;
            UpdatePlan();
            RunButton.Content = TextFor("Run");
            Progress.Visibility = Visibility.Collapsed;
            if (closeRequested) Close();
        }
    }

    private void Stage_Checked(object sender, RoutedEventArgs e)
    {
        if (result?.Coarse != null && Displayed is { } selected) ShowResults(selected);
    }

    private void ShowResults(FocusAnalysis analysis)
    {
        var scan = analysis.Scan;
        var chart = Chart.Plot;
        chart.Clear();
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
            c.RelativeDropText,
            Verdict = analysis.GetVerdict(c)
        }).ToArray();
        Status.Text = Format("Completed", scan.Rounds, scan.Points, scan.Frames, x[0], x[^1], scan.Step);
        Summary.Text = analysis.RecommendationText;
        Summary.Visibility = Visibility.Visible;
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (Displayed is not { } selected) return;
        bool csv = sender == CsvButton;
        string phase = selected.Scan.AutoRefine ? "Coarse_" : selected.Coarse != null ? "Fine_" : string.Empty;
        var dialog = new SaveFileDialog
        {
            Filter = csv ? "CSV (*.csv)|*.csv" : "PNG (*.png)|*.png",
            FileName = $"FocusAnalysis_{phase}{DateTime.Now:yyyyMMdd_HHmmss}"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (csv)
            {
                using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
                writer.WriteLine("Round,MotorTarget,MotorReadback,Variance,Tenengrad,Laplace,CalResol,ExposureMs,Gain,RoiX,RoiY,RoiWidth,RoiHeight");
                var scan = selected.Scan;
                var roi = scan.Roi;
                foreach (var p in selected.Samples)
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
