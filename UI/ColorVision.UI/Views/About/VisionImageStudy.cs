using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Views.About;

/// <summary>Colour from the iris, sampling at its edge and registration on the front glass.</summary>
internal sealed class VisionImageStudy
{
    private static readonly Point Center = new(600, 245);
    private const double Radius = 177;
    private static readonly Point Origin = new();
    private readonly DrawingGroup _backdrop = new();
    private readonly DrawingGroup _barrel = new();
    private readonly DrawingGroup _glass = new();
    private readonly DrawingGroup _pupil = new();
    private readonly DrawingGroup _reflections = new();
    private readonly EllipseGeometry _lens = new(Origin, Radius, Radius);
    private readonly EllipseGeometry _loupe = new(Origin, 48, 48);
    private readonly DrawingGroup _graticule = new();
    private readonly Pen _silver = Line("#EEFAFF", 239, 1.4);
    private readonly Pen _shadow = Line("#040D1A", 210, 3.5);
    private readonly Brush _label = Solid("#060C18", 244);
    private static readonly Typeface Readout = new("Consolas");
    private readonly byte[] _pixel = new byte[4];
    private (int X, int Y, double Dpi) _lastSample;
    private DrawingGroup? _readout;
    private double _motion = 1;
    private double _lastTime;
    private readonly Brush _light = Glow("#C4F9FF", 110);
    private readonly Brush _flare = Glow("#A1EFFF", 145);
    private readonly Brush _pin = Solid("#E6FFFF", 250);
    private readonly Pen _reticle = Line("#B2E7FF", 170, .85);
    private readonly Brush _point;
    private readonly Brush _bloom;
    private readonly Pen _meter;
    private readonly record struct Sample(Point Position, Brush Brush, double Size, double Phase);
    private readonly Sample[] _samples = new Sample[116];

    public BitmapSource Iris { get; }

    public VisionImageStudy(bool dark, BitmapSource iris)
    {
        Iris = iris;
        _lens.Freeze();
        _loupe.Freeze();
        _point = Solid(dark ? "#CDFAFF" : "#17769C", 250);
        _bloom = Glow("#49CCFF", dark ? (byte)155 : (byte)98);
        _meter = Line(dark ? "#BCEAFF" : "#214968", 200, 1.1);
        BuildBackdrop(dark);
        BuildBarrel(dark);
        BuildOptics();
        BuildLoupe();
    }

    public static Vector GazeAt(Point pointer)
    {
        Vector d = pointer - Center;
        return d / Math.Max(Radius, d.Length);
    }

