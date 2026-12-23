using OpenCvSharp;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.FrameDifferenceDemo;

public partial class MainWindow : System.Windows.Window
{
    private readonly LinearGradientBrush _mono = new(Colors.Black, Colors.White, 0);
    private volatile DifferenceSettings _settings = new(DifferenceMode.Rolling, 4, 6, 3, true, 0);
    private volatile bool _raining = true;
    private CancellationTokenSource? _session;
    private readonly SemaphoreSlim _cameraSlot = new(1, 1);
    private readonly DispatcherTimer _openingTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Stopwatch _openingTime = new();
    private int _device;
    private int _requestWidth = 3840;
    private bool _cameraActive;
    private string? _message;

    [STAThread]
    public static void Main()
    {
        // The fallback only needs CPU frames. Avoid initializing a hardware transform
        // chain on first open, without overriding an explicit OpenCV preference.
        const string transforms = "OPENCV_VIDEOIO_MSMF_ENABLE_HW_TRANSFORMS";
        if (Environment.GetEnvironmentVariable(transforms) == null)
            Environment.SetEnvironmentVariable(transforms, "0");
        new Application().Run(new MainWindow());
    }

    public MainWindow()
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 32);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 32);
        Loaded += (_, _) => StartPreview(false);
        _openingTimer.Tick += (_, _) =>
        {
            Stats.Text = $"已等待 {_openingTime.Elapsed.TotalSeconds:0.0} 秒";
            if (_openingTime.Elapsed.TotalSeconds >= 12)
                StartPreview(false, "摄像头未在 12 秒内返回首帧。请检查设备占用情况，或选择「设备默认」重试。");
        };
        Closed += (_, _) =>
        {
            _openingTimer.Stop();
            _session?.Cancel();
        };
    }

    private void ToggleCamera(object sender, RoutedEventArgs e) => StartPreview(!_cameraActive);

    private void ChooseResolution(object sender, RoutedEventArgs e)
    {
        Resolution.ContextMenu.PlacementTarget = Resolution;
        Resolution.ContextMenu.Placement = PlacementMode.Bottom;
        Resolution.ContextMenu.IsOpen = true;
    }

    private void SetResolution(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not MenuItem { Tag: string value } || !int.TryParse(value, out _requestWidth)) return;
        Resolution.Content = _requestWidth switch { 3840 => "4K  ▾", 1920 => "1080p  ▾", 1280 => "720p  ▾", _ => "设备默认  ▾" };
    }

    private void ChangeDevice(object sender, RoutedEventArgs e)
    {
        _device = Math.Clamp(_device + (sender == Previous ? -1 : 1), 0, 9);
        Device.Text = _device.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Previous.IsEnabled = _device > 0;
        Next.IsEnabled = _device < 9;
    }

    private void ToggleRain(object sender, RoutedEventArgs e)
    {
        _raining = !_raining;
        Rain.Content = _raining ? "停止落雨" : "开始落雨";
        ShowHint();
    }

    private void Restore(object sender, RoutedEventArgs e)
    {
        Gap.Value = 4;
        Gain.Value = 6;
        Threshold.Value = 3;
        Heatmap.IsChecked = true;
        UpdateSettings(sender, e);
    }

    private void RelockReference(object sender, RoutedEventArgs e)
    {
        _settings = _settings with { ReferenceId = _settings.ReferenceId + 1 };
        ResultTitle.Text = "正在锁定新参考帧…";
    }

    private void UpdateSettings(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        DifferenceMode mode = Off.IsChecked == true ? DifferenceMode.Off
            : Fixed.IsChecked == true ? DifferenceMode.Fixed : DifferenceMode.Rolling;
        int id = _settings.ReferenceId + (mode != _settings.Mode ? 1 : 0);
        _settings = new(mode, (int)Gap.Value, (int)Gain.Value, (int)Threshold.Value, Heatmap.IsChecked == true, id);
        GapValue.Text = $"{_settings.Gap} 帧";
        GainValue.Text = $"{_settings.Gain} ×";
        ThresholdValue.Text = $"{_settings.Threshold} / 255";
        bool on = mode != DifferenceMode.Off;
        RightColumn.Width = new GridLength(on ? 1 : 0, GridUnitType.Star);
        SourcePanel.Margin = new Thickness(0, 0, on ? 8 : 0, 0);
        ResultPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) Result.Source = null;
        Relock.Visibility = mode == DifferenceMode.Fixed ? Visibility.Visible : Visibility.Collapsed;
        Adjustments.IsEnabled = Heatmap.IsEnabled = on;
        Adjustments.Opacity = on ? 1 : 0.38;
        GapPanel.IsEnabled = mode == DifferenceMode.Rolling;
        GapPanel.Opacity = mode == DifferenceMode.Fixed ? 0.38 : 1;
        Legend.Background = _settings.Heatmap ? Ramp : _mono;
        ShowHint();
    }

    private void ShowHint()
    {
        Hint.Text = _message ?? (_settings.Mode switch
        {
            DifferenceMode.Off => "差分已关闭。选择「帧间差分」观察运动，或选「固定参考帧」观察持续变化。",
            DifferenceMode.Fixed => "进入此模式时锁定一帧，此后始终与它比较。点击「重设参考帧」可重新锁定。",
            _ when _cameraActive => "试着挥手再停下。若背景仍有亮点，可调高噪声阈值。间隔按处理到的帧计算。",
            _ when _raining => "观察右侧消失的荷叶。点击「停止落雨」，等水波散去，差分画面就会变黑。",
            _ => "已停止落雨。等画面静止后，点击「开始落雨」重新观察波纹。"
        });
    }

    private async void StartPreview(bool useCamera, string? message = null)
    {
        _session?.Cancel();
        using CancellationTokenSource session = new();
        _session = session;
        _cameraActive = useCamera;
        _message = message;
        _raining = true;
        Original.Source = Result.Source = null;
        Rain.Visibility = useCamera ? Visibility.Collapsed : Visibility.Visible;
        Rain.Content = "停止落雨";
        Previous.IsEnabled = !useCamera && _device > 0;
        Next.IsEnabled = !useCamera && _device < 9;
        Resolution.IsEnabled = !useCamera;
        Camera.Content = useCamera ? "取消打开" : "打开摄像头";
        SourceTitle.Text = useCamera ? $"原始画面 · 摄像头 {_device}" : "原始画面 · 水面演示";
        Stats.Text = "正在准备…";
        Opening.Visibility = useCamera ? Visibility.Visible : Visibility.Collapsed;
        _openingTimer.Stop();
        if (useCamera)
        {
            OpeningStage.Text = _cameraSlot.CurrentCount == 0 ? "正在等待上次连接释放…" : "正在连接摄像头…";
            _openingTime.Restart();
            _openingTimer.Start();
        }
        if (useCamera) Off.IsChecked = true;
        else Rolling.IsChecked = true;
        UpdateSettings(this, new RoutedEventArgs());
        int? index = useCamera ? _device : null;
        int width = _requestWidth;
        try
        {
            // A cancelled native open may still be unwinding. Don't race it for the camera.
            if (useCamera) await _cameraSlot.WaitAsync(session.Token);
            try { await Task.Run(() => RunStream(index, width, session.Token), session.Token); }
            finally { if (useCamera) _cameraSlot.Release(); }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (Exception ex) when (!session.IsCancellationRequested)
        {
            if (useCamera)
                StartPreview(false, $"摄像头 {_device} 无法读取，已返回演示。请检查相机权限、占用情况，或切换编号再试。");
            else
                Hint.Text = $"无法启动演示 · {ex.GetBaseException().Message}";
        }
        catch (Exception) when (session.IsCancellationRequested) { }
        finally
        {
            if (_session == session) _session = null;
        }
    }

    private async Task RunStream(int? device, int requestedWidth, CancellationToken token)
    {
        using RainScene? scene = device == null ? new RainScene() : null;
        using Mat input = new(), output = new(), sourcePreview = new(), resultPreview = new();
        using VideoCapture? capture = device is int index ? OpenCamera(index, requestedWidth, input, token) : null;
        bool firstFrameReady = capture != null;
        using FrameDifference difference = new();
        Stopwatch clock = Stopwatch.StartNew();
        int count = 0;
        double fps = 0;
        while (!token.IsCancellationRequested)
        {
            long start = Stopwatch.GetTimestamp();
            if (scene != null) scene.Render(input, _raining);
            else if (firstFrameReady) firstFrameReady = false;
            else if (!ReadColorFrame(capture!, input))
                throw new InvalidOperationException("无法读取彩色视频帧。");

            DifferenceSettings settings = _settings;
            bool ready = difference.Render(input, output, settings);
            // Reduce only the WPF display copies. History and differences use the full capture.
            int previewWidth = settings.Mode == DifferenceMode.Off ? 1920 : 1280;
            Mat original = PrepareDisplay(input, sourcePreview, previewWidth);
            Mat? result = settings.Mode == DifferenceMode.Off ? null : PrepareDisplay(output, resultPreview, previewWidth);
            count++;
            if (clock.Elapsed.TotalSeconds >= 1)
            {
                fps = count / clock.Elapsed.TotalSeconds;
                count = 0;
                clock.Restart();
            }

            // Wait for the UI to copy this pair before reusing either buffer.
            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || settings != _settings) return;
                Display(Original, original);
                if (_openingTimer.IsEnabled)
                {
                    _openingTimer.Stop();
                    _openingTime.Stop();
                    Opening.Visibility = Visibility.Collapsed;
                    Camera.Content = "关闭摄像头";
                }
                if (result != null)
                {
                    Display(Result, result);
                    ResultTitle.Text = !ready ? "正在准备参考帧…" : settings.Mode == DifferenceMode.Fixed
                        ? "差分画面 · 已锁定参考帧" : $"差分画面 · 相隔 {settings.Gap} 帧";
                }
                string timing = device != null ? $"    首帧 {_openingTime.Elapsed.TotalSeconds:0.00} 秒" : "";
                string rate = fps > 0 ? $"    {fps:0.0} FPS" : "";
                Stats.Text = $"{input.Cols} × {input.Rows}{rate}{timing}";
            }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);

            if (scene != null)
            {
                double remaining = 1000.0 / 30 - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining), token).ConfigureAwait(false);
            }
        }
    }

    private static Mat PrepareDisplay(Mat frame, Mat preview, int width)
    {
        if (frame.Cols <= width) return frame;
        double scale = (double)width / frame.Cols;
        Cv2.Resize(frame, preview, default, scale, scale, InterpolationFlags.Area);
        return preview;
    }

    private static bool ReadColorFrame(VideoCapture camera, Mat frame)
        => camera.Read(frame) && !frame.Empty() && frame.Type() == MatType.CV_8UC3;

    private VideoCapture OpenCamera(int index, int width, Mat first, CancellationToken token)
    {
        int[] size = width == 0 ? [] : [(int)VideoCaptureProperties.FrameWidth, width, (int)VideoCaptureProperties.FrameHeight, width * 9 / 16];
        // Setting FOURCC and size after Open restarts the BRIO stream twice.
        // If the MJPG request fails, retain the resolution and let the driver select the codec.
        if (width != 0 && TryOpen(VideoCaptureAPIs.DSHOW, [.. size, (int)VideoCaptureProperties.FourCC,
                VideoWriter.FourCC("MJPG")], "DirectShow · MJPG") is { } mjpg)
            return mjpg;
        return TryOpen(VideoCaptureAPIs.DSHOW, size, "DirectShow")
            ?? TryOpen(VideoCaptureAPIs.MSMF, size, "Media Foundation")
            ?? throw new InvalidOperationException("无法打开摄像头。");

        VideoCapture? TryOpen(VideoCaptureAPIs api, int[] parameters, string backend)
        {
            token.ThrowIfCancellationRequested();
            ShowStage($"正在连接摄像头 · {backend}");
            VideoCapture? capture = null;
            try
            {
                capture = parameters.Length == 0 ? new VideoCapture(index, api) : new VideoCapture(index, api, parameters);
                if (!capture.IsOpened()) return null;
                token.ThrowIfCancellationRequested();
                ShowStage($"正在等待首帧 · {backend}");
                if (!ReadColorFrame(capture, first)) return null;
                token.ThrowIfCancellationRequested();
                VideoCapture opened = capture;
                capture = null;
                return opened;
            }
            catch (OpenCVException) { return null; }
            finally { capture?.Dispose(); }
        }

        void ShowStage(string stage) => Dispatcher.InvokeAsync(() =>
        {
            if (!token.IsCancellationRequested && _openingTimer.IsEnabled) OpeningStage.Text = stage;
        }, DispatcherPriority.Normal, token);
    }

    private static void Display(System.Windows.Controls.Image image, Mat frame)
    {
        if (image.Source is not WriteableBitmap bitmap || bitmap.PixelWidth != frame.Cols || bitmap.PixelHeight != frame.Rows)
        {
            bitmap = new WriteableBitmap(frame.Cols, frame.Rows, 96, 96, PixelFormats.Bgr24, null);
            image.Source = bitmap;
        }
        int stride = checked((int)frame.Step());
        bitmap.WritePixels(new Int32Rect(0, 0, frame.Cols, frame.Rows), frame.Data, checked(stride * frame.Rows), stride);
    }
}
