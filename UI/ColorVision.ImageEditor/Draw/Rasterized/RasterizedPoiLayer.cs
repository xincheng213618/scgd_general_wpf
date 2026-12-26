using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Draw.Rasterized;

/// <summary>Original pixel coordinates, independent of the display mask and viewport.</summary>
public readonly record struct RasterizedPoiPoint(double X, double Y, string Name, int Id = 0);

/// <summary>One non-interactive overlay. Only its source coordinates are used for measurements.</summary>
public class RasterizedPoiLayer : DrawingVisual
{
    private readonly Guid? _document;
    private readonly long _revision;
    public ReadOnlyMemory<RasterizedPoiPoint> Points { get; }
    public Size SampleSize { get; }
    public bool IsRectangle { get; }
    private readonly BitmapSource? _mask;

    internal RasterizedPoiLayer(RasterizedPoiPoint[] points, int diameter, Guid document, long revision, BitmapSource? mask)
        : this(points, new Size(diameter, diameter), false, mask)
    {
        _document = document;
        _revision = revision;
    }

    protected RasterizedPoiLayer(ReadOnlyMemory<RasterizedPoiPoint> points, Size sampleSize, bool isRectangle, BitmapSource? mask)
    {
        Points = points;
        SampleSize = sampleSize;
        IsRectangle = isRectangle;
        _mask = mask;
        Render();
    }

    public void Render()
    {
        if (_mask == null) return;
        using DrawingContext context = RenderOpen();
        context.DrawImage(_mask, new Rect(0, 0, _mask.PixelWidth, _mask.PixelHeight));
    }

    public bool IsCurrent(ImageProcessingContext image) =>
        _document == null || (image.DocumentInstanceId == _document && image.IsCurrentImageRevision(_revision));

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
    protected override GeometryHitTestResult? HitTestCore(GeometryHitTestParameters hitTestParameters) => null;

    // Build a frozen, transparent category mask on the worker. Each half of the palette
    // encodes one colour at 127 coverage levels. Highlighted pixels win at overlaps.
    public static BitmapSource? Rasterize(int width, int height, double radius,
        IEnumerable<Point> normal, IEnumerable<Point> highlighted, Color normalColor, Color highlightColor, Size? rectangle = null)
    {
        if (!double.IsFinite(radius) || radius <= 0) throw new ArgumentOutOfRangeException(nameof(radius));
        if (rectangle == null && radius > Math.Sqrt((double)width * width + (double)height * height) + 1) return null;
        var stamp = rectangle is Size size ? RectangleStamp(size, width, height) : CircleStamp(radius);
        byte[]? pixels = null;
        Draw(normal, 0);
        Draw(highlighted, 128);
        if (pixels == null) return null;
        var colors = new Color[256];
        for (int i = 0; i < colors.Length; i++)
        {
            Color color = i < 128 ? normalColor : highlightColor;
            color.A = (byte)((i % 128) * 255 / 127);
            colors[i] = color;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Indexed8, new BitmapPalette(colors), pixels, width);
        bitmap.Freeze();
        return bitmap;

        void Draw(IEnumerable<Point> points, int offset)
        {
            foreach (var point in points)
            {
                pixels ??= new byte[checked(width * height)];
                int cx = (int)Math.Round(point.X), cy = (int)Math.Round(point.Y);
                foreach (var (dx, dy, coverage) in stamp)
                {
                    int x = cx + dx, y = cy + dy;
                    if ((uint)x >= width || (uint)y >= height) continue;
                    ref byte pixel = ref pixels[y * width + x];
                    pixel = Math.Max(pixel, (byte)(offset + coverage));
                }
            }
        }
    }

    private static (int X, int Y, byte Coverage)[] RectangleStamp(Size size, int width, int height)
    {
        int w = (int)Math.Clamp(size.Width, 1, 2d * width + 1);
        int h = (int)Math.Clamp(size.Height, 1, 2d * height + 1);
        var stamp = new List<(int, int, byte)>();
        for (int x = 0; x < w; x++)
        {
            stamp.Add((x - w / 2, -h / 2, 127));
            stamp.Add((x - w / 2, h - h / 2 - 1, 127));
        }
        for (int y = 1; y < h - 1; y++)
        {
            stamp.Add((-w / 2, y - h / 2, 127));
            stamp.Add((w - w / 2 - 1, y - h / 2, 127));
        }
        return stamp.ToArray();
    }

    private static (int X, int Y, byte Coverage)[] CircleStamp(double radius)
    {
        // Visit only the annulus. Pixel centres lie at half-integer coordinates.
        var stamp = new List<(int, int, byte)>();
        double inner = (radius - 1d) * (radius - 1d), outer = (radius + 1d) * (radius + 1d);
        for (int y = 0; y <= Math.Ceiling(radius); y++)
        {
            double yy = (y + 0.5) * (y + 0.5);
            int start = (int)Math.Sqrt(Math.Max(0, inner - yy));
            if (yy >= outer) break;
            int end = (int)Math.Sqrt(outer - yy);
            for (int x = start; x <= end; x++)
            {
                double distance = Math.Sqrt((x + 0.5) * (x + 0.5) + yy);
                int coverage = (int)Math.Round(127 * (1 - Math.Abs(distance - radius)));
                if (coverage <= 0) continue;
                stamp.Add((x, y, (byte)coverage));
                stamp.Add((-x - 1, y, (byte)coverage));
                stamp.Add((x, -y - 1, (byte)coverage));
                stamp.Add((-x - 1, -y - 1, (byte)coverage));
            }
        }
        return stamp.ToArray();
    }
}
