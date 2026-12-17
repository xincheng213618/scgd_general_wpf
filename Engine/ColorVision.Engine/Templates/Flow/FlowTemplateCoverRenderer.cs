using ColorVision.Engine.FlowProcessing.Compilation;
using FlowEngineLib.Base;
using FlowEngineLib.Logical;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Text;

namespace ColorVision.Engine.Templates.Flow;

/// <summary>Saved geometry and display-only node metadata, drawn with the editor's palette and connection routing.</summary>
internal static class FlowTemplateCoverRenderer
{
    private sealed record Node(NeutralNode Source, Rectangle Bounds, STNodePreviewAppearance Appearance, STNodePortLayout? Ports, int VisibleRows)
    {
        public bool SharesInput => Source.Schema.NodeType == typeof(LogicalANDNode);

        public Type PortType(bool input, int index)
        {
            Type type = (input ? Source.Inputs : Source.Outputs)[index].DataType;
            if (type != typeof(object) || Appearance.EndCap == null || Ports == null) return type;

            // Detached hubs start untyped. Only use known wire types, never load types named by a template.
            var saved = input && SharesInput
                ? Ports.Inputs.FirstOrDefault(port => port.TypeName == typeof(CVStartCFC).FullName)
                : (input ? Ports.Inputs : Ports.Outputs).ElementAtOrDefault(index);
            if (saved?.TypeName == typeof(CVStartCFC).FullName) return typeof(CVStartCFC);
            if (saved?.TypeName == typeof(CVLoopCFC).FullName) return typeof(CVLoopCFC);
            return type;
        }
    }

