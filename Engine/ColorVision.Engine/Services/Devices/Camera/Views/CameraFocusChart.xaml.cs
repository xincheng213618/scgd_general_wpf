using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using ScottPlot;
using ScottPlot.WPF;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Views;

public partial class CameraFocusChart : UserControl
{
    private enum ChartMode { None, Motor, AutoFocus, Video }

    public static readonly DependencyProperty MotorVidProperty = DependencyProperty.Register(
        nameof(MotorVid), typeof(double?), typeof(CameraFocusChart),
        new PropertyMetadata(null, (sender, _) => ((CameraFocusChart)sender).RefreshMotorReadout(openWhenEntering: true)));

    public double? MotorVid
    {
        get => (double?)GetValue(MotorVidProperty);
        set => SetValue(MotorVidProperty, value);
    }

    public static readonly DependencyProperty MotorPositionProperty = DependencyProperty.Register(
        nameof(MotorPosition), typeof(int?), typeof(CameraFocusChart),
        new PropertyMetadata(null, (sender, _) => ((CameraFocusChart)sender).RefreshMotorReadout(openWhenEntering: false)));

    public int? MotorPosition
    {
        get => (int?)GetValue(MotorPositionProperty);
        set => SetValue(MotorPositionProperty, value);
    }

    private const double VideoWindowSeconds = 30;
    private const double VideoSampleInterval = 0.2;
    private readonly List<KeyValuePair<int, double>> focusSamples = new();
    private readonly Queue<Coordinates> videoSamples = new();
    private readonly Stopwatch videoClock = new();
    private readonly DispatcherTimer redrawTimer;
    private WpfPlot? plot;
    private ChartMode mode;
    private ChartMode axisMode;
    private LocalAutoFocusResult? bestFocus;
    private MotorPreviewScore? motorScore;
    private bool focusRunning;
    private bool videoFocusEnabled;
    private double videoFps;
    private long videoDisplayedFrames;
    private double? videoScore;
    private double lastVideoSample;

    public CameraFocusChart()
    {
        InitializeComponent();
        redrawTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
        redrawTimer.Tick += (_, _) => { redrawTimer.Stop(); RenderChart(); };
        SizeChanged += (_, _) => MoveChart();
        Loaded += (_, _) =>
        {
            ThemeManager.Current.CurrentUIThemeChanged += ApplyTheme;
            ApplyTheme(ThemeManager.Current.CurrentUITheme);
            RenderChart();
        };
        Unloaded += (_, _) =>
        {
            redrawTimer.Stop();
            ThemeManager.Current.CurrentUIThemeChanged -= ApplyTheme;
        };
    }

    internal void BeginAutoFocus(string? evaluation = null)
    {
        Reset();
        mode = ChartMode.AutoFocus;
        focusRunning = true;
        ChartTitle.Text = CameraFocusCurve.Title(evaluation);
        ChartReadout.Text = EngineLocalization.Get("CameraFocusChart_Waiting");
        RefreshMotorReadout(openWhenEntering: false);
        SetOpen(true);
    }

    internal void AddAutoFocusSample(int position, double score)
    {
        if (mode != ChartMode.AutoFocus || !focusRunning || !double.IsFinite(score)) return;
        focusSamples.Add(new(position, score));
        ChartReadout.Text = FormatReadout("CameraFocusChart_Sample", position, score);
        ScheduleRedraw();
    }

    internal void CompleteAutoFocus(LocalAutoFocusResult result)
    {
        if (mode != ChartMode.AutoFocus || !focusRunning) return;
        focusRunning = false;
        bestFocus = result;
        ChartReadout.Text = CameraFocusCurve.CurveReadout(result, showReadback: true);
        SetBoundaryNotice(result.Boundary switch
        {
            FocusBoundary.Lower => FormatReadout("CameraFocusChart_LowerBoundary", result.Position),
            FocusBoundary.Upper => FormatReadout("CameraFocusChart_UpperBoundary", result.Position),
            _ => null
        });
        RefreshMotorReadout(openWhenEntering: false);
        ScheduleRedraw();
    }

