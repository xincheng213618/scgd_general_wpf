using Spectrum.Configs;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Spectrum;

public partial class MainWindow
{
    private CancellationTokenSource? shutterCheckCancellation;
    private Task? shutterCheckTask;
    private int checkedWheelPosition;

    private void InitializeShutterCheck()
    {
        void Watch(INotifyPropertyChanged source, string property = "") =>
            PropertyChangedEventManager.AddHandler(source, ShutterInputChanged, property);

        Watch(Manager, nameof(Manager.IsConnected));
        Watch(Manager, nameof(Manager.SerialNumber));
        Watch(Manager, nameof(Manager.IntTime));
        Watch(Manager, nameof(Manager.Average));
        Watch(Manager, nameof(Manager.ActiveCalibrationGroupName));
        Watch(Manager.GetDataConfig);
        Watch(Manager.FilterWheelController, nameof(FilterWheelController.IsConnected));
        Watch(Manager.FilterWheelController, nameof(FilterWheelController.CurrentPosition));
        Watch(Manager.ShutterController, nameof(ShutterController.IsConnected));
        Watch(Manager.ShutterController.Config);
        ResetShutterCheck();
    }

    private void ShutterInputChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShutterInputChanged(sender, e));
            return;
        }
        // The controller also notifies the UI on repeated reads of the same position.
        if (sender is FilterWheelController wheel && e.PropertyName == nameof(wheel.CurrentPosition)
            && checkedWheelPosition == wheel.CurrentPosition) return;
        ResetShutterCheck();
    }

    private bool CanCheckShutter => Manager.IsConnected && Manager.ShutterController.IsConnected;

    private bool ShutterBusy => Manager.IsBusy || continuousMeasurementTask is { IsCompleted: false };

    private void ResetShutterCheck()
    {
        if (disposed || windowLifetimeCancellation.IsCancellationRequested) return;
        if (shutterCheckCancellation != null)
        {
            StopShutterCheck();
            return;
        }

        checkedWheelPosition = Manager.FilterWheelController.CurrentPosition;
        ShutterReadings.Visibility = ShutterCheckHeading.Visibility = Visibility.Collapsed;
        CheckShutterButton.IsEnabled = CanCheckShutter;
        ShutterCheckAdvice.Text = DisplayText.Get(CanCheckShutter
            ? "检测时请保持光源常亮，不要切换滤色轮。" : "请连接光谱仪和快门后再检测。");
    }

    private void ReverseShutter_Click(object sender, RoutedEventArgs e)
    {
        var binding = ReverseShutterCheckBox.GetBindingExpression(CheckBox.IsCheckedProperty)!;
        if (shutterCheckCancellation != null || ShutterBusy)
        {
            binding.UpdateTarget();
            ShutterCheckAdvice.Text = DisplayText.Get("设备忙，请等待当前操作完成。");
            return;
        }
        binding.UpdateSource();
        if (CanCheckShutter)
            ShutterCheckAdvice.Text = DisplayText.Get("已切换反接设置，请复测并重新校零。");
    }

    private void StopShutterCheck()
    {
        CheckShutterButton.IsEnabled = false;
        ShutterCheckHeading.Text = DisplayText.Get("正在停止检测…");
        ShutterCheckAdvice.Text = DisplayText.Get("请等待当前操作和快门复位完成。");
        shutterCheckCancellation?.Cancel();
    }

    private async void CheckShutter_Click(object sender, RoutedEventArgs e)
    {
        if (shutterCheckCancellation != null)
        {
            StopShutterCheck();
            return;
        }
        ResetShutterCheck();
        if (disposed || !IsWindowActive(windowLifetimeCancellation.Token) || !CanCheckShutter) return;
        bool busy = ShutterBusy;
        if (busy || Validation.GetHasError(IntegrationTimeBox) || Validation.GetHasError(AverageCountBox))
        {
            ShutterCheckAdvice.Text = DisplayText.Get(busy
                ? "设备忙，请等待当前操作完成。" : "请填写有效的积分时间和平均次数。");
            return;
        }
        shutterCheckTask = RunShutterCheckAsync(windowLifetimeCancellation.Token);
        await shutterCheckTask;
        shutterCheckTask = null;
    }

    private void SetShutterCheckRunning(bool running)
    {
        SpectrometerConnectionControls.IsEnabled = CalibrationFileControls.IsEnabled = !running;
        MeasurementParameterControls.IsEnabled = MeasurementControls.IsEnabled = !running;
        ShutterConnectionControls.IsEnabled = ShutterActionControls.IsEnabled = !running;
        ReverseShutterCheckBox.IsEnabled = FilterWheelControls.IsEnabled = !running;
        CheckShutterButton.Content = DisplayText.Get(running ? "停止检测" : "快门方向检测");
        CheckShutterButton.IsEnabled = running || CanCheckShutter;
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task RunShutterCheckAsync(CancellationToken lifetime)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        shutterCheckCancellation = stop;
        SetShutterCheckRunning(true);
        ShutterCheckHeading.Visibility = Visibility.Visible;
        ShutterCheckHeading.Text = DisplayText.Get("准备检测快门方向…");
        ShutterCheckPanel.BringIntoView();
        try
        {
            var progress = new Progress<int>(step =>
            {
                if (shutterCheckCancellation != stop || stop.IsCancellationRequested) return;
                string command = step == 1 ? "a" : "b";
                ShutterCheckHeading.Text = DisplayText.Format($"快门检测  {step}/2  指令 {command}");
            });
            var result = await Manager.CheckShutterDirectionAsync(progress, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (!IsWindowActive(lifetime)) return;
            if (!CanCheckShutter || result.ReverseShutter != Manager.ShutterController.Config.ReverseShutter)
                throw new InvalidOperationException(DisplayText.Get("快门设置已更改，请重新检测。"));

            checkedWheelPosition = Manager.FilterWheelController.CurrentPosition;
            bool? reverse = result.RecommendedReverse;
            ShutterCommandA.Text = DisplayText.Get(reverse switch { true => "a · 通光", false => "a · 遮光", null => "a" });
            ShutterCommandB.Text = DisplayText.Get(reverse switch { true => "b · 遮光", false => "b · 通光", null => "b" });
            ShutterPeakA.Text = $"{result.APeak:0.##}  ({result.APercentage:0.00}%)";
            ShutterPeakB.Text = $"{result.BPeak:0.##}  ({result.BPercentage:0.00}%)";
            ShutterCheckTiming.Text = DisplayText.Format($"积分 {result.IntegralTime:0.###} ms · 平均 {result.NumberOfAverage} 次");
            ShutterReadings.Visibility = Visibility.Visible;
            ShutterCheckHeading.Text = DisplayText.Get(result.MatchesSetting switch
            {
                true => "快门方向与设置一致", false => "快门方向与设置相反", null => "无法判断快门方向"
            });
            ShutterCheckAdvice.Text = DisplayText.Get(reverse switch
            {
                null when result.BothSaturated => "两次信号均饱和，请缩短积分时间后重试。",
                null => "明暗差异不足，请确认光源常亮、快门动作正常，调整积分时间后重试。",
                true when result.ReverseShutter => "保持「反接」开启。",
                false when !result.ReverseShutter => "保持「反接」关闭。",
                true => "建议开启「反接」，复测后重新校零。",
                false => "建议关闭「反接」，复测后重新校零。"
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (!IsWindowActive(lifetime)) return;
            ShutterCheckHeading.Text = DisplayText.Get("检测已停止");
            ShutterCheckAdvice.Text = DisplayText.Get("请确认光路后重新检测。");
        }
        catch (Exception ex)
        {
            log.Warn("快门方向检测失败", ex);
            if (!IsWindowActive(lifetime)) return;
            ShutterCheckHeading.Text = DisplayText.Get("检测未完成");
            ShutterCheckAdvice.Text = DisplayText.Get(ex.Message);
        }
        finally
        {
            shutterCheckCancellation = null;
            if (IsWindowActive(lifetime))
            {
                SetShutterCheckRunning(false);
                ShutterCheckPanel.BringIntoView();
            }
        }
    }
}
