using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Startup;

/// <summary>Owns only the splash visuals and the interpolation clock on their dispatcher.</summary>
internal partial class StartupSurface : Grid
{
    private readonly DispatcherTimer _startupProgressTimer = new(DispatcherPriority.Normal);
    private double _startupProgressTarget;
    private double _startupProgressSoftCap;
    private bool _startupProgressCreepEnabled;

    internal StartupSurface(bool dark, string headline, string version)
    {
        // No implicit styles or unfrozen resources from the application's dispatcher.
        InheritanceBehavior = InheritanceBehavior.SkipToThemeNext;
        InitializeComponent();
        headlineText.Text = headline;
        labelVersion.Text = version;
        ApplyPalette(dark);
        _startupProgressTimer.Interval = TimeSpan.FromMilliseconds(100);
        _startupProgressTimer.Tick += StartupProgressTimer_Tick;
        Unloaded += (_, _) => _startupProgressTimer.Stop();
    }

    internal void ApplyPalette(bool dark)
    {
        startupScene.IsDark = dark;
        if (SystemParameters.HighContrast)
        {
            Resources["Startup.Surface"] = SystemColors.WindowBrush;
            Resources["Startup.Ink"] = Resources["Startup.Muted"] = Resources["Startup.Faint"] = SystemColors.WindowTextBrush;
            Resources["Startup.Border"] = Resources["Startup.Progress"] = SystemColors.HighlightBrush;
            Resources["Startup.Track"] = SystemColors.ControlBrush;
            return;
        }

        void Set(string key, string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            Resources[key] = brush;
        }
        Set("Startup.Surface", dark ? "#050A14" : "#F8FAFC");
        Set("Startup.Ink", dark ? "#EDF3FF" : "#101D33");
        Set("Startup.Muted", dark ? "#A5B6CC" : "#475A73");
        Set("Startup.Faint", dark ? "#8A9EB8" : "#5F7186");
        Set("Startup.Border", dark ? "#283445" : "#CDD8E3");
        Set("Startup.Track", dark ? "#243041" : "#D8E0E8");
        var progress = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        progress.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(dark ? "#68E6E8" : "#168E9E"), 0));
        progress.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(dark ? "#7CA9FF" : "#3E75CB"), 0.55));
        progress.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(dark ? "#B6A0FF" : "#8164B6"), 1));
        progress.Freeze();
        Resources["Startup.Progress"] = progress;
    }

    internal void SetStage(string stage)
    {
        if (startupStatusText.Text != stage) startupStatusText.Text = stage;
    }

    internal void UpdateProgress(double completed, double maximum, double runningWeight, bool running, string? stage)
    {
        if (stage != null) SetStage(stage);
        startupProgressBar.Maximum = maximum;
        _startupProgressTarget = Math.Clamp(completed, 0, maximum);
        _startupProgressCreepEnabled = running && _startupProgressTarget < maximum;
        _startupProgressSoftCap = _startupProgressCreepEnabled
            ? Math.Min(_startupProgressTarget + runningWeight * .88, maximum - .02)
            : _startupProgressTarget;
        if (!_startupProgressTimer.IsEnabled && startupProgressBar.Value < maximum)
            _startupProgressTimer.Start();
    }

    internal void Complete(double maximum, string stage)
    {
        SetStage(stage);
        _startupProgressTimer.Stop();
        startupProgressBar.Maximum = maximum;
        startupProgressBar.Value = maximum;
        _startupProgressTarget = _startupProgressSoftCap = maximum;
        _startupProgressCreepEnabled = false;
    }

    private void StartupProgressTimer_Tick(object? sender, EventArgs e)
    {
        // An estimate may have advanced past a concurrent short step's completed
        // weight. Keep the visible fill anchored and never rewind at stage boundaries.
        double target = Math.Max(_startupProgressTarget, startupProgressBar.Value);
        if (_startupProgressCreepEnabled && startupProgressBar.Value < _startupProgressSoftCap)
        {
            double remainingToSoftCap = _startupProgressSoftCap - startupProgressBar.Value;
            target = Math.Max(target, startupProgressBar.Value + Math.Max(remainingToSoftCap * 0.045, 0.01));
        }

        double delta = target - startupProgressBar.Value;
        if (Math.Abs(delta) < 0.005)
        {
            startupProgressBar.Value = target;
            if (!_startupProgressCreepEnabled && startupProgressBar.Value >= startupProgressBar.Maximum)
            {
                _startupProgressTimer.Stop();
            }
            return;
        }

        double step = Math.Max(Math.Abs(delta) * 0.35, 0.025);
        startupProgressBar.Value += Math.Sign(delta) * Math.Min(Math.Abs(delta), step);
    }
}
