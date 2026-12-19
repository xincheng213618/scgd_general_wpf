using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace ST.Library.UI.NodeEditor;

/// <summary>Full-height flow symbols shared by the canvas and detached template previews.</summary>
public class STNodeEndCap
{
    public const int MinimumWidth = 96;
    public const int MinimumHeight = 80;
    public static STNodeEndCap Left { get; } = new();
    public static STNodeEndCap Middle { get; } = new();
    public static STNodeEndCap Right { get; } = new();

    private readonly bool multiRow;
    private readonly bool roundRight;
    internal int MinWidth { get; } = MinimumWidth;
    public bool ShowProgress { get; init; }

    private STNodeEndCap() { }

    public STNodeEndCap(int minimumWidth, bool roundRight = false)
    {
        MinWidth = minimumWidth;
        multiRow = true;
        this.roundRight = roundRight;
    }

    public static Font CreateTitleFont() => new("Segoe UI", 9f, FontStyle.Regular);

    public int MeasureWidth(Graphics graphics, string title, Font font)
    {
        return Math.Max(MinWidth, (int)graphics.MeasureString(title, font).Width + STNode.TitleHorizontalPadding);
    }

    // The standard height includes two rows. Keep each additional port pair independently accessible.
    public int MeasureHeight(int rows, int itemHeight) =>
        MinimumHeight + (multiRow ? Math.Max(0, rows - 2) * itemHeight : 0);

    internal GraphicsPath CreatePath(RectangleF bounds, int cornerRadius)
    {
        float diameter = Math.Min(bounds.Width, bounds.Height);
        float inner = Math.Min(diameter, multiRow ? 40 : Math.Min(12, 2 * cornerRadius));
        float left = this == Left ? diameter : inner;
        float right = this == Right || this == Middle || roundRight ? diameter : inner;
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
        if (this == Left) bounds.Offset(3, 0);
        if (this == Right || this == Middle || roundRight) bounds.Offset(-3, 0);
        return bounds;
    }

    public void DrawLabel(Graphics graphics, Rectangle bounds, Font font, SolidBrush brush, StringFormat format,
        string title, string detail, STNodeVisualTheme theme)
    {
        Rectangle label = TitleBounds(bounds);
        label.Inflate(-10, 0);
        if (!string.IsNullOrEmpty(detail)) label.Offset(0, -13);
        if (!string.IsNullOrEmpty(title)) graphics.DrawString(title, font, brush, label, format);
        if (!string.IsNullOrEmpty(detail))
            DrawDetail(graphics, TitleBounds(bounds), font, brush, format, detail, theme ?? STNodeVisualTheme.Light);
    }

    protected virtual void DrawDetail(Graphics graphics, Rectangle bounds, Font font, SolidBrush brush,
        StringFormat format, string detail, STNodeVisualTheme theme)
    {
        bounds.Inflate(-10, 0);
        bounds.Offset(0, 13);
        brush.Color = theme.SecondaryText;
        graphics.DrawString(detail, font, brush, bounds, format);
    }

    /// <summary>Paint the same tinted surface and outline in the editor and preview. Returns the label color.</summary>
    public Color DrawSurface(Graphics graphics, Rectangle bounds, int cornerRadius, STNodeVisualTheme theme, Color titleColor)
        => DrawSurface(graphics, bounds, cornerRadius, theme, titleColor, -1f, Color.Empty);

    internal Color DrawSurface(Graphics graphics, Rectangle bounds, int cornerRadius, STNodeVisualTheme theme,
        Color titleColor, float progress, Color progressColor)
    {
        theme ??= STNodeVisualTheme.Light;
        Color accent = theme.ResolveAccent(titleColor);
        using var path = CreatePath(bounds, cornerRadius);
        using var fill = new SolidBrush(Blend(theme.Surface, accent, theme.IsDark ? 0.18f : 0.08f));
        using var border = new Pen(Blend(theme.Surface, accent, 0.82f), 1f);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.FillPath(fill, path);
        if (ShowProgress && progress > 0f && progressColor.A != 0)
        {
            // Clip the full node, including extra port rows. Draw the border and labels above the fill.
            var state = graphics.Save();
            graphics.IntersectClip(new RectangleF(bounds.X, bounds.Y, bounds.Width * progress, bounds.Height));
            fill.Color = Blend(fill.Color, theme.TitleProgress(progressColor), 0.32f);
            graphics.FillPath(fill, path);
            graphics.Restore(state);
        }
        graphics.DrawPath(border, path);
        return Blend(accent, theme.Text, theme.IsDark ? 0.55f : 0.28f);
    }

    private static Color Blend(Color from, Color to, float amount) => Color.FromArgb(
        (int)Math.Round(from.R + (to.R - from.R) * amount),
        (int)Math.Round(from.G + (to.G - from.G) * amount),
        (int)Math.Round(from.B + (to.B - from.B) * amount));
}
