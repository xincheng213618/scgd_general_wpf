using LocalizedText = global::ColorVision.Engine.EngineLocalization;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using Microsoft.Win32;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.Spectrum.Local;

public partial class LocalSpectrumWindow : Window
{
    private readonly DeviceSpectrum device;
    private readonly DeviceConfigurationTarget configurationTarget;
    private readonly ViewSpectrum results;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? shutterCheck;
    private LocalSpectrumCapture? latest;
    private LocalSpectrumNode? node;
    private bool closed;
    private bool CanUseWindow => !closed && !device.IsDisposed;
    internal LocalSpectrumWindow(DeviceSpectrum device)
    {
        this.device = device;
        configurationTarget = device.CaptureConfigurationTarget();
        InitializeComponent();
        ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
        DataContext = device;
        results = new ViewSpectrum(device);
        ResultHost.Content = results;
        device.LocalResultAvailable += ResultAvailable;
        device.LocalCaptureFailed += CaptureFailed;
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        device.LocalResultAvailable -= ResultAvailable;
        device.LocalCaptureFailed -= CaptureFailed;
        node = null;
        try { results.Dispose(); }
        finally { base.OnClosed(e); }
    }

    internal void CloseForDeviceRetirement()
    {
        if (!closed) Close();
    }

    internal void AttachNode(LocalSpectrumNode? value)
    {
        node = value;
        ApplyNodeButton.Visibility = node == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SettingsScroll_Changed(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource == sender && device.IsAdaptiveDarkRunning && (e.ExtentHeightChange > 0 || e.ViewportHeightChange < 0))
            DarkPanel.BringIntoView();
    }

    private void ResultAvailable(LocalSpectrumCapture result, bool continuous)
    {
        if (!CanUseWindow) return;
        latest = result;
        ExportButton.IsEnabled = true;
        results.AddViewResultSpectrum(DeviceSpectrum.CreateLocalSpectrumView(result));
        Message.Text = LocalizedText.Format($"采集完成  {result.CapturedAt:HH:mm:ss}  积分 {result.IntegralTime:0.###} ms");
    }
    private void CaptureFailed(string error) => Dispatcher.BeginInvoke(() =>
    {
        if (CanUseWindow) Message.Text = error;
    });

