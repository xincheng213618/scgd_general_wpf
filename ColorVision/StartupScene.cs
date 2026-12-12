using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ColorVision;

/// <summary>
/// Retained optical field: geometry is rebuilt only for palette changes, three composition transforms animate.
/// No frame callbacks, layout animations, bitmap effects or external assets.
/// </summary>
public sealed class StartupScene : FrameworkElement
{
    private readonly VisualCollection _layers;
    private const double FocusX = 524;
    private const double AxisY = 193;
    private readonly ScaleTransform _wave = new(1, 1, FocusX, AxisY);
    private readonly TranslateTransform _focusTravel = new();
    private readonly TranslateTransform _pulse = new();
    private bool _observingSettings;
    private bool _highContrast;

    public static readonly DependencyProperty IsDarkProperty = DependencyProperty.Register(
        nameof(IsDark), typeof(bool), typeof(StartupScene), new PropertyMetadata(true, OnPaletteChanged));

    public bool IsDark { get => (bool)GetValue(IsDarkProperty); set => SetValue(IsDarkProperty, value); }

    private static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var scene = (StartupScene)d;
        if (scene._layers.Count > 0) scene.BuildScene();
    }

    public StartupScene()
    {
        _layers = new VisualCollection(this);
        IsHitTestVisible = false;
        Focusable = false;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnVisibilityChanged;
    }

    protected override int VisualChildrenCount => _layers?.Count ?? 0;
    protected override Visual GetVisualChild(int index) => _layers[index];

    protected override Size MeasureOverride(Size availableSize)
    {
        // Window_Initialized chooses the saved theme before the first layout.
        if (_layers.Count == 0) BuildScene();
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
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
        Dispatcher.InvokeAsync(() =>
        {
            if (!IsLoaded) return;
            if (e.PropertyName == nameof(SystemParameters.HighContrast)) BuildScene();
            else UpdateMotion();
        });
    }

    private void OnRenderTierChanged(object? sender, EventArgs e) => UpdateMotion();

    private void UpdateMotion()
    {
        StopMotion();
        if (!IsLoaded || !IsVisible || !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast
            || RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly || (RenderCapability.Tier >> 16) == 0)
            return;

        Animate(_wave, ScaleTransform.ScaleYProperty, .91, 1.1, 2.9);
        Animate(_focusTravel, TranslateTransform.XProperty, -7, 7, 2.1);
        var flight = new DoubleAnimation(-610, 475, TimeSpan.FromSeconds(3.2)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(flight, 30);
        flight.Freeze();
        _pulse.BeginAnimation(TranslateTransform.XProperty, flight);
    }

    private void StopMotion()
    {
        _wave.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _focusTravel.BeginAnimation(TranslateTransform.XProperty, null);
        _pulse.BeginAnimation(TranslateTransform.XProperty, null);
    }

    private static void Animate(Animatable target, DependencyProperty property, double from, double to, double seconds)
    {
        var animation = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Timeline.SetDesiredFrameRate(animation, 30);
        animation.Freeze();
        target.BeginAnimation(property, animation);
    }

    private void BuildScene()
    {
        StopMotion();
        foreach (DrawingLayer layer in _layers)
        {
            layer.RenderTransform = Transform.Identity;
            layer.CacheMode = null;
        }
        _layers.Clear();
        _highContrast = SystemParameters.HighContrast;
        AddLayer(DrawBackground);
        if (!_highContrast)
        {
            AddLayer(DrawRays, _wave);
            AddLayer(DrawObjective);
            AddLayer(DrawFocusLens, _focusTravel);
            AddLayer(DrawPulse, _pulse);
        }
        InvalidateMeasure();
        InvalidateArrange();
        UpdateMotion();
    }

    private void AddLayer(Action<DrawingContext> draw, Transform? transform = null)
    {
        var layer = new DrawingLayer(draw) { RenderTransform = transform ?? Transform.Identity };
        // Cache each immutable drawing BELOW its animated transform: caching the entire
        // scene would be invalidated every frame by the children that move inside it.
        if (transform != null) layer.CacheMode = new BitmapCache();
        _layers.Add(layer);
    }

    private void DrawBackground(DrawingContext dc)
    {
        dc.DrawRectangle(_highContrast ? SystemColors.WindowBrush : Brush(IsDark ? "#050A14" : "#F8FAFC"), null, new Rect(0, 0, 820, 460));
        if (_highContrast) return;
        DrawGlow(dc, new Point(245, 194), 318, 218, "#007FFF", IsDark ? .24 : .14);
        DrawGlow(dc, new Point(165, 223), 260, 111, "#00DBDE", IsDark ? .14 : .12);
        DrawGlow(dc, new Point(419, 203), 233, 165, "#6550F2", IsDark ? .28 : .12);
        DrawGlow(dc, new Point(649, 176), 245, 142, "#FF5E36", IsDark ? .19 : .10);
        DrawGlow(dc, new Point(683, 247), 244, 117, "#E22EAF", IsDark ? .13 : .08);

        Pen grid = Pen(IsDark ? "#305781AA" : "#284776A2", .65);
        Pen tick = Pen(IsDark ? "#947CABD6" : "#87527490", .75);
        dc.DrawLine(grid, new Point(34, AxisY), new Point(786, AxisY));
        for (int i = 0; i < 5; i++)
        {
            double x = FocusX + (i - 3) * 125;
            dc.DrawLine(grid, new Point(x, 81), new Point(x, 305));
            foreach (double y in new[] { 81d, 305d })
            {
                dc.DrawLine(tick, new Point(x - 3, y), new Point(x + 3, y));
                dc.DrawLine(tick, new Point(x, y - 3), new Point(x, y + 3));
            }
        }

        DrawGlow(dc, new Point(174, 214), 114, 49, "#07BDFF", IsDark ? .29 : .14);
        DrawGlow(dc, new Point(700, 141), 132, 44, "#FF7A18", IsDark ? .35 : .12);
        DrawGlow(dc, new Point(741, 242), 123, 39, "#9647FF", IsDark ? .43 : .16);
        DrawSamples(dc);
    }

    private static void DrawSamples(DrawingContext dc)
    {
        // Group the small marks by colour, so hundreds of samples take only a few draw calls.
        var random = new Random(2718);
        for (int band = 0; band < 6; band++)
        {
            var pixels = new StreamGeometry();
            using (StreamGeometryContext g = pixels.Open())
            {
                for (int i = 0; i < 24; i++)
                {
                    double x = band < 3 ? 28 + random.NextDouble() * 484 : 527 + random.NextDouble() * 278;
                    double y = 57 + random.NextDouble() * 262;
                    Square(g, x, y, .4 + random.NextDouble() * .98);
                }
                if (band >= 3)
                {
                    for (int y = -15; y <= 15; y++)
                    {
                        if ((y < -4 ? 3 : y < 3 ? 4 : 5) != band) continue;
                        for (int x = 0; x < 30; x++)
                        {
                            double intensity = Math.Exp(-Math.Pow((x - 16) / 11d, 2) - Math.Pow(y / 10d, 2));
                            if (random.NextDouble() < .8 * intensity)
                                Square(g, 599 + x * 7 - y * 1.16, AxisY + y * 7, .6 + 3.3 * random.NextDouble() * intensity);
                        }
                    }
                }
            }
            Color color = band < 3 ? Color.FromRgb(42, 179, 244) : OutputColor((band - 4) * .77);
            color.A = (byte)(band < 3 ? 46 + 27 * band : 128);
            dc.DrawGeometry(new SolidColorBrush(color), null, pixels);
        }

        static void Square(StreamGeometryContext g, double x, double y, double size)
        {
            g.BeginFigure(new Point(x, y), true, true);
            g.LineTo(new Point(x + size, y), false, false);
            g.LineTo(new Point(x + size, y + size), false, false);
            g.LineTo(new Point(x, y + size), false, false);
        }
    }

    private static Color OutputColor(double position) => position switch
    {
        < -.56 => Color.FromRgb(255, 151, 38),
        < -.23 => Color.FromRgb(255, 93, 69),
        < .15 => Color.FromRgb(242, 68, 148),
        < .48 => Color.FromRgb(167, 72, 255),
        _ => Color.FromRgb(74, 105, 255)
    };

    private void DrawRays(DrawingContext dc)
    {
        // Thin filaments and a soft envelope share a focus. Keep each colour
        // bundle in one geometry and use only the layer transform during startup.
        var random = new Random(901);
        const int bundles = 14;
        for (int i = 0; i < bundles; i++)
        {
            double t = 2d * i / (bundles - 1) - 1;
            var paths = new StreamGeometry();
            var envelope = new StreamGeometry();
            using (StreamGeometryContext g = paths.Open())
            using (StreamGeometryContext glow = envelope.Open())
            {
                for (int j = 0; j < 6; j++)
                {
                    double u = t + (random.NextDouble() - .5) * .16;
                    double phase = u * 5 + random.NextDouble() * .34;
                    double height = 96 * u + 7 * Math.Sin(phase * 3);
                    double entrance = -u * 69 + 43 * Math.Sin(phase);
                    double exit = -u * 78 + 64 * Math.Cos(phase + .8);
                    double y = AxisY + height;
                    double x = 310 - height * .18;
                    StreamGeometryContext ray = j == 0 ? glow : g;
                    ray.BeginFigure(new Point(-12, AxisY + entrance), false, false);
                    ray.BezierTo(new Point(119, AxisY + 124 * Math.Sin(phase + .9)), new Point(183, y - 22 * Math.Cos(phase)), new Point(x, y), true, false);
                    ray.LineTo(new Point(418 - height * .12, AxisY + .59 * height), true, false);
                    ray.LineTo(new Point(FocusX, AxisY), true, false);
                    ray.BezierTo(new Point(614, AxisY - height * .52), new Point(741, AxisY + exit * 1.3), new Point(835, AxisY + exit * .68), true, false);
                }
            }
            Color incoming = t < -.25 ? Color.FromRgb(66, 128, 255) : t < .4 ? Color.FromRgb(0, 204, 255) : Color.FromRgb(24, 237, 219);
            Color outgoing = OutputColor(-t);
            var beam = new LinearGradientBrush { StartPoint = new Point(0, .5), EndPoint = new Point(1, .5) };
            void Stop(Color c, double offset, byte alpha)
            {
                c.A = alpha;
                beam.GradientStops.Add(new GradientStop(c, offset));
            }
            Stop(incoming, 0, 35);
            Stop(incoming, .24, 191);
            Stop(IsDark ? Color.FromRgb(153, 248, 255) : Color.FromRgb(0, 147, 212), .37, 232);
            Stop(IsDark ? Color.FromRgb(156, 150, 255) : Color.FromRgb(70, 63, 170), .53, 182);
            Stop(IsDark ? Colors.White : Color.FromRgb(61, 109, 183), .633, 173);
            Stop(outgoing, .74, 191);
            Stop(outgoing, .88, 218);
            Stop(outgoing, 1, 25);
            var glowBrush = beam.Clone();
            glowBrush.Opacity = IsDark ? .14 : .095;
            dc.DrawGeometry(null, new Pen(glowBrush, 15), envelope);
            dc.DrawGeometry(null, new Pen(beam, i % 4 == 0 ? .91 : .67), paths);
            if (i % 3 == 1)
            {
                var highlight = new LinearGradientBrush(IsDark ? Color.FromArgb(176, 223, 255, 255) : Color.FromArgb(152, 12, 106, 178),
                    IsDark ? Color.FromArgb(156, 255, 220, 195) : Color.FromArgb(143, 155, 46, 132), 0);
                dc.DrawGeometry(null, new Pen(highlight, .83), envelope);
            }
        }
    }

    private void DrawObjective(DrawingContext dc)
    {
        DrawLens(dc, 283, 133, 48, 13, "#57EDFF");
        DrawLens(dc, 347, 121, 42, 8, "#87BDFF");
        // Engraved scale on the entrance face, projected with the same tilt as the glass.
        dc.PushTransform(new TranslateTransform(270, AxisY));
        dc.PushTransform(new SkewTransform(-10, 0));
        var scale = new StreamGeometry();
        using (StreamGeometryContext path = scale.Open())
        {
            for (int i = -36; i <= 36; i++)
            {
                double angle = i * Math.PI / 76;
                double length = i % 6 == 0 ? 9 : 3.5;
                path.BeginFigure(new Point(-56 * Math.Cos(angle), 141 * Math.Sin(angle)), false, false);
                path.LineTo(new Point(-(56 + length) * Math.Cos(angle), (141 + length) * Math.Sin(angle)), true, false);
            }
        }
        dc.DrawGeometry(null, Pen(IsDark ? "#ADA4E7FF" : "#AA286395", .75), scale);
        dc.Pop();
        dc.Pop();
        DrawFlare(dc);
    }

    private void DrawFocusLens(DrawingContext dc) => DrawLens(dc, 422, 92, 31, 9, "#B39DFF");

    private void DrawLens(DrawingContext dc, double x, double height, double width, double thickness, string hue)
    {
        dc.PushTransform(new TranslateTransform(x, AxisY));
        dc.PushTransform(new SkewTransform(-10, 0));
        Color glass = (Color)ColorConverter.ConvertFromString(hue);
        Color glint = IsDark ? Colors.White : Color.FromRgb(29, 90, 162);
        if (!IsDark) glass = Color.Multiply(glass, .56f);
        var coating = new LinearGradientBrush { StartPoint = new Point(.05, .08), EndPoint = new Point(.91, .97) };
        var rim = new LinearGradientBrush { StartPoint = new Point(.08, 0), EndPoint = new Point(.92, 1) };
        Color blue = IsDark ? Color.FromRgb(8, 20, 49) : Color.FromRgb(26, 71, 133);
        void Stop(LinearGradientBrush b, double offset, Color c, byte opacity)
        {
            c.A = opacity;
            b.GradientStops.Add(new GradientStop(c, offset));
        }
        Stop(coating, 0, Colors.White, 126);
        Stop(coating, .13, glass, 88);
        Stop(coating, .23, blue, 61);
        Stop(coating, .47, blue, 19);
        Stop(coating, .65, glass, 46);
        Stop(coating, .83, blue, 78);
        Stop(coating, 1, glass, 161);
        Stop(rim, 0, glint, 248);
        Stop(rim, .24, glass, 181);
        Stop(rim, .42, blue, 144);
        Stop(rim, .51, Colors.White, 223);
        Stop(rim, .64, glass, 141);
        Stop(rim, .81, blue, 190);
        Stop(rim, 1, glint, 255);
        dc.DrawEllipse(null, Pen(IsDark ? "#504E84B9" : "#587797B8", .6), new Point(), width + 5, height + 8);
        dc.DrawEllipse(coating, new Pen(rim, 1), new Point(-thickness, 0), width, height);
        dc.DrawEllipse(null, new Pen(rim, thickness * .32), new Point(-thickness * .51, 0), width, height);
        dc.DrawEllipse(coating, new Pen(rim, 1.8), new Point(0, 0), width, height);
        dc.DrawEllipse(null, new Pen(rim, .75), new Point(0, 0), width * .89, height * .92);
        var crescent = new StreamGeometry();
        using (StreamGeometryContext c = crescent.Open())
        {
            c.BeginFigure(new Point(-width, 0), true, true);
            c.BezierTo(new Point(-width, -height * .52), new Point(-width * .59, -height), new Point(0, -height), true, false);
            c.BezierTo(new Point(-width * .44, -height), new Point(-width * .89, -height * .48), new Point(-width, 0), true, false);
        }
        dc.DrawGeometry(rim, null, crescent);
        dc.PushTransform(new RotateTransform(180));
        dc.DrawGeometry(rim, null, crescent);
        dc.Pop();
        // The rim catches the highlights at a different depth from the glass.
        dc.DrawEllipse(Brushes.White, null, new Point(-2, -height + 1), 1.7, 1.3);
        DrawGlow(dc, new Point(-width - thickness, -height * .1), 16, 22, hue, .48);
        DrawGlow(dc, new Point(width * .92, height * .36), 12, 25, hue, .61);
        DrawGlow(dc, new Point(-thickness * .46, -height), 17, 18, hue, IsDark ? .57 : .18);
        DrawGlow(dc, new Point(-thickness * .55, height), 14, 15, hue, IsDark ? .52 : .18);
        dc.Pop();
        dc.Pop();
    }

    private void DrawFlare(DrawingContext dc)
    {
        Point focus = new(FocusX, AxisY);
        DrawGlow(dc, focus, 115, 89, "#A764FF", IsDark ? .42 : .23);
        DrawGlow(dc, focus, 56, 48, "#FFA68C", .58);
        DrawGlow(dc, focus, 22, 21, "#FFEFDC", .87);
        DrawGlow(dc, focus, 188, 2.6, "#E6F9FF", .94);
        DrawGlow(dc, focus, 1.8, 44, "#FFFFFF", .76);
        DrawGlow(dc, focus, 10, 9, "#FFFFFF", 1);
        dc.DrawEllipse(Brushes.White, null, focus, 3.5, 3.5);
    }

    private void DrawPulse(DrawingContext dc)
    {
        Point core = new(FocusX, AxisY);
        DrawGlow(dc, new Point(FocusX - 56, AxisY), 95, 1.6, IsDark ? "#84EAFF" : "#406DDA", .8);
        DrawGlow(dc, core, 32, 14, "#64CCFF", .56);
        DrawGlow(dc, core, 13, 4, "#FFFFFF", .95);
        dc.DrawEllipse(Brushes.White, null, core, 2.1, 2.1);
    }

    private static void DrawGlow(DrawingContext dc, Point center, double radiusX, double radiusY, string color, double opacity)
    {
        Color inner = (Color)ColorConverter.ConvertFromString(color);
        var brush = new RadialGradientBrush(inner, Color.FromArgb(0, inner.R, inner.G, inner.B)) { Opacity = opacity };
        brush.Freeze();
        dc.DrawEllipse(brush, null, center, radiusX, radiusY);
    }

    private static SolidColorBrush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static Pen Pen(string color, double thickness)
    {
        var pen = new Pen(Brush(color), thickness);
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