    private void BuildBackdrop(bool dark)
    {
        using (DrawingContext dc = _backdrop.Open())
        {
            dc.DrawEllipse(Glow("#20B9FF", dark ? (byte)89 : (byte)58), null, new Point(-118, -46), 281, 230);
            dc.DrawEllipse(Glow("#875EFF", dark ? (byte)72 : (byte)43), null, new Point(-45, 99), 252, 207);
            dc.DrawEllipse(Glow("#FF7A45", dark ? (byte)78 : (byte)52), null, new Point(130, -60), 222, 203);
            dc.DrawEllipse(Glow("#FC529C", dark ? (byte)55 : (byte)37), null, new Point(112, 77), 190, 183);

            var random = new Random(57721);
            SolidColorBrush[] pixels =
            [
                Solid("#16ABDE", 215), Solid("#3F83EC", 194), Solid("#25CBCF", 200),
                Solid("#FD7355", 214), Solid("#FFAC44", 214), Solid("#EB599F", 200)
            ];
            // The same regular sampling lattice breaks up at the edges of the field.
            for (int y = -37; y <= 37; y++)
            {
                for (int x = -58; x <= 55; x++)
                {
                    Point p = new(x * 5, y * 5);
                    double edge = (p - Origin).Length - Radius;
                    if (edge < 0) continue;
                    double falloff = Math.Exp(-edge / 62 - Math.Pow((p.Y + p.X * .34) / 100, 2));
                    if (random.NextDouble() > falloff * .65) continue;
                    double size = .5 + random.NextDouble() * (1 + 3.6 * falloff);
                    // Bake opacity into the brush so the compositor needs no intermediate surfaces.
                    double opacity = .2 + .72 * random.NextDouble();
                    Color color = pixels[(x < 0 ? 0 : 3) + random.Next(3)].Color;
                    color.A = (byte)(color.A * opacity);
                    dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(p.X - size / 2, p.Y - size / 2, size, size));
                }
            }
            for (int i = 0; i < _samples.Length; i++)
            {
                double a = random.NextDouble() * Math.Tau;
                double r = 170 + random.NextDouble() * 66;
                _samples[i] = new(Polar(r, a), pixels[(Math.Cos(a) < 0 ? 0 : 3) + random.Next(3)],
                    .4 + random.NextDouble() * 1.3, random.NextDouble() * Math.Tau);
            }
        }
        _backdrop.Freeze();
    }

    private void BuildBarrel(bool dark)
    {
        string ink = dark ? "#98D6FF" : "#234966";
        Pen hairline = Line(ink, 58, .65);
        Pen minor = Line(ink, 124, .65);
        Pen major = Line(ink, 183, 1);
        using (DrawingContext dc = _barrel.Open())
        {
            dc.DrawEllipse(null, hairline, Origin, 212, 212);
            dc.DrawEllipse(null, hairline, Origin, 193, 193);
            dc.DrawEllipse(null, minor, Origin, 184, 184);
            dc.DrawEllipse(null, major, Origin, 179, 179);
            for (int i = 0; i < 240; i++)
            {
                double angle = i * Math.Tau / 240;
                bool mark = i % 10 == 0;
                double length = mark ? 9 : i % 5 == 0 ? 5 : 2.5;
                dc.DrawLine(mark ? major : minor, Polar(196, angle), Polar(196 + length, angle));
            }
            for (int i = 0; i < 4; i++)
            {
                dc.PushTransform(new RotateTransform(i * 90));
                dc.DrawLine(hairline, new Point(180, 0), new Point(229, 0));
                dc.DrawLine(major, new Point(208, 0), new Point(217, 0));
                dc.DrawEllipse(_point, null, new Point(184, 0), 1.7, 1.7);
                dc.DrawLine(_meter, new Point(155, 140), new Point(155, 155));
                dc.DrawLine(_meter, new Point(140, 155), new Point(155, 155));
                dc.Pop();
            }
        }
        _barrel.Freeze();
    }

    private void BuildOptics()
    {
        using (DrawingContext dc = _glass.Open())
        {
            var edge = new RadialGradientBrush();
            edge.GradientStops.Add(new GradientStop(Colors.Transparent, .72));
            edge.GradientStops.Add(new GradientStop(Color.FromArgb(0, 3, 7, 19), .83));
            edge.GradientStops.Add(new GradientStop(Color.FromArgb(169, 2, 9, 21), .96));
            edge.GradientStops.Add(new GradientStop(Color.FromArgb(255, 3, 12, 25), 1));
            dc.DrawEllipse(edge, null, Origin, Radius, Radius);
            dc.DrawEllipse(null, Line("#CDEFFF", 77, .7), Origin, 173, 173);
            dc.DrawEllipse(null, Line("#B0DFFF", 40, .5), Origin, 168, 168);
            for (int i = 0; i < 180; i++)
            {
                double a = i * Math.Tau / 180;
                dc.DrawLine(_reticle, Polar(169, a), Polar(i % 15 == 0 ? 173 : 170, a));
            }
        }
        _glass.Freeze();

        using (DrawingContext dc = _pupil.Open())
        {
            dc.DrawEllipse(Glow("#01030B", 255), null, Origin, 60, 60);
            dc.DrawEllipse(Solid("#030812", 255), Line("#040B1C", 190, 4), Origin, 43, 43);
            dc.DrawEllipse(null, Line("#69B4DC", 77, .65), Origin, 42, 42);
            var blade = Geometry.Parse("M 24,0 Q 27,17 19,35 A 40,40 0 0 1 -8,39 Q 9,31 18.4,15.4 Z");
            var steel = new LinearGradientBrush(Color.FromRgb(6, 13, 26), Color.FromRgb(25, 46, 69), 12);
            Pen seam = Line("#6998BD", 68, .6);
            for (int i = 0; i < 9; i++)
            {
                dc.PushTransform(new RotateTransform(i * 40));
                dc.DrawGeometry(steel, seam, blade);
                dc.Pop();
            }
            dc.DrawEllipse(Solid("#01040C", 248), null, Origin, 23, 23);
            dc.DrawEllipse(Glow("#345494", 97), null, new Point(10, 12), 24, 16);
        }
        _pupil.Freeze();

        using (DrawingContext dc = _reflections.Open())
        {
            dc.DrawEllipse(Glow("#73DAFF", 115), null, new Point(-66, -84), 107, 93);
            dc.DrawEllipse(Glow("#7B86FC", 105), null, new Point(68, 103), 104, 64);
            dc.DrawGeometry(new LinearGradientBrush(Color.FromArgb(91, 203, 243, 255), Color.FromArgb(0, 94, 147, 225), 66),
                null, Geometry.Parse("M -155,-40 A 160,160 0 0 1 94,-129 Q -54,-130 -149,31 Q -161,4 -155,-40"));
            dc.DrawGeometry(Solid("#DCFAFF", 161), null, Geometry.Parse("M -138,-77 A 158,158 0 0 1 -53,-149 Q -109,-122 -138,-77"));
            dc.DrawGeometry(Solid("#FFFAEF", 146), null, Geometry.Parse("M 73,141 A 159,159 0 0 0 151,50 Q 132,111 73,141"));
            dc.DrawEllipse(_flare, null, new Point(-36, -33), 24, 24);
            dc.DrawEllipse(Solid("#F4FCFF", 242), null, new Point(-36, -33), 4, 4);
            dc.DrawEllipse(_pin, null, new Point(-27, -38), 1.6, 1.6);
        }
        _reflections.Freeze();
    }

    private void BuildLoupe()
    {
        using (DrawingContext dc = _graticule.Open())
        {
            Pen grid = Line("#D5F8FF", 62, .5);
            dc.PushClip(_loupe);
            for (int i = -44; i < 48; i += 8)
            {
                dc.DrawLine(grid, new Point(i, -48), new Point(i, 48));
                dc.DrawLine(grid, new Point(-48, i), new Point(48, i));
            }
            dc.Pop();
            dc.DrawEllipse(null, _shadow, Origin, 49, 49);
            dc.DrawEllipse(null, _silver, Origin, 48, 48);
            dc.DrawEllipse(null, _shadow, Origin, 5, 5);
            dc.DrawEllipse(null, _silver, Origin, 5, 5);
            dc.DrawRoundedRectangle(_label, _reticle, new Rect(-37, 38, 74, 21), 10.5, 10.5);
        }
        _graticule.Freeze();
    }

    public void Draw(DrawingContext dc, double time, Vector pointer, Point? position, double pixelsPerDip)
    {
        dc.PushTransform(new TranslateTransform(Center.X, Center.Y));
        dc.DrawDrawing(_backdrop);
        foreach (Sample sample in _samples)
        {
            double phase = time * .6 + sample.Phase;
            Point p = sample.Position + new Vector(Math.Cos(phase) * 5, Math.Sin(phase) * 6) + pointer * 9;
            double size = sample.Size * (.7 + .3 * Math.Sin(phase * 3));
            dc.DrawEllipse(sample.Brush, null, p, size, size);
        }
        dc.DrawDrawing(_barrel);
        Vector probe = position - Center ?? default;
        double distance = probe.Length;
        double focus = Math.Clamp(Math.Min(distance - 55, 167 - distance) / 16, 0, 1);
        // Hold the texture still for inspection. Reflections and the front scale stay on the glass.
        double step = Math.Clamp((time - _lastTime) * 5, 0, 1);
        _lastTime = time;
        _motion = Math.Clamp(_motion + (focus > 0 ? -step : step), 0, 1);
        double motion = _motion * _motion * (3 - 2 * _motion);
        double settle = time < 1.4 ? Math.Sin(time * Math.PI / 1.4) * Math.Exp(-time * 1.9) : 0;
        double breathe = Math.Sin(time * 1.3);
        double radius = Radius + 13 + motion * (2 * breathe + 28 * settle);
        Matrix texture = Matrix.Identity;
        texture.Scale(radius * 2 / Iris.PixelWidth, radius * 2 / Iris.PixelHeight);
        texture.Rotate(motion * (1.3 * Math.Sin(time * .55) + pointer.X * 2 - 12 * settle));
        Vector gaze = pointer * (11 * motion);
        texture.Translate(gaze.X, gaze.Y);

        dc.PushClip(_lens);
        DrawTexture(dc, texture);
        double pupil = 1 + .055 * breathe - .15 * pointer.Length + .72 * settle;
        dc.PushTransform(new TranslateTransform(gaze.X, gaze.Y));
        var aperture = Matrix.Identity;
        aperture.Scale(pupil, pupil);
        aperture.Rotate(72 * (pupil - 1));
        dc.PushTransform(new MatrixTransform(aperture));
        dc.DrawDrawing(_pupil);
        dc.Pop();
        dc.Pop();
        dc.DrawDrawing(_glass);
        dc.PushTransform(new TranslateTransform(-pointer.X * 9 + 3 * Math.Sin(time * .73), -pointer.Y * 9 + 2 * Math.Sin(time * .92)));
        dc.DrawDrawing(_reflections);
        dc.Pop();
        if (time < 1.7)
        {
            dc.PushTransform(new RotateTransform(24));
            dc.DrawEllipse(_light, null, new Point(286 * (time - .85), 0), 62, 239);
            dc.Pop();
        }
        dc.Pop();

        double angle = time * .32 - 2.4 + pointer.X * .55;
        for (int i = 0; i < 2; i++)
        {
            Point p = Polar(184, angle + i * Math.PI);
            dc.DrawEllipse(_bloom, null, p, 17, 17);
            dc.DrawEllipse(_point, null, p, 2.2, 2.2);
            dc.DrawEllipse(_pin, null, p, .95, .95);
        }
        dc.DrawLine(_reticle, new Point(-5, 0), new Point(5, 0));
        dc.DrawLine(_reticle, new Point(0, -5), new Point(0, 5));
        if (focus > 0) DrawLoupe(dc, probe, texture, focus, pixelsPerDip);
        dc.Pop();
    }

    private void DrawTexture(DrawingContext dc, Matrix texture)
    {
        dc.PushTransform(new MatrixTransform(texture));
        dc.DrawImage(Iris, new Rect(-Iris.PixelWidth / 2d, -Iris.PixelHeight / 2d, Iris.PixelWidth, Iris.PixelHeight));
        dc.Pop();
    }

    private void DrawLoupe(DrawingContext dc, Vector probe, Matrix texture, double focus, double pixelsPerDip)
    {
        // Invert the exact drawing transform to sample the uncoated source, excluding highlights and markings.
        Matrix inverse = texture;
        inverse.Invert();
        Point source = inverse.Transform(Origin + probe);
        int x = (int)(source.X + Iris.PixelWidth / 2d);
        int y = (int)(source.Y + Iris.PixelHeight / 2d);
        if (_readout == null || _lastSample != (x, y, pixelsPerDip))
        {
            _lastSample = (x, y, pixelsPerDip);
            Iris.CopyPixels(new Int32Rect(x, y, 1, 1), _pixel, 4, 0);
            Color color = Color.FromRgb(_pixel[2], _pixel[1], _pixel[0]);
            var text = new FormattedText($"#{color.R:X2}{color.G:X2}{color.B:X2}", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, Readout, 11, Brushes.White, pixelsPerDip);
            _readout = new DrawingGroup();
            using (DrawingContext label = _readout.Open())
            {
                label.DrawEllipse(new SolidColorBrush(color), _reticle, new Point(-24, 48.5), 4.5, 4.5);
                label.DrawText(text, new Point(-13, 48.5 - text.Height / 2));
            }
            _readout.Freeze();
        }

        dc.PushTransform(new TranslateTransform(probe.X, probe.Y));
        dc.PushOpacity(focus);
        dc.PushClip(_loupe);
        texture.Translate(-probe.X, -probe.Y);
        texture.Scale(5, 5);
        DrawTexture(dc, texture);
        dc.Pop();
        dc.DrawDrawing(_graticule);
        dc.DrawDrawing(_readout);
        dc.Pop();
        dc.Pop();
    }

    private static Point Polar(double radius, double angle) => new(radius * Math.Cos(angle), radius * Math.Sin(angle));

    private static SolidColorBrush Solid(string hex, byte alpha)
    {
        Color color = (Color)ColorConverter.ConvertFromString(hex);
        color.A = alpha;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen Line(string hex, byte alpha, double width)
    {
        var pen = new Pen(Solid(hex, alpha), width);
        pen.Freeze();
        return pen;
    }

    private static RadialGradientBrush Glow(string hex, byte alpha)
    {
        Color color = (Color)ColorConverter.ConvertFromString(hex);
        color.A = alpha;
        var brush = new RadialGradientBrush(color, Color.FromArgb(0, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }
}
