using System.Collections.Generic;
using System.Drawing;
using ST.Library.UI;
using ST.Library.UI.NodeEditor;

namespace FlowEngineLib;

public class STNodeEditText<T> : STNodeControl
{
    public override STNodePreviewText CapturePreviewText(IReadOnlyDictionary<string, byte[]> savedProperties)
        => new(DisplayRectangle, Text, Owner?.ReadPreviewValue(Text, savedProperties) ?? "—");

	private T _Value;

	private bool _IsLang;

	public T Value
	{
		get
		{
			return _Value;
		}
		set
		{
			_Value = value;
			Invalidate();
		}
	}

	public STNodeEditText()
	{
		m_sf.FormatFlags = StringFormatFlags.NoWrap;
		m_sf.Trimming = StringTrimming.EllipsisCharacter;
		_Value = default(T);
		if (typeof(T).IsEnum)
		{
			_IsLang = true;
		}
	}

	protected override void OnPaint(DrawingTools dt)
	{
		string value = _Value?.ToString() ?? string.Empty;
		dt.SolidBrush.Color = ForeColor;
		DrawingTools.DrawTextRow(dt.Graphics, ClientRectangle, Font, dt.SolidBrush, m_sf, Text,
			_IsLang ? Lang.Get(value) : value, StringAlignment.Far);
	}
}
