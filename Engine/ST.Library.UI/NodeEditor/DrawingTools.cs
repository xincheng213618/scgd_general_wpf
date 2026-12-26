using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace ST.Library.UI.NodeEditor;

public struct DrawingTools
{
	public Graphics Graphics;

	public Pen Pen;

	public SolidBrush SolidBrush;

	// Keep the label and value in separate rectangles so neither can cover the other.
	public static void DrawTextRow(Graphics graphics, Rectangle bounds, Font font, Brush brush, StringFormat format,
		string label, string value, StringAlignment singleAlignment)
	{
		if (bounds.Width <= 0 || bounds.Height <= 0) return;
		var state = graphics.Save();
		var alignment = format.Alignment;
		try
		{
			graphics.SetClip(bounds, CombineMode.Intersect);
			graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
			if (string.IsNullOrEmpty(label) || string.IsNullOrEmpty(value))
			{
				format.Alignment = singleAlignment;
				graphics.DrawString(string.IsNullOrEmpty(label) ? value : label, font, brush, bounds, format);
				return;
			}

			int labelWidth = (int)Math.Ceiling(graphics.MeasureString(label, font).Width);
			if (labelWidth > bounds.Width / 2)
			{
				// A short value can leave more than half the row for a localized label.
				int valueWidth = (int)Math.Ceiling(graphics.MeasureString(value, font).Width);
				labelWidth = Math.Min(labelWidth, Math.Max(bounds.Width / 2, bounds.Width - valueWidth));
			}
			format.Alignment = StringAlignment.Near;
			graphics.DrawString(label, font, brush, new Rectangle(bounds.X, bounds.Y, labelWidth, bounds.Height), format);
			bounds.X += labelWidth;
			bounds.Width -= labelWidth;
			format.Alignment = StringAlignment.Far;
			graphics.DrawString(value, font, brush, bounds, format);
		}
		finally
		{
			format.Alignment = alignment;
			graphics.Restore(state);
		}
	}
}