    internal static byte[] Render(byte[] data, FlowTemplateCoverStyle style)
    {
        var canvas = StnV1NeutralCodec.Decode(data, new StnV1CodecOptions(), allowMissingNodes: true);
        using var bitmap = new Bitmap(FlowTemplateCoverService.PixelWidth, FlowTemplateCoverService.PixelHeight);
        using var graphics = Graphics.FromImage(bitmap);
        using var titleFont = STNodeEndCap.CreateTitleFont();
        var connected = new HashSet<NeutralPort>();
        foreach (var edge in canvas.Connections)
        {
            connected.Add(edge.Input);
            connected.Add(edge.Output);
        }
        Node[] nodes = canvas.Nodes.Select(node => ReadNode(node, graphics, titleFont, connected)).ToArray();
        var byId = nodes.ToDictionary(node => node.Source.NodeId);
        graphics.Clear(style.Theme.Canvas);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        if (style.ShowGrid) DrawGrid(graphics, bitmap.Size, style.Theme);
        if (nodes.Length > 0)
        {
            // Fit the saved canvas without arranging or changing any node positions.
            RectangleF bounds = nodes.Select(node => (RectangleF)node.Bounds).Aggregate(RectangleF.Union);
            foreach (var edge in canvas.Connections)
            {
                var from = PortBounds(byId[edge.Output.Node.NodeId], false, edge.Output.LocalIndex);
                var to = PortBounds(byId[edge.Input.Node.NodeId], true, edge.Input.LocalIndex);
                using var path = STNodeEditor.CreateBezierPath(from.Right, from.Top + from.Height / 2,
                    to.Left - 1, to.Top + to.Height / 2, style.Curvature);
                bounds = RectangleF.Union(bounds, path.GetBounds());
            }
            bounds.Inflate(12, 12);
            float scale = Math.Min(2, Math.Min((bitmap.Width - 32f) / bounds.Width, (bitmap.Height - 32f) / bounds.Height));
            graphics.TranslateTransform((bitmap.Width - bounds.Width * scale) / 2, (bitmap.Height - bounds.Height * scale) / 2);
            graphics.ScaleTransform(scale, scale);
            graphics.TranslateTransform(-bounds.Left, -bounds.Top);
            using var connectionPen = new Pen(style.Theme.Border, 1.5f);
            foreach (var edge in canvas.Connections)
            {
                var source = byId[edge.Output.Node.NodeId];
                var target = byId[edge.Input.Node.NodeId];
                var from = PortBounds(source, false, edge.Output.LocalIndex);
                var to = PortBounds(target, true, edge.Input.LocalIndex);
                connectionPen.Color = PortColor(source, false, edge.Output.LocalIndex, style.Theme);
                using var path = STNodeEditor.CreateBezierPath(from.Right, from.Top + from.Height / 2,
                    to.Left - 1, to.Top + to.Height / 2, style.Curvature);
                graphics.DrawPath(connectionPen, path);
            }
            DrawNodes(graphics, nodes, style, scale);
        }
        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    private static Node ReadNode(NeutralNode node, Graphics graphics, Font titleFont, IReadOnlySet<NeutralPort> connected)
    {
        var state = STNodeSavedState.Parse(node.Payload);
        int Read(string key) => state.Properties.TryGetValue(key, out var bytes) && bytes.Length == sizeof(int)
            ? BitConverter.ToInt32(bytes) : throw new InvalidDataException($"Invalid saved node geometry: {key}");
        var bounds = new Rectangle(Read("Left"), Read("Top"), Read("Width"), Read("Height"));
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new InvalidDataException("Invalid saved node dimensions.");
        var ports = STNodeSavedState.ReadPortLayout(state.Properties);
        int rows = Math.Max(node.Inputs.Length, node.Outputs.Length);
        STNodePreviewAppearance appearance;
        if (node.Schema.NodeType == typeof(STMissingNode))
            appearance = new(state.Properties.TryGetValue("Title", out var titleBytes) ? Encoding.UTF8.GetString(titleBytes) : ports?.Title ?? "?",
                Color.Goldenrod, "courier new", 8.25f, FontStyle.Regular, GraphicsUnit.Point, 26, 20, [], [], []);
        else
        {
            var defaults = (STNode)Activator.CreateInstance(node.Schema.NodeType, nonPublic: true)!;
            try
            {
                defaults.Create();
                // Match the editor's post-load trim without changing saved port indices or invoking node loaders.
                if (defaults is ISTNodeHub { KeepSparePair: false } && node.Inputs.Length == node.Outputs.Length)
                {
                    while (rows > 1 && !connected.Contains(node.Inputs[rows - 1]) && !connected.Contains(node.Outputs[rows - 1]))
                        rows--;
                }
                appearance = defaults.CapturePreviewAppearance(state.Properties);
                if (!state.Properties.ContainsKey("Title") && ports?.Title is { } portTitle)
                    appearance = appearance with { Title = portTitle };
                if (appearance.EndCap is { } cap)
                {
                    // Measure localized and custom labels like the live editor, without restoring node properties.
                    bounds.Height = cap.MeasureHeight(rows, appearance.ItemHeight);
                    bounds.Width = cap.MeasureWidth(graphics, appearance.Title, titleFont);
                }
            }
            finally { if (defaults is IDisposable disposable) disposable.Dispose(); }
        }
        return new(node, bounds, appearance, ports, rows);
    }

    private static void DrawGrid(Graphics graphics, Size size, STNodeVisualTheme theme)
    {
        using var minor = new Pen(theme.GridMinor);
        using var major = new Pen(theme.GridMajor);
        for (int x = 0; x < size.Width; x += 20) graphics.DrawLine(x % 100 == 0 ? major : minor, x, 0, x, size.Height);
        for (int y = 0; y < size.Height; y += 20) graphics.DrawLine(y % 100 == 0 ? major : minor, 0, y, size.Width, y);
    }

    private static void DrawNodes(Graphics graphics, Node[] nodes, FlowTemplateCoverStyle style, float scale)
    {
        var theme = style.Theme;
        using var outline = new GraphicsPath();
        using var body = new SolidBrush(theme.Surface);
        using var title = new SolidBrush(theme.Surface);
        using var text = new SolidBrush(theme.Text);
        using var border = new Pen(theme.Border, 1 / scale);
        using var portBrush = new SolidBrush(theme.Surface);
        using var portPen = new Pen(theme.Border);
        using var format = new StringFormat { FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center };
        Font? font = null;
        (string Name, float Size, FontStyle Style, GraphicsUnit Unit) lastFont = default;
        try
        {
            foreach (var node in nodes)
            {
                var appearance = node.Appearance;
                var fontKey = (appearance.FontName, appearance.FontSize, appearance.FontStyle, appearance.FontUnit);
                if (font == null || fontKey != lastFont)
                {
                    Font? previousFont = font;
                    font = new Font(appearance.FontName, appearance.FontSize, appearance.FontStyle, appearance.FontUnit);
                    previousFont?.Dispose();
                    lastFont = fontKey;
                }

                Rectangle bounds = node.Bounds;
                format.Alignment = StringAlignment.Center;
                if (appearance.EndCap is { } cap)
                {
                    title.Color = cap.DrawSurface(graphics, bounds, style.CornerRadius, theme, appearance.TitleColor);
                    cap.DrawLabel(graphics, bounds, font, title, format, appearance.Title, appearance.Detail, theme);
                }
                else
                {
                    SetRoundedRectangle(outline, bounds, style.CornerRadius);
                    title.Color = theme.TitleSurface(appearance.TitleColor);
                    var clip = graphics.Save();
                    graphics.SetClip(outline, CombineMode.Intersect);
                    graphics.FillPath(body, outline);
                    graphics.FillRectangle(title, bounds.Left, bounds.Top, bounds.Width, appearance.TitleHeight);
                    graphics.DrawString(appearance.Title, font, Brushes.White, new RectangleF(bounds.Left, bounds.Top + 2, bounds.Width, appearance.TitleHeight), format);
                    graphics.Restore(clip);
                    graphics.DrawPath(border, outline);
                }

                if (appearance.EndCap == null && !node.Source.Schema.IsEnd && node.Source.Inputs.Count(port => !port.Schema.IsEmpty) > 1)
                {
                    format.Alignment = StringAlignment.Near;
                    foreach (var input in node.Source.Inputs.Where(port => !port.Schema.IsEmpty))
                    {
                        var port = appearance.Inputs.ElementAtOrDefault(input.LocalIndex);
                        if (port?.DisplayAnchorIndex != null) continue;
                        string name = node.Ports?.Inputs.ElementAtOrDefault(input.LocalIndex)?.Name ?? input.Schema.Text;
                        graphics.DrawString(name, font, text, new RectangleF(bounds.Left + 10,
                            bounds.Top + appearance.OptionRowsTop + (port?.DisplayRow ?? input.LocalIndex) * appearance.ItemHeight,
                            Math.Max(0, bounds.Width - 20), appearance.ItemHeight), format);
                    }
                }
                foreach (var control in appearance.Texts)
                {
                    var rect = control.Bounds;
                    rect.Offset(bounds.Left, bounds.Top + appearance.TitleHeight);
                    var state = graphics.Save();
                    graphics.SetClip(rect, CombineMode.Intersect);
                    format.Alignment = control.Centered ? StringAlignment.Center : StringAlignment.Near;
                    graphics.DrawString(control.Label, font, text, rect, format);
                    format.Alignment = StringAlignment.Far;
                    graphics.DrawString(control.Value, font, text, rect, format);
                    graphics.Restore(state);
                }
                foreach (var port in node.Source.Inputs.Where(port => !port.Schema.IsEmpty))
                {
                    DrawPort(graphics, node, true, port.LocalIndex, theme, portBrush, portPen);
                    if (node.SharesInput) break;
                }
                foreach (var port in node.Source.Outputs.Where(port => !port.Schema.IsEmpty)) DrawPort(graphics, node, false, port.LocalIndex, theme, portBrush, portPen);
            }
        }
        finally { font?.Dispose(); }
    }

    private static RectangleF PortBounds(Node node, bool input, int index)
    {
        var ports = input ? node.Appearance.Inputs : node.Appearance.Outputs;
        int anchorIndex = input && node.SharesInput ? 0 : ports.ElementAtOrDefault(index)?.DisplayAnchorIndex ?? index;
        var anchor = ports.ElementAtOrDefault(anchorIndex);
        int row = anchor?.DisplayRow ?? index;
        float size = Math.Max(1, anchor?.DotSize ?? 10);
        return new RectangleF((input ? node.Bounds.Left : node.Bounds.Right) - size / 2,
            node.Bounds.Top + node.Appearance.OptionRowsTop + row * node.Appearance.ItemHeight + (node.Appearance.ItemHeight - size) / 2f, size, size);
    }

    private static Color PortColor(Node node, bool input, int index, STNodeVisualTheme theme)
    {
        var defaults = (input ? node.Appearance.Inputs : node.Appearance.Outputs).ElementAtOrDefault(index);
        if (defaults?.DotColor is Color dot && dot.A != 0) return theme.ResolveAccent(dot);
        Type type = node.PortType(input, index);
        Color color = type.Name == "CVStartCFC" ? Color.DarkGreen : type == typeof(bool) || type.Name == "CVLoopCFC" ? Color.DodgerBlue
            : type == typeof(string) ? Color.Yellow : type == typeof(int) ? Color.Cornsilk
            : type.Name is "MQActionEvent" or "CVMQTTRequest" or "CVBaseDataFlowResp" ? Color.DeepPink : Color.Gray;
        return theme.ResolveAccent(color);
    }

    private static void DrawPort(Graphics graphics, Node node, bool input, int index, STNodeVisualTheme theme, SolidBrush brush, Pen pen)
    {
        if (index >= node.VisibleRows) return;
        var saved = (input ? node.Ports?.Inputs : node.Ports?.Outputs)?.ElementAtOrDefault(index);
        var defaults = (input ? node.Appearance.Inputs : node.Appearance.Outputs).ElementAtOrDefault(index);
        if (defaults?.DisplayAnchorIndex != null) return;
        bool single = saved?.IsSingle ?? defaults?.IsSingle ?? input;
        var rect = PortBounds(node, input, index);
        Color color = PortColor(node, input, index, theme);
        Type type = node.PortType(input, index);
        if (type == typeof(object))
        {
            pen.Color = color;
            if (single) graphics.DrawEllipse(pen, rect); else graphics.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
        }
        else
        {
            brush.Color = color;
            if (single) graphics.FillEllipse(brush, rect); else graphics.FillRectangle(brush, rect);
        }
    }

    private static void SetRoundedRectangle(GraphicsPath path, Rectangle bounds, int radius)
    {
        path.Reset();
        int diameter = Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2) * 2;
        if (diameter <= 0) path.AddRectangle(bounds);
        else
        {
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
        }
    }
}
