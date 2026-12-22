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
        Watch(Manager, nameof(Manager.CalibrationGroupConfig));
        Watch(Manager.GetDataConfig);
        Watch(Manager.FilterWheelController, nameof(FilterWheelController.IsConnected));
        Watch(Manager.FilterWheelController, nameof(FilterWheelController.CurrentPosition));
        Watch(Manager.ShutterController, nameof(ShutterController.IsConnected));
        Watch(Manager.ShutterController, nameof(ShutterController.IsBusy));
        Watch(Manager.ShutterController.Config);
        RefreshShutterState();
        RefreshWheelTarget();
        ResetShutterCheck();
    }

    private void ShutterInputChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => ShutterInputChanged(sender, e));
            return;
        }
        if (disposed || windowLifetimeCancellation.IsCancellationRequested) return;
        if (sender is SpectrometerManager && e.PropertyName == nameof(Manager.CalibrationGroupConfig))
        {
            RefreshWheelTarget(calibrationChanged: true);
            return;
        }
        if (sender is ShutterController or ShutterConfig)
        {
            RefreshShutterState();
            // A direction check moves the shutter itself. Motion is not a change of inputs.
            if (e.PropertyName == nameof(ShutterController.IsBusy)) return;
        }
        if (sender is FilterWheelController wheel)
        {
            RefreshWheelTarget();
            if (e.PropertyName == nameof(wheel.CurrentPosition) && checkedWheelPosition == wheel.CurrentPosition) return;
        }
        ResetShutterCheck();
    }

    private void RefreshShutterState()
    {
        var shutter = Manager.ShutterController;
        ShutterState.Text = !shutter.IsConnected ? Properties.Resources.未连接
            : shutter.IsBusy ? DisplayText.Get("切换中…")
            : DisplayText.Get(shutter.IsTransmitting switch { true => "通光", false => "遮光", null => "未确认" });
    }

    private void RefreshWheelTarget(bool calibrationChanged = false)
    {
        var wheel = Manager.FilterWheelController;
        if (!wheel.IsConnected)
            WheelPicker.TargetPosition = -1;
        else if (wheel.CurrentPosition >= 0 && (WheelPicker.TargetPosition < 0 ||
            (calibrationChanged && Manager.CalibrationGroupConfig.ActiveGroup?.FilterWheelPosition == wheel.CurrentPosition)))
            WheelPicker.TargetPosition = wheel.CurrentPosition;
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
        ShutterCheckPanel.Visibility = ShutterReadings.Visibility = ShutterCheckHeading.Visibility = Visibility.Collapsed;
        ShutterCheckAdvice.Text = string.Empty;
    }

    private void ShutterMenu_Opened(object sender, RoutedEventArgs e)
    {
        CheckShutterMenuItem.IsEnabled = shutterCheckCancellation == null
            ? CanCheckShutter && !ShutterBusy
            : !shutterCheckCancellation.IsCancellationRequested;
    }

    private void StopShutterCheck()
    {
        StopShutterCheckButton.IsEnabled = CheckShutterMenuItem.IsEnabled = false;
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
        ShutterCheckPanel.Visibility = Visibility.Visible;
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
        MeasurementControls.IsEnabled = !running;
        ShutterConnectionControls.IsEnabled = ShutterActionControls.IsEnabled = !running;
        FilterWheelControls.IsEnabled = !running;
        StopShutterCheckButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        StopShutterCheckButton.IsEnabled = running;
        CheckShutterMenuItem.Header = DisplayText.Get(running ? "停止检测" : "快门方向检测");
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
            ShutterCheckAdvice.Text = result.MatchesSetting switch
            {
                null when result.BothSaturated => DisplayText.Get("两次信号均饱和，请缩短积分时间后重试。"),
                null => DisplayText.Get("明暗差异不足，请调整积分时间后重试。"),
                false => DisplayText.Get("请在快门设置中调整方向，复测后重新校零。"),
                true => string.Empty
            };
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