    private async void Command_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseWindow || sender is not Button { Tag: string command }) return;
        if (command == "InitAutoDark" && device.AdaptiveDarkRun is { } run)
        {
            run.RequestStop();
            return;
        }
        if (shutterCheck != null && command != "Close")
        {
            Message.Text = LocalizedText.Get("正在检测快门方向，请先停止检测或等待检测完成。");
            return;
        }
        try
        {
            CancellationToken cancellation = lifetime.Token;
            Message.Text = command is "GetDataAutoStop" or "Close"
                ? LocalizedText.Get("正在停止，等待当前采集返回…") : LocalizedText.Get("正在执行…");
            MsgRecord record = device.RunLocalSpectrumCommand(command);
            MsgRecordState state = command == "InitAutoDark"
                ? await ScheduledDeviceJobHelper.GetTerminalCompletion(record).WaitAsync(cancellation)
                : await ScheduledDeviceJobHelper.WaitForTerminalStateAsync(record, TimeSpan.FromMinutes(20), cancellation);
            // Continuous startup only acknowledges the request. The first result or error owns the status.
            if (!CanUseWindow || (command == "GetDataAuto" && state == MsgRecordState.Success)) return;
            if (record.MsgReturn?.Data is AdaptiveDarkProgress progress)
            {
                Message.Text = DeviceSpectrum.AdaptiveDarkResultText(progress);
                return;
            }
            Message.Text = state == MsgRecordState.Success
                ? LocalizedText.Get(command switch
                {
                    "ShutterDoClose" => "遮光指令已完成。",
                    "ShutterDoOpen" => "通光指令已完成。",
                    _ => "操作完成"
                })
                : record.MsgReturn?.Message ?? LocalizedText.Get("操作失败");
        }
        catch (Exception ex) { if (CanUseWindow) Message.Text = ex.Message; }
    }

    private async void CheckShutter_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseWindow) return;
        if (shutterCheck != null)
        {
            shutterCheck.Cancel();
            CheckHeading.Text = LocalizedText.Get("正在停止检测…");
            CheckAdvice.Text = LocalizedText.Get("请等待当前操作和快门复位完成。");
            return;
        }

        ShutterCheckPanel.Visibility = Visibility.Collapsed;
        if (Validation.GetHasError(IntegrationTimeBox) || Validation.GetHasError(AverageCountBox))
        {
            Message.Text = LocalizedText.Get("请填写有效的积分时间和平均次数。");
            return;
        }
        if (!device.IsConfigurationTargetCurrent(configurationTarget))
        {
            Message.Text = LocalizedText.Get("光谱仪配置已更改，请重新打开本地光谱仪窗口。");
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        shutterCheck = stop;
        ConfigurationButtons.IsEnabled = false;
        CheckShutterButton.Content = LocalizedText.Get("停止检测");
        CheckReadings.Visibility = Visibility.Collapsed;
        CheckHeading.Text = LocalizedText.Get("准备检测快门方向…");
        CheckAdvice.Text = LocalizedText.Get("请保持光源常亮，检测期间不要切换 ND。");
        ShutterCheckPanel.Visibility = Visibility.Visible;
        CheckAdvice.BringIntoView();
        Message.Text = CheckAdvice.Text;
        try
        {
            var progress = new Progress<int>(step =>
            {
                if (!CanUseWindow || shutterCheck != stop || stop.IsCancellationRequested) return;
                string command = step == 1 ? "a" : "b";
                CheckHeading.Text = LocalizedText.Format($"快门检测  {step}/2  指令 {command}");
            });
            MsgRecord record = device.RunLocalShutterCheck(progress, stop.Token);
            // A stop request must wait for the worker's attempt to restore transmission.
            var state = await ScheduledDeviceJobHelper.WaitForTerminalStateAsync(record, Timeout.InfiniteTimeSpan, lifetime.Token);
            if (!CanUseWindow) return;
            if (state != MsgRecordState.Success || record.MsgReturn?.Data is not SpectrumShutterCheckResult result)
                throw new InvalidOperationException(record.MsgReturn?.Message ?? LocalizedText.Get("快门检测失败。"));
            if (!device.IsConfigurationTargetCurrent(configurationTarget) || device.DisplayConfig.ReverseLocalShutter != result.ReverseShutter)
                throw new InvalidOperationException(LocalizedText.Get("快门设置已更改，请重新检测。"));
            ShowShutterCheck(result);
        }
        catch (Exception ex)
        {
            if (!CanUseWindow) return;
            CheckHeading.Text = LocalizedText.Get("检测未完成");
            Message.Text = CheckAdvice.Text = ex.Message;
        }
        finally
        {
            shutterCheck = null;
            if (CanUseWindow)
            {
                ConfigurationButtons.IsEnabled = true;
                CheckShutterButton.Content = LocalizedText.Get("快门方向检测");
                CheckAdvice.BringIntoView();
            }
        }
    }

    private void ShowShutterCheck(SpectrumShutterCheckResult result)
    {
        bool known = result.RecommendedReverse.HasValue;
        CommandALabel.Text = known ? LocalizedText.Get(result.APeak < result.BPeak ? "a · 遮光" : "a · 通光") : "a";
        CommandBLabel.Text = known ? LocalizedText.Get(result.BPeak < result.APeak ? "b · 遮光" : "b · 通光") : "b";
        CommandAIp.Text = $"{result.APercentage:0.00}%";
        CommandBIp.Text = $"{result.BPercentage:0.00}%";
        CheckReadings.Visibility = Visibility.Visible;
        CheckHeading.Text = LocalizedText.Get(result.MatchesSetting switch
        {
            true => "快门方向正常",
            false => "快门方向与设置相反",
            _ => "无法判断快门方向"
        });
        CheckAdvice.Text = LocalizedText.Get(result.MatchesSetting switch
        {
            true => "遮光和通光方向与当前设置一致。",
            false => "请确认快门接线和光路，复测方向后重新校零。",
            _ when result.BothSaturated => "两次信号均饱和，请缩短积分时间后重试。",
            _ => "明暗差异不足，请确认光源常亮、快门动作正常，调整积分时间后重试。"
        });
        Message.Text = LocalizedText.Format($"快门检测  {DateTime.Now:HH:mm:ss}  原始 IP  a {CommandAIp.Text}  b {CommandBIp.Text}  积分 {result.IntegralTime:0.###} ms  平均 {result.NumberOfAverage} 次");
    }

    private void ApplyNode_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseWindow || node == null || !device.IsConfigurationTargetCurrent(configurationTarget)) return;
        node.IntegralTime = (float)device.DisplayConfig.IntTime;
        node.NumberOfAverage = device.DisplayConfig.AveNum;
        node.AutoIntegration = device.DisplayConfig.IsAutoIntTime;
        node.IsWithND = device.DisplayConfig.IsWithND;
        node.AutoInitDark = device.DisplayConfig.IsAutoDark;
        node.SelfAdaptionInitDark = device.DisplayConfig.IsShutter;
        node.Eqe = device.DisplayConfig.IsLuminousFluxMode;
        node.AFactor = device.DisplayConfig.Divisor;
        var inputs = device.DisplayConfig.ReadElectricalInputs();
        node.Voltage = (float)inputs.Voltage;
        node.Current = (float)inputs.CurrentMilliamps;
        Message.Text = LocalizedText.Get("参数已应用到节点，请保存流程。");
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseWindow) return;
        if (latest is not { } captured) { Message.Text = LocalizedText.Get("请先采集一条结果。"); return; }
        var dialog = new SaveFileDialog { Filter = "光谱结果 (*.json)|*.json", FileName = $"Spectrum-{captured.CapturedAt:yyyyMMdd-HHmmss}.json" };
        if (dialog.ShowDialog(this) != true || !CanUseWindow) return;
        try { File.WriteAllText(dialog.FileName, JsonConvert.SerializeObject(captured, Formatting.Indented)); Message.Text = LocalizedText.Get("结果已导出。"); }
        catch (Exception ex) { Message.Text = ex.Message; }
    }
}
