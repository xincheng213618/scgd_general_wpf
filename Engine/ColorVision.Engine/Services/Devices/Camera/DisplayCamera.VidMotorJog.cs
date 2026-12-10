using cvColorVision;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ColorVision.Engine.Services.Devices.Camera;

public partial class DisplayCamera
{
    // Keep short clicks as single steps. The first command for a held button is continuous.
    private static readonly TimeSpan VidJogHoldDelay = TimeSpan.FromMilliseconds(350);
    private VidJogPress? _vidJogPress;
    private VidJogPress? _activeVidJog;
    private bool _readingVidMotorSpeed;
    private long _vidMotorSpeedGeneration;

    private sealed class VidJogPress(Button button, Window? window)
    {
        public Button Button { get; } = button;
        public Window? Window { get; } = window;
        public CancellationTokenSource Stop { get; } = new();
        public bool Started { get; set; }
        public long LatestSpeed = long.MinValue;
        public int SpeedUpdateQueued;
    }

    private bool ShowsVidJogPanel => !IsDisposed && IsVisible && !_isOpeningLocalVideo && _sharedVideoActive
        && DisplayCameraConfig.IsLocalVideoOpen && Device.CameraBackend.LocalOwned
        && (Device.PhyCamera?.Config.MotorConfig ?? Device.Config.MotorConfig) is { IsUseMotor: true, eFOCUSCOMMUN: FOCUS_COMMUN.VID_SERIAL };

    private bool CanHoldVidJog => ShowsVidJogPanel && Device.LocalCameraSession.MotorPowerEnabled == true;

