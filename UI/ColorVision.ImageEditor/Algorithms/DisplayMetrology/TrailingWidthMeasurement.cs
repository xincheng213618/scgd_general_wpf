using ColorVision.Algorithms;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Algorithms;

public sealed record TrailingWidthBlock(int Point, int X, int Y, int Width, int Height, int SampleTop, int SampleHeight,
    double? Peak, int? Left30X, int? Left80X, int? Right80X, int? Right30X, string Reason)
{
    // V2 retains the original coordinate names. 30/80 denote the measurement's low/high thresholds.
    public string? PoiName { get; init; }
    public int? SampleLeft { get; init; }
    public int? SampleWidth { get; init; }
    public double? VerticalPeak { get; init; }
    public int? Top30Y { get; init; }
    public int? Top80Y { get; init; }
    public int? Bottom80Y { get; init; }
    public int? Bottom30Y { get; init; }
    public int? LeftPx => Left80X - Left30X;
    public int? RightPx => Right30X - Right80X;
    public int? TopPx => Top80Y - Top30Y;
    public int? BottomPx => Bottom30Y - Bottom80Y;
    public int? MaxPx
    {
        get
        {
            if (!string.IsNullOrEmpty(Reason) || LeftPx is not int left || RightPx is not int right) return null;
            int horizontal = Math.Max(left, right);
            if (SampleWidth == null) return horizontal; // Historical two-edge measurement.
            return TopPx is int top && BottomPx is int bottom ? Math.Max(horizontal, Math.Max(top, bottom)) : null;
        }
    }
}

public sealed record TrailingWidthMeasurement(int ImageWidth, int ImageHeight, int Rows, int Columns, TrailingWidthBlock[] Blocks)
{
    public const string Schema = "colorvision.display.trailing-width/v2";
    public bool UsePoi { get; init; }
    public double LowRatio { get; init; } = 0.3;
    public double HighRatio { get; init; } = 0.8;
}

public static class TrailingWidthOverlayRenderer
{
    private sealed class Session { public IDisposable? Registration; }
    private static readonly ConditionalWeakTable<ImageView, Session> Sessions = new();

    internal static AlgorithmArtifact[] CreateArtifacts(TrailingWidthMeasurement measurement)
    {
        var shapes = new List<AlgorithmGeometry>();
        var overlays = new List<AlgorithmOverlayItem>();
        var (low, high) = measurement.LowRatio == 0.3 && measurement.HighRatio == 0.8 ? ("30", "80") : ("low", "high");
        foreach (var b in measurement.Blocks)
        {
            string id = $"P{b.Point}";
            int? width = b.MaxPx;
            shapes.Add(new(id, AlgorithmGeometryKind.Rectangle, [new(b.X, b.Y), new(b.X + b.Width, b.Y + b.Height)]));
            overlays.Add(new(id, new AlgorithmOverlayStyle(width.HasValue ? "#FF48CFE0" : "#FFFF6060",
                Label: width.HasValue ? $"{id} {width} px" : $"{id} N/A")));
            Mark($"L-{low}", b.Left30X, "#FFFFB020");
            Mark($"L-{high}", b.Left80X, "#FF48DB80");
            Mark($"R-{low}", b.Right30X, "#FFFFB020");
            Mark($"R-{high}", b.Right80X, "#FF48DB80");
            Mark($"T-{low}", b.Top30Y, "#FFFFB020", true);
            Mark($"T-{high}", b.Top80Y, "#FF48DB80", true);
            Mark($"B-{low}", b.Bottom30Y, "#FFFFB020", true);
            Mark($"B-{high}", b.Bottom80Y, "#FF48DB80", true);

            void Mark(string suffix, int? position, string color, bool horizontalLine = false)
            {
                if (position is not int p) return;
                string name = $"{id}-{suffix}";
                if (horizontalLine)
                {
                    if (b.SampleLeft is not int left || b.SampleWidth is not int length) return;
                    shapes.Add(new(name, AlgorithmGeometryKind.Line, [new(left, p), new(left + length, p)]));
                }
                else
                    shapes.Add(new(name, AlgorithmGeometryKind.Line, [new(p, b.SampleTop), new(p, b.SampleTop + b.SampleHeight)]));
                overlays.Add(new(name, new AlgorithmOverlayStyle(color)));
            }
        }
        return [new AlgorithmGeometryArtifact("trailing-blocks", AlgorithmCoordinateSpace.Pixel, shapes),
            new AlgorithmOverlayArtifact("trailing-edges", AlgorithmOverlayLifetime.Transient, overlays)];
    }

    public static void Render(ImageView view, TrailingWidthMeasurement? measurement)
    {
        var session = Sessions.GetOrCreateValue(view);
        session.Registration?.Dispose();
        session.Registration = null;
        if (measurement == null || view.ViewBitmapSource is not BitmapSource bitmap
            || bitmap.PixelWidth != measurement.ImageWidth || bitmap.PixelHeight != measurement.ImageHeight) return;
        using var result = new AlgorithmResult { Status = AlgorithmResultStatus.Succeeded, Artifacts = CreateArtifacts(measurement) };
        session.Registration = AlgorithmOverlayRenderer.Apply(view.EditorContext.ProcessingContext, view.EditorContext.DrawEditorContext, result);
    }
}
