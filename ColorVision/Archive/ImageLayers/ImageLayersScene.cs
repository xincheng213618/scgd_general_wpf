using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ColorVision.Archive.ImageLayers;

/// <summary>Playback of the 2026-09 study in its original 880 × 530 coordinate space.</summary>
internal sealed class ImageLayersScene : FrameworkElement
{
    private readonly Stopwatch _clock = new();
    private VisionImageLayers? _layers;
    private bool _loaded;
    private bool _dark = true;
    private bool _motionEnabled = true;
    private TimeSpan _lastFrame;
    private Vector _pointer;
    private Vector _target;

    internal ImageLayersScene()
    {
        IsHitTestVisible = false;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateMotion();
    }

    internal bool IsDark
    {
        get => _dark;
        set
        {
            if (_dark == value) return;
            _dark = value;
            if (_loaded) RefreshPalette();
        }
    }

    internal bool MotionEnabled
    {
        get => _motionEnabled;
        set
        {
            if (_motionEnabled == value) return;
            _motionEnabled = value;
            UpdateMotion();
        }
    }

    internal void TrackPointer(Point? point)
    {
        if (!_clock.IsRunning) return;
        _target = point is Point p
            ? new Vector(Math.Clamp((p.X - 440) / 440, -1, 1), Math.Clamp((p.Y - 250) / 250, -1, 1))
            : default;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        SystemParameters.StaticPropertyChanged += SystemSettingsChanged;
        RenderCapability.TierChanged += RenderTierChanged;
        RefreshPalette();
        UpdateMotion();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        SystemParameters.StaticPropertyChanged -= SystemSettingsChanged;
        RenderCapability.TierChanged -= RenderTierChanged;
        UpdateMotion();
        _layers = null;
    }

    private void SystemSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_loaded) return;
            if (e.PropertyName == nameof(SystemParameters.HighContrast)) RefreshPalette();
            UpdateMotion();
        });
    }

    private void RefreshPalette()
    {
        _layers = SystemParameters.HighContrast ? null : new VisionImageLayers(_dark, _layers?.Source);
        // The first layout can precede Loaded, including when no animation frame will follow.
        InvalidateVisual();
    }

    private void RenderTierChanged(object? sender, EventArgs e) => UpdateMotion();

    private void UpdateMotion()
    {
        bool animate = _loaded && IsVisible && MotionEnabled && SystemParameters.ClientAreaAnimation &&
            !SystemParameters.HighContrast && RenderOptions.ProcessRenderMode != RenderMode.SoftwareOnly &&
            (RenderCapability.Tier >> 16) > 0;
        if (animate == _clock.IsRunning) return;
        if (animate)
        {
            _lastFrame = TimeSpan.MinValue;
            _clock.Start();
            CompositionTarget.Rendering += OnFrame;
        }
        else
        {
            CompositionTarget.Rendering -= OnFrame;
            _clock.Stop();
            _target = default;
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs frame) return;
        if (_lastFrame != TimeSpan.MinValue && (frame.RenderingTime - _lastFrame).TotalSeconds < 1d / 30) return;
        _lastFrame = frame.RenderingTime;
        _pointer += (_target - _pointer) * 0.065;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (ActualWidth <= 0 || ActualHeight <= 0 || SystemParameters.HighContrast) return;
        _layers?.Draw(drawingContext, _clock.Elapsed.TotalSeconds, _pointer, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}