    internal void EndAutoFocus(bool canceled)
    {
        if (mode != ChartMode.AutoFocus || !focusRunning) return;
        focusRunning = false;
        ChartReadout.Text = EngineLocalization.Get(canceled ? "CameraPanel_AutoFocusStopped" : "CameraFocusChart_Failed");
    }

    internal void ClearFrameFocus()
    {
        if (mode == ChartMode.AutoFocus && !focusRunning) Reset();
        else if (mode == ChartMode.Motor && motorScore.HasValue) motorScore = null;
        else return;
        RefreshMotorReadout(openWhenEntering: false);
    }

    internal void ShowMotorScore(MotorPreviewScore score)
    {
        if (mode is ChartMode.AutoFocus or ChartMode.Video || MotorPosition != score.Position) return;
        motorScore = score;
        RefreshMotorReadout(openWhenEntering: true);
        if (ChartPanel.Visibility != Visibility.Visible) SetOpen(true);
    }

    internal void BeginVideo(bool calculateFocus, bool resumeAfterFocus = false)
    {
        // Automatic preview recovery immediately replaces the completed focus plot.
        string? notice = resumeAfterFocus && mode == ChartMode.AutoFocus ? BoundaryReadout.Text : null;
        bool open = string.IsNullOrEmpty(notice) || ChartPanel.Visibility == Visibility.Visible;
        Reset();
        mode = ChartMode.Video;
        SetBoundaryNotice(notice);
        videoClock.Start();
        ChartTitle.Text = EngineLocalization.Get("CameraFocusChart_Video");
        ChartReadout.TextWrapping = TextWrapping.NoWrap;
        ChartReadout.TextTrimming = TextTrimming.CharacterEllipsis;
        ResetVideoSamples(calculateFocus);
        SetOpen(open);
    }

    internal void UpdateVideoDisplayMetrics(double fps, long displayedFrames)
    {
        if (mode != ChartMode.Video || (videoFps == fps && videoDisplayedFrames == displayedFrames)) return;
        videoFps = fps;
        videoDisplayedFrames = displayedFrames;
        UpdateVideoReadout();
    }

    internal void UpdateVideoCrossGuideStatus(string? status)
    {
        if (mode == ChartMode.Video) SetDetailReadout(status);
    }

    private void RefreshMotorReadout(bool openWhenEntering)
    {
        if (mode == ChartMode.Video) return;
        string? currentVid = MotorVid is double vid && double.IsFinite(vid)
            ? MotorPosition is int position
                ? FormatReadout("CameraFocusChart_CurrentPositionAndVid", position, vid)
                : FormatReadout("CameraFocusChart_CurrentVid", vid)
            : null;
        if (mode == ChartMode.AutoFocus)
        {
            SetDetailReadout(bestFocus?.VidPosition is double bestVid && bestVid == MotorVid
                && (MotorPosition == null || bestFocus.ResultPosition == MotorPosition) ? null : currentVid);
            return;
        }

        if (motorScore?.Position != MotorPosition) motorScore = null;
        if (currentVid == null && !motorScore.HasValue)
        {
            if (mode == ChartMode.Motor) Reset();
            return;
        }

        bool entering = mode != ChartMode.Motor;
        mode = ChartMode.Motor;
        PlotHost.Visibility = Visibility.Collapsed;
        ShowChartButton.Content = motorScore.HasValue ? EngineLocalization.Get("CameraFocusChart_Score") : "VID";
        ChartTitle.Text = motorScore is { } reading
            ? $"{reading.Evaluation} · {EngineLocalization.Get("CameraFocusChart_Score")} {reading.Score:G6}"
            : EngineLocalization.Get("CameraFocusChart_Position");
        ChartReadout.Text = currentVid ?? $"{EngineLocalization.Get("CameraFocusChart_Position")} {MotorPosition}";
        if (entering) SetOpen(openWhenEntering);
    }

