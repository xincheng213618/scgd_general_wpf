using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.Engine.Services.Devices.Spectrum.Local;

public partial class AdaptiveDarkProgressView : UserControl
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public AdaptiveDarkProgressView()
    {
        InitializeComponent();
        timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) =>
        {
            timer.IsEnabled = IsVisible;
            if (IsVisible) Refresh();
        };
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        (DataContext as DeviceSpectrum)?.AdaptiveDarkRun?.TogglePause();
        Refresh();
    }

    private void Refresh()
    {
        if (DataContext is not DeviceSpectrum { AdaptiveDarkRun: { } run }) return;
        var p = run.GetProgress();
        if (p.Total <= 0) return;
        PauseButton.Content = EngineLocalization.Get(p.PauseRequested ? "SpectrumAdaptiveDark_Resume" : "SpectrumAdaptiveDark_Pause");
        PauseButton.IsEnabled = p.CanPause;
        Progress.Maximum = p.Total;
        Progress.Value = p.Completed;
        double percent = p.Completed == p.Total ? 100 : Math.Min(99, Math.Round(100d * p.Completed / p.Total));
        PercentText.Text = $"{percent}%";
        StageText.Text = p.Stage switch
        {
            AdaptiveDarkStage.Restoring => EngineLocalization.Get("正在恢复光路…"),
            AdaptiveDarkStage.Saving => EngineLocalization.Get("正在保存暗表…"),
            _ when p.StopRequested => EngineLocalization.Get("正在停止自适应校零…"),
            _ when p.IsPaused => EngineLocalization.Format($"已暂停 · 已完成 {p.Completed}/{p.Total} 档"),
            _ when p.PauseRequested => EngineLocalization.Get("本档完成后暂停…"),
            AdaptiveDarkStage.Preparing => EngineLocalization.Format($"准备校零 · 共 {p.Total} 档"),
            _ => EngineLocalization.Format($"第 {p.Completed + 1}/{p.Total} 档 · {p.IntegrationTimeMs} ms")
        };
        TimeText.Text = p.StopRequested || p.Stage is AdaptiveDarkStage.Restoring or AdaptiveDarkStage.Saving
            ? EngineLocalization.Format($"已完成 {p.Completed}/{p.Total} 档")
            : EngineLocalization.Format($"预计剩余 {Duration(p.RemainingMs)} · 共约 {Duration(p.EstimatedTotalMs)}");
    }

    private static string Duration(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0 || milliseconds > TimeSpan.MaxValue.TotalMilliseconds - 1000) return "—";
        var time = TimeSpan.FromSeconds(Math.Ceiling(milliseconds / 1000));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes:00}:{time.Seconds:00}";
    }
}
