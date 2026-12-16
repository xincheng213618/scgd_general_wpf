using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace ST.Library.UI.NodeEditor;

/// <summary>One semicircular edge, with the opposite edge reserved for ports.</summary>
public sealed class STNodeEndCap
{
    public static STNodeEndCap Left { get; } = new(true);
    public static STNodeEndCap Right { get; } = new(false);

    private readonly bool roundLeft;

    private STNodeEndCap(bool roundLeft) => this.roundLeft = roundLeft;

    internal GraphicsPath CreatePath(RectangleF bounds, int cornerRadius)
    {
        float diameter = Math.Min(bounds.Width, bounds.Height);
        float inner = Math.Min(diameter, Math.Min(12, 2 * cornerRadius));
        float left = roundLeft ? diameter : inner;
        float right = roundLeft ? inner : diameter;
        var path = new GraphicsPath();
        if (left > 0) path.AddArc(bounds.Left, bounds.Top, left, left, 180, 90);
        if (right > 0)
        {
            path.AddArc(bounds.Right - right, bounds.Top, right, right, 270, 90);
            path.AddArc(bounds.Right - right, bounds.Bottom - right, right, right, 0, 90);
        }
        else path.AddLine(bounds.Right, bounds.Top, bounds.Right, bounds.Bottom);
        if (left > 0) path.AddArc(bounds.Left, bounds.Bottom - left, left, left, 90, 90);
        else path.AddLine(bounds.Left, bounds.Bottom, bounds.Left, bounds.Top);
        path.CloseFigure();
        return path;
    }

    // The curved end has less area. Shift the label slightly toward the straight edge.
    public Rectangle TitleBounds(Rectangle bounds)
    {
        bounds.Offset(roundLeft ? 3 : -3, 0);
        return bounds;
    }

    /// <summary>Paint the same tinted surface and outline in the editor and preview. Returns the label color.</summary>
    public Color DrawSurface(Graphics graphics, Rectangle bounds, int cornerRadius, STNodeVisualTheme theme, Color titleColor)
    {
        theme ??= STNodeVisualTheme.Light;
        Color accent = theme.ResolveAccent(titleColor);
        using var path = CreatePath(bounds, cornerRadius);
        using var fill = new SolidBrush(Blend(theme.Surface, accent, theme.IsDark ? 0.18f : 0.08f));
        using var border = new Pen(Blend(theme.Surface, accent, 0.82f), 1f);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.FillPath(fill, path);
        graphics.DrawPath(border, path);
        return Blend(accent, theme.Text, theme.IsDark ? 0.55f : 0.28f);
    }

    private static Color Blend(Color from, Color to, float amount) => Color.FromArgb(
        (int)Math.Round(from.R + (to.R - from.R) * amount),
        (int)Math.Round(from.G + (to.G - from.G) * amount),
        (int)Math.Round(from.B + (to.B - from.B) * amount));
}