    private void InitializeVidMotorJog()
    {
        Capture.JogLeftButton.PreviewMouseLeftButtonDown += JogButton_PreviewMouseLeftButtonDown;
        Capture.JogRightButton.PreviewMouseLeftButtonDown += JogButton_PreviewMouseLeftButtonDown;
        Preview.VidJogSpeedBox.LostKeyboardFocus += (_, _) => CommitVidJogSpeed();
        Preview.VidJogSpeedBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitVidJogSpeed();
            e.Handled = true;
        };
        Unloaded += (_, _) => EndVidJog();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) EndVidJog();
            RefreshPanelState();
        };
    }

    private async void JogButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button button || !CanHoldVidJog || _vidJogPress != null
            || _panelOperation != null || Device.CameraBackend.IsCommandRunning || !CaptureMouse())
            return;

        e.Handled = true;
        // The arrows are disabled by panel operation tracking. Capture on the card so mouse-up still reaches us.
        var press = new VidJogPress(button, Window.GetWindow(this));
        _vidJogPress = press;
        if (press.Window is { } window)
        {
            window.Deactivated += VidJogWindow_Deactivated;
            window.PreviewKeyDown += VidJogWindow_PreviewKeyDown;
        }

        try { await Task.Delay(VidJogHoldDelay, press.Stop.Token); }
        catch (OperationCanceledException) { return; }

        if (!ReferenceEquals(_vidJogPress, press)) return;
        if (!CanHoldVidJog || !IsMouseCaptured || Mouse.LeftButton != MouseButtonState.Pressed
            || _panelOperation != null || Device.CameraBackend.IsCommandRunning)
        {
            StopVidJogPress();
            return;
        }

        if (!CommitVidJogSpeed())
        {
            StopVidJogPress();
            return;
        }

        press.Started = true;
        _activeVidJog = press;
        ClearVidMotorSpeed();
        TrackPanelOperation(Device.JogVidMotorLocally(StopSharedVideoPreview, ReferenceEquals(button, Capture.JogRightButton),
            DisplayCameraConfig.VidJogSpeed, press.Stop.Token, speed => QueueVidMotorSpeed(press, speed)));
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (_vidJogPress is not { } press) return;
        e.Handled = true;
        bool click = !press.Started && CanHoldVidJog && new Rect(press.Button.RenderSize).Contains(e.GetPosition(press.Button));
        StopVidJogPress();
        if (click) JogMotor(press.Button);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (_vidJogPress is { } press && !new Rect(press.Button.RenderSize).Contains(e.GetPosition(press.Button)))
            StopVidJogPress();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (ReferenceEquals(e.OriginalSource, this)) StopVidJogPress();
    }

    private void VidJogWindow_Deactivated(object? sender, EventArgs e) => StopVidJogPress();

    private void VidJogWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        StopVidJogPress();
    }

    private void RefreshVidJogPanel(bool busy)
    {
        bool visible = ShowsVidJogPanel;
        Preview.VidJogPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Preview.VidJogSpeedBox.IsEnabled = !busy && Device.CanConfigure;
        if (!visible || (busy && _activeVidJog == null)) ClearVidMotorSpeed();
    }

    private bool CommitVidJogSpeed()
    {
        var box = Preview.VidJogSpeedBox;
        if (IsDisposed || !box.IsEnabled || !Device.CanConfigure) return true;
        if (!int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int speed) || speed <= 0)
        {
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            HandyControl.Controls.Growl.Warning(EngineLocalization.Get("CameraPanel_VidJogSpeedHint"));
            return false;
        }

        if (DisplayCameraConfig.VidJogSpeed != speed)
        {
            DisplayCameraConfig.VidJogSpeed = speed;
            SaveDisplayConfig();
        }
        return true;
    }

    private async Task RefreshIdleVidMotorSpeedAsync()
    {
        if (_readingVidMotorSpeed || !CanReadIdleVidMotorSpeed) return;
        _readingVidMotorSpeed = true;
        long generation = _vidMotorSpeedGeneration;
        try
        {
            int? speed = await Task.Run(() => Device.LocalCameraSession.TryReadVidJogSpeed(StopSharedVideoPreview));
            if (generation == _vidMotorSpeedGeneration && CanReadIdleVidMotorSpeed) SetVidMotorSpeed(speed);
        }
        catch (Exception ex)
        {
            if (generation == _vidMotorSpeedGeneration && CanReadIdleVidMotorSpeed) SetVidMotorSpeed(null);
            logger.Debug("读取本地 VID 电机速度失败。", ex);
        }
        finally { _readingVidMotorSpeed = false; }
    }

    private bool CanReadIdleVidMotorSpeed => ShowsVidJogPanel && _activeVidJog == null && _panelOperation == null
        && !Device.CameraBackend.IsCommandRunning;

    private void QueueVidMotorSpeed(VidJogPress press, int? speed)
    {
        Interlocked.Exchange(ref press.LatestSpeed, speed ?? long.MinValue);
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref press.SpeedUpdateQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref press.SpeedUpdateQueued, 0);
            if (!ReferenceEquals(_activeVidJog, press) || !ShowsVidJogPanel) return;
            long value = Interlocked.Read(ref press.LatestSpeed);
            SetVidMotorSpeed(value == long.MinValue ? null : (int)value);
        });
    }

    private void SetVidMotorSpeed(int? speed)
    {
        string text = speed?.ToString("N0", CultureInfo.CurrentCulture) ?? "—";
        if (Preview.VidActualSpeedText.Text != text) Preview.VidActualSpeedText.Text = text;
    }

    private void ClearVidMotorSpeed()
    {
        _vidMotorSpeedGeneration++;
        SetVidMotorSpeed(null);
    }

    private void EndVidJog()
    {
        StopVidJogPress();
        _activeVidJog = null;
        ClearVidMotorSpeed();
    }

    private void StopVidJogPress()
    {
        if (_vidJogPress is not { } press) return;
        _vidJogPress = null;
        if (press.Window is { } window)
        {
            window.Deactivated -= VidJogWindow_Deactivated;
            window.PreviewKeyDown -= VidJogWindow_PreviewKeyDown;
        }
        press.Stop.Cancel();
        press.Stop.Dispose();
        if (IsMouseCaptured) ReleaseMouseCapture();
    }
}
