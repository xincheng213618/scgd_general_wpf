using ColorVision.Algorithms;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Algorithms;

public sealed record TrailingWidthBlock(int Point, int X, int Y, int Width, int Height, int SampleTop, int SampleHeight,
    double? Peak, int? Left30X, int? Left80X, int? Right80X, int? Right30X, string Reason)
{
    public int? LeftPx => Left80X - Left30X;
    public int? RightPx => Right30X - Right80X;
}

public sealed record TrailingWidthMeasurement(int ImageWidth, int ImageHeight, int Rows, int Columns, TrailingWidthBlock[] Blocks)
{
    public const string Schema = "colorvision.display.trailing-width/v1";
}

public static class TrailingWidthOverlayRenderer
{
    private sealed class Session { public IDisposable? Registration; }
    private static readonly ConditionalWeakTable<ImageView, Session> Sessions = new();

    internal static AlgorithmArtifact[] CreateArtifacts(TrailingWidthMeasurement measurement)
    {
        var shapes = new List<AlgorithmGeometry>();
        var overlays = new List<AlgorithmOverlayItem>();
        foreach (var b in measurement.Blocks)
        {
            string id = $"P{b.Point}";
            bool valid = b.LeftPx.HasValue && b.RightPx.HasValue && string.IsNullOrEmpty(b.Reason);
            shapes.Add(new(id, AlgorithmGeometryKind.Rectangle, [new(b.X, b.Y), new(b.X + b.Width, b.Y + b.Height)]));
            overlays.Add(new(id, new AlgorithmOverlayStyle(valid ? "#FF48CFE0" : "#FFFF6060",
                Label: valid ? $"{id} {Math.Max(b.LeftPx!.Value, b.RightPx!.Value)} px" : $"{id} N/A")));
            Mark("L-30", b.Left30X, "#FFFFB020");
            Mark("L-80", b.Left80X, "#FF48DB80");
            Mark("R-30", b.Right30X, "#FFFFB020");
            Mark("R-80", b.Right80X, "#FF48DB80");

            void Mark(string suffix, int? x, string color)
            {
                if (!x.HasValue) return;
                string name = $"{id}-{suffix}";
                shapes.Add(new(name, AlgorithmGeometryKind.Line, [new(x.Value, b.SampleTop), new(x.Value, b.SampleTop + b.SampleHeight)]));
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
