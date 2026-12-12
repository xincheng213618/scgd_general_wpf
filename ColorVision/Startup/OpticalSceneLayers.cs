using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ColorVision.Startup;

/// <summary>Retains an 820 × 460 illustration and runs its composition clocks only while visible.</summary>
internal sealed class OpticalSceneLayers
{
    private readonly FrameworkElement _owner;
    private readonly Action<OpticalSceneLayers> _build;
    private readonly VisualCollection _layers;
    private readonly List<SceneMotion> _motions = new(3);
    private bool _observingSettings;
    private bool _highContrast;

    internal OpticalSceneLayers(FrameworkElement owner, Action<OpticalSceneLayers> build)
    {
        _owner = owner;
        _build = build;
        _layers = new VisualCollection(owner);
        owner.IsHitTestVisible = false;
        owner.Focusable = false;
        owner.Loaded += OnLoaded;
        owner.Unloaded += OnUnloaded;
        owner.IsVisibleChanged += OnVisibilityChanged;
    }

    internal int Count => _layers.Count;
    internal Visual this[int index] => _layers[index];

    internal bool MotionEnabled
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateMotion();
        }
    } = true;

    internal void RefreshPalette()
    {
        // Keep the palette selected before initial layout without building the previous one.
        if (_layers.Count > 0) BuildScene();
    }

    internal void EnsureBuilt()
    {
        if (_layers.Count == 0) BuildScene();
    }

    internal Size Arrange(Size finalSize)
    {
        foreach (DrawingLayer layer in _layers)
            layer.Arrange(new Rect(finalSize));
        return finalSize;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_observingSettings)
        {
            SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
            RenderCapability.TierChanged += OnRenderTierChanged;
            _observingSettings = true;
        }
        if (_highContrast != SystemParameters.HighContrast) BuildScene();
        else UpdateMotion();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_observingSettings)
        {
            SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
            RenderCapability.TierChanged -= OnRenderTierChanged;
            _observingSettings = false;
        }
        StopMotion();
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateMotion();

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))) return;
        _owner.Dispatcher.InvokeAsync(() =>
        {
            if (!_owner.IsLoaded) return;
            if (e.PropertyName == nameof(SystemParameters.HighContrast)) BuildScene();
            else UpdateMotion();
        });
    }

    private void OnRenderTierChanged(object? sender, EventArgs e) => UpdateMotion();

    private void UpdateMotion()
    {
        if (!_owner.IsLoaded || !_owner.IsVisible || !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast
            || RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly || (RenderCapability.Tier >> 16) == 0)
        {
            StopMotion();
            return;
        }

        foreach (var motion in _motions) motion.SetPlaying(MotionEnabled);
    }

    private void StopMotion()
    {
        foreach (var motion in _motions) motion.Stop();
    }

    internal Transform Motion(Transform target, DependencyProperty property, double from, double to, double seconds, bool reverse = true)
    {
        _motions.Add(new SceneMotion(target, property, from, to, seconds, reverse));
        return target;
    }

    private sealed class SceneMotion(Transform target, DependencyProperty property, double from, double to, double seconds, bool reverse)
    {
        private AnimationClock? _clock;

        public void SetPlaying(bool playing)
        {
            // Pausing preserves the current frame. Static fallbacks never allocate a clock.
            if (!playing) { _clock?.Controller!.Pause(); return; }
            if (_clock != null) { _clock.Controller!.Resume(); return; }
            var animation = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
            {
                AutoReverse = reverse,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = reverse ? new SineEase { EasingMode = EasingMode.EaseInOut } : null
            };
            Timeline.SetDesiredFrameRate(animation, 30);
            animation.Freeze();
            _clock = animation.CreateClock();
            target.ApplyAnimationClock(property, _clock);
        }

        public void Stop()
        {
            if (_clock == null) return;
            target.ApplyAnimationClock(property, null);
            _clock.Controller!.Remove();
            _clock = null;
        }
    }

    private void BuildScene()
    {
        StopMotion();
        _motions.Clear();
        foreach (DrawingLayer layer in _layers)
        {
            layer.RenderTransform = Transform.Identity;
            layer.CacheMode = null;
        }
        _layers.Clear();
        _highContrast = SystemParameters.HighContrast;
        if (_highContrast) Add(dc => dc.DrawRectangle(SystemColors.WindowBrush, null, new Rect(0, 0, 820, 460)));
        else _build(this);
        _owner.InvalidateMeasure();
        _owner.InvalidateArrange();
        UpdateMotion();
    }

    internal void Add(Action<DrawingContext> draw, Transform? transform = null)
    {
        var layer = new DrawingLayer(draw) { RenderTransform = transform ?? Transform.Identity };
        // Cache each immutable drawing BELOW its animated transform: caching the entire
        // scene would be invalidated every frame by the children that move inside it.
        if (transform != null) layer.CacheMode = new BitmapCache();
        _layers.Add(layer);
    }

    internal static void DrawGlow(DrawingContext dc, Point center, double radiusX, double radiusY, string color, double opacity)
    {
        Color inner = (Color)ColorConverter.ConvertFromString(color);
        var brush = new RadialGradientBrush(inner, Color.FromArgb(0, inner.R, inner.G, inner.B)) { Opacity = opacity };
        brush.Freeze();
        dc.DrawEllipse(brush, null, center, radiusX, radiusY);
    }

    internal static SolidColorBrush FrozenBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    internal static Pen FrozenPen(string color, double thickness)
    {
        var pen = new Pen(FrozenBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    private sealed class DrawingLayer : FrameworkElement
    {
        private readonly DrawingGroup _drawing = new();

        public DrawingLayer(Action<DrawingContext> draw)
        {
            using (DrawingContext context = _drawing.Open())
                draw(context);
            _drawing.Freeze();
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawingContext) => drawingContext.DrawDrawing(_drawing);
    }
}