    private void SetBoundaryNotice(string? text)
    {
        BoundaryReadout.Text = text ?? string.Empty;
        BoundaryNotice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetDetailReadout(string? text)
    {
        ChartDetailReadout.Text = text ?? string.Empty;
        ChartDetailReadout.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        UpdatePanelHeight();
    }

    internal void ResetVideoSamples(bool calculateFocus)
    {
        if (mode != ChartMode.Video) return;
        videoFocusEnabled = calculateFocus;
        PlotHost.Visibility = calculateFocus ? Visibility.Visible : Visibility.Collapsed;
        UpdatePanelHeight();
        videoSamples.Clear();
        lastVideoSample = double.NegativeInfinity;
        videoScore = null;
        UpdateVideoReadout();
        ScheduleRedraw();
    }

    internal void AddVideoSample(double score)
    {
        if (mode != ChartMode.Video || !videoFocusEnabled || !double.IsFinite(score)) return;
        double elapsed = videoClock.Elapsed.TotalSeconds;
        if (elapsed - lastVideoSample < VideoSampleInterval) return;
        lastVideoSample = elapsed;
        videoSamples.Enqueue(new Coordinates(elapsed, score));
        while (videoSamples.Peek().X < elapsed - VideoWindowSeconds) videoSamples.Dequeue();
        videoScore = score;
        UpdateVideoReadout();
        ScheduleRedraw();
    }

    private void UpdateVideoReadout()
    {
        string score = videoScore?.ToString("G6", CultureInfo.CurrentCulture) ?? "—";
        ChartReadout.Text = FormatReadout("CameraFocusChart_VideoReadout", videoFps, videoDisplayedFrames, score);
        ChartReadout.SetCurrentValue(ToolTipProperty, videoFocusEnabled ? ChartReadout.Text
            : ChartReadout.Text + Environment.NewLine + EngineLocalization.Get("CameraFocusChart_EnableCalculation"));
    }

    internal void EndVideo()
    {
        if (mode != ChartMode.Video) return;
        Reset();
        RefreshMotorReadout(openWhenEntering: false);
    }

    internal void Reset()
    {
        mode = ChartMode.None;
        ChartOffset.X = 0;
        ChartOffset.Y = 0;
        focusRunning = false;
        bestFocus = null;
        motorScore = null;
        focusSamples.Clear();
        videoSamples.Clear();
        videoClock.Reset();
        SetOpen(false);
        PlotHost.Visibility = Visibility.Visible;
        videoFps = 0;
        videoDisplayedFrames = 0;
        videoScore = null;
        ChartReadout.TextWrapping = TextWrapping.Wrap;
        ChartReadout.TextTrimming = TextTrimming.None;
        ChartReadout.GetBindingExpression(ToolTipProperty)?.UpdateTarget();
        SetBoundaryNotice(null);
        SetDetailReadout(null);
        plot?.Plot.Clear();
    }

    private void ShowChart_Click(object sender, RoutedEventArgs e) => SetOpen(true);
    private void CloseChart_Click(object sender, RoutedEventArgs e) => SetOpen(false);

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == MaxWidthProperty || e.Property == MaxHeightProperty)
        {
            if (mode == ChartMode.AutoFocus && ChartPanel.Visibility == Visibility.Visible) SizeAutoFocusChart();
            MoveChart();
        }
    }

    private void ChartDragHandle_DragDelta(object sender, DragDeltaEventArgs e) => MoveChart(e.HorizontalChange, e.VerticalChange);

    private void MoveChart(double horizontalChange = 0, double verticalChange = 0)
    {
        if (mode == ChartMode.None || ChartPanel.Visibility != Visibility.Visible) return;

        // The preview layer excludes the image toolbars.
        ChartOffset.X = Math.Clamp(ChartOffset.X + horizontalChange, -Math.Max(0, MaxWidth - ActualWidth), 0);
        ChartOffset.Y = Math.Clamp(ChartOffset.Y + verticalChange, 0, Math.Max(0, MaxHeight - ActualHeight));
    }

    private static string FormatReadout(string key, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get(key), values);

    private void SetOpen(bool open)
    {
        redrawTimer.Stop();
        if (!open) ChartDragHandle.CancelDrag();
        Width = open ? mode switch { ChartMode.Video => 320, ChartMode.Motor => 260, _ => double.NaN } : double.NaN;
        ChartPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ChartDragHandle.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        UpdatePanelHeight();
        if (mode != ChartMode.Motor) ShowChartButton.Content = EngineLocalization.Get("CameraFocusChart_Show");
        ShowChartButton.Visibility = !open && mode != ChartMode.None ? Visibility.Visible : Visibility.Collapsed;
        if (open) RenderChart();
    }

    private void SizeAutoFocusChart()
    {
        Width = double.IsFinite(MaxWidth) ? Math.Clamp(MaxWidth * 0.52, 316, 480) : 376;
        double height = double.IsFinite(MaxHeight) ? Math.Clamp(MaxHeight * 0.55, 180, 280) : 226;
        Height = height + (BoundaryNotice.Visibility == Visibility.Visible ? 22 : 0)
            + (ChartDetailReadout.Visibility == Visibility.Visible ? 18 : 0) + (bestFocus?.Verification != null ? 18 : 0);
    }

    private void UpdatePanelHeight()
    {
        if (mode == ChartMode.AutoFocus && ChartPanel.Visibility == Visibility.Visible)
        {
            SizeAutoFocusChart();
            return;
        }
        double noticeHeight = BoundaryNotice.Visibility == Visibility.Visible ? 24 : 0;
        Height = ChartPanel.Visibility == Visibility.Visible ? mode switch
        {
            ChartMode.Video when videoFocusEnabled => noticeHeight + (ChartDetailReadout.Visibility == Visibility.Visible ? 240 : 204),
            _ => double.NaN
        } : double.NaN;
    }

    private void ScheduleRedraw()
    {
        if (ChartPanel.Visibility == Visibility.Visible && PlotHost.Visibility == Visibility.Visible && !redrawTimer.IsEnabled)
            redrawTimer.Start();
    }

    private void RenderChart()
    {
        if (ChartPanel.Visibility != Visibility.Visible || PlotHost.Visibility != Visibility.Visible) return;
        if (plot == null)
        {
            plot = new WpfPlot();
            PlotHost.Content = plot;
            SpectrumPlotStyle.ApplyTheme(plot.Plot, ThemeManager.Current.CurrentUITheme == Theme.Dark);
        }

        Plot chart = plot.Plot;
        if (axisMode != mode)
        {
            axisMode = mode;
            CameraFocusCurve.ConfigureAxes(chart, video: mode == ChartMode.Video);
        }

        chart.Clear();
        Coordinates[] samples = mode == ChartMode.Video
            ? videoSamples.ToArray()
            : CameraFocusCurve.ResultSamples(focusSamples, bestFocus).OrderBy(sample => sample.Key)
                .Select(sample => new Coordinates(sample.Key, sample.Value)).ToArray();
        CameraFocusCurve.AddSamples(chart, samples, showMarkers: mode == ChartMode.AutoFocus, bestFocus);
        if (mode == ChartMode.Video && samples.Length != 0)
        {
            double latest = samples[^1].X;
            chart.Axes.SetLimitsX(Math.Max(0, latest - VideoWindowSeconds), Math.Max(5, latest));
        }
        plot.Refresh();
    }

    private void ApplyTheme(Theme theme)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => ApplyTheme(theme)); return; }
        if (plot == null) return;
        SpectrumPlotStyle.ApplyTheme(plot.Plot, theme == Theme.Dark);
        plot.Refresh();
    }
}
