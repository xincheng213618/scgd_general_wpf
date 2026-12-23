// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Algorithms;

public enum LineGhostDirection
{
    [Description("竖线图（测 X）")] Vertical = 1,
    [Description("横线图（测 Y）")] Horizontal = 2
}

public sealed class LineGhostParameters : DisplayMetrologyParameters
{
    // Older callers can still set these properties. Neither value is a recipe option now.
    [Browsable(false), System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public override int Channel { get => 1; set { } }

    [Browsable(false), System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public override double DecodeExponent { get => 1; set { } }

    [Category("五点检测框"), DisplayName("检测框宽度 (px)"), Description("每个点的原图像素宽度。0 为按线长自动设置，手动设置至少 9 px。")]
    public int BoxWidth { get; set; }

    [Category("五点检测框"), DisplayName("检测框高度 (px)"), Description("每个点的原图像素高度。0 为按线长自动设置，手动设置至少 9 px。")]
    public int BoxHeight { get; set; }

    [Category("检测"), DisplayName("最小原像对比度"), Description("原像与背景的最小差值。校正 Y 按搜索区峰值与背景的差值取比例，未校正图按满量程取比例。")]
    public double MinimumContrast { get; set; } = 0.02;

    // Retained for callers compiled against the original parameters. Never gate a ghost by its ratio to the primary.
    [Browsable(false), System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public double MinimumProminence { get; set; } = 0.02;

    public override AlgorithmValidationResult Validate()
    {
        var result = base.Validate();
        if (BoxWidth != 0 && BoxWidth < 9) result.Add(nameof(BoxWidth), "invalid_width", "检测框宽度须为 0 或至少 9 px。");
        if (BoxHeight != 0 && BoxHeight < 9) result.Add(nameof(BoxHeight), "invalid_height", "检测框高度须为 0 或至少 9 px。");
        Range(result, nameof(MinimumContrast), MinimumContrast, 0.000001, 1);
        return result;
    }
}

public sealed record LineGhostPoint(int Point, int X, int Y, int Width, int Height, int SampleStart, int SampleLength,
    double Primary, double Ghost, double Slope, int SeparatedBands)
{
    public double DistancePx => Math.Abs(Ghost - Primary);
}

public sealed record LineGhostMeasurement(int ImageWidth, int ImageHeight, LineGhostDirection Direction, LineGhostPoint[] Points)
{
    public const string Schema = "colorvision.display.line-ghost/v1";
}

public static class LineGhostOverlayRenderer
{
    private sealed class Session { public IDisposable? Registration; }
    private static readonly ConditionalWeakTable<ImageView, Session> Sessions = new();

    internal static AlgorithmArtifact[] CreateArtifacts(LineGhostMeasurement measurement)
    {
        var shapes = new List<AlgorithmGeometry>();
        var overlays = new List<AlgorithmOverlayItem>();
        bool vertical = measurement.Direction == LineGhostDirection.Vertical;
        foreach (var p in measurement.Points)
        {
            string id = $"P{p.Point}";
            shapes.Add(new(id, AlgorithmGeometryKind.Rectangle, [new(p.X, p.Y), new(p.X + p.Width, p.Y + p.Height)]));
            overlays.Add(new(id, new AlgorithmOverlayStyle("#FF48CFE0", Label: $"{id}  {p.DistancePx:0.###} px")));
            DrawAxis("main", p.Primary, "#FF56DD8A");
            if (p.DistancePx > 0) DrawAxis("ghost", p.Ghost, "#FFFFAA33");

            void DrawAxis(string suffix, double center, string color)
            {
                string key = $"{id}-{suffix}";
                double half = (p.SampleLength - 1) / 2.0;
                AlgorithmPoint At(double offset)
                {
                    double u = center + offset * p.Slope, v = p.SampleStart + half + offset;
                    return vertical ? new(u, v) : new(v, u);
                }
                shapes.Add(new(key, AlgorithmGeometryKind.Line, [At(-half), At(half)]));
                overlays.Add(new(key, new AlgorithmOverlayStyle(color)));
            }
        }
        return [new AlgorithmGeometryArtifact("line-ghost-lines", AlgorithmCoordinateSpace.Pixel, shapes),
            new AlgorithmOverlayArtifact("line-ghost-overlay", AlgorithmOverlayLifetime.Transient, overlays)];
    }

    public static void Render(ImageView view, LineGhostMeasurement? measurement)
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
