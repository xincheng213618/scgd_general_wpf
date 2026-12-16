using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace FlowEngineLib.Logical;

public enum ManualBranchPath
{
	A,
	B
}

[STNode("运算", "在 A/B 两条执行路径之间手动切换", CategoryOrder = 100)]
public sealed class ManualBranchNode : CVDeviceNode
{
	private ManualBranchPath selectedPath;
	private STNodeOption input = STNodeOption.Empty;
	private STNodeOption outputA = STNodeOption.Empty;
	private STNodeOption outputB = STNodeOption.Empty;

	[STNodeProperty("当前路径", "选择本次流程只执行 A 路径或 B 路径，也可直接点击节点上的 A/B 按钮", true)]
	public ManualBranchPath SelectedPath
	{
		get => selectedPath;
		set
		{
			if (selectedPath == value)
			{
				return;
			}
			selectedPath = value;
			UpdateOutputDisplay();
			OnPropertyChanged();
			Invalidate();
		}
	}

	public ManualBranchNode()
		: base("手动分支", "ManualBranch", "BR1", "DEV01")
	{
		selectedPath = ManualBranchPath.A;
		UseEndCapStyle();
	}

	private static readonly BranchShape Shape = new();
	protected override STNodeEndCap EndCap => Shape;

	protected override string GetEndCapDetail(IReadOnlyDictionary<string, byte[]> savedProperties) =>
		Enum.TryParse(ReadPreviewValue("当前路径", savedProperties), out ManualBranchPath saved)
			? saved.ToString() : SelectedPath.ToString();

	protected override void OnCreate()
	{
		base.OnCreate();
		input = InputOptions.Add("IN", typeof(CVStartCFC), bSingle: true);
		outputA = OutputOptions.Add("OUT_A", typeof(CVStartCFC), bSingle: false);
		outputB = OutputOptions.Add("OUT_B", typeof(CVStartCFC), bSingle: false);
		input.DataTransfer += Input_DataTransfer;
		UpdateOutputDisplay();
	}

	protected override void OnMouseClick(STNodeMouseEventArgs e)
	{
		base.OnMouseClick(e);
		if (e.Button != STMouseButtons.Left)
		{
			return;
		}

		Rectangle selectorBounds = SelectorBounds(new Rectangle(Point.Empty, Size));
		if (selectorBounds.Contains(e.Location))
		{
			SelectedPath = e.X < selectorBounds.Left + selectorBounds.Width / 2
				? ManualBranchPath.A
				: ManualBranchPath.B;
		}
	}

	private void Input_DataTransfer(object sender, STNodeOptionEventArgs e)
	{
		object data = e.Status == ConnectionStatus.Connected ? e.Data : null;
		if (SelectedPath == ManualBranchPath.A)
		{
			outputA.TransferData(data);
		}
		else
		{
			outputB.TransferData(data);
		}
	}

	private void UpdateOutputDisplay()
	{
		if (outputA != STNodeOption.Empty)
		{
			SetOptionText(outputA, SelectedPath == ManualBranchPath.A ? "OUT_A [ON]" : "OUT_A");
			SetOptionTextColor(outputA, SelectedPath == ManualBranchPath.A ? Color.White : Color.Gray);
		}
		if (outputB != STNodeOption.Empty)
		{
			SetOptionText(outputB, SelectedPath == ManualBranchPath.B ? "OUT_B [ON]" : "OUT_B");
			SetOptionTextColor(outputB, SelectedPath == ManualBranchPath.B ? Color.White : Color.Gray);
		}
	}

	private static Rectangle SelectorBounds(Rectangle bounds) =>
		new(bounds.Left + (bounds.Width - 96) / 2, bounds.Top + bounds.Height / 2 + 2, 96, 24);

	private sealed class BranchShape : STNodeEndCap
	{
		internal BranchShape() : base(StandardNodeWidth) { }

		protected override void DrawDetail(Graphics graphics, Rectangle bounds, Font font, SolidBrush brush,
			StringFormat format, string detail, STNodeVisualTheme theme)
		{
			var selector = SelectorBounds(bounds);
			var a = new Rectangle(selector.Left, selector.Top, selector.Width / 2, selector.Height);
			var b = new Rectangle(a.Right, a.Top, a.Width, a.Height);
			bool selectA = detail == nameof(ManualBranchPath.A);
			using var path = new GraphicsPath();
			path.AddArc(a.Left, a.Top, a.Height, a.Height, 90, 180);
			path.AddArc(b.Right - b.Height, b.Top, b.Height, b.Height, 270, 180);
			path.CloseFigure();
			brush.Color = theme.Surface;
			graphics.FillPath(brush, path);
			var state = graphics.Save();
			graphics.SetClip(selectA ? a : b, CombineMode.Intersect);
			brush.Color = theme.TitleAccent;
			graphics.FillPath(brush, path);
			graphics.Restore(state);
			using var pen = new Pen(theme.Accent);
			graphics.DrawPath(pen, path);
			brush.Color = selectA ? Color.White : theme.Text;
			graphics.DrawString("A", font, brush, a, format);
			brush.Color = selectA ? theme.Text : Color.White;
			graphics.DrawString("B", font, brush, b, format);
		}
	}
}
