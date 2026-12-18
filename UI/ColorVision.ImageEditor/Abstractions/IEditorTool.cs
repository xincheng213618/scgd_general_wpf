using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.UI.Menus;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace ColorVision.ImageEditor
{
    /// <summary>
    /// 工具栏位置枚举
    /// </summary>
    public enum ToolBarLocal
    {
        Top,
        Draw,
        Left,
        Right,
        RightBottom,
        LeftTop,
        ScaleRuler,
        None
    }

    /// <summary>Controls how the toolbar presents a tool when no image is displayed.</summary>
    public enum EmptyViewBehavior
    {
        Enabled,
        Disabled,
        Hidden
    }

    /// <summary>
    /// 编辑器工具接口 - 定义可在工具栏显示的工具
    /// </summary>
    public interface IEditorTool
    {
        ToolBarLocal ToolBarLocal { get; }
        string? GuidId { get; }
        int Order { get; }
        object? Icon { get; }
        ICommand? Command { get; }
        bool SupportsEmptyView => false;
        EmptyViewBehavior EmptyViewBehavior => this.DefaultEmptyViewBehavior();
    }

    /// <summary>Optional metadata for tools with an identity independent of their toolbar slot.
    /// Existing tools continue to use GuidId for both.</summary>
    public interface IDescribedEditorTool : IEditorTool
    {
        EditorToolDescriptor Descriptor { get; }

        // No placeholder image or command is needed for a template, a value editor or a custom control.
        object? IEditorTool.Icon => null;
        ICommand? IEditorTool.Command => null;
    }

    /// <param name="ToolId">Stable implementation ID, independent of the current UI language.</param>
    /// <param name="SlotId">Content tools can replace a global tool in this slot. Defaults to ToolId.</param>
    public sealed record EditorToolDescriptor(string ToolId, string? SlotId = null)
    {
        public string? Label { get; init; }
        public string? IconTemplateKey { get; init; }
        public string? ControlStyleKey { get; init; }
        public bool StartsGroup { get; init; }

        /// <summary>Opt in only if the same instance can keep its control across image changes.
        /// An explicit RefreshToolBars still asks the tool to create its control again.</summary>
        public bool AllowControlReuse { get; init; }
    }

    /// <summary>A per-view override keyed by slot. None omits the control without unregistering the tool.</summary>
    public readonly record struct EditorToolPlacement(ToolBarLocal Location, int Order, bool? StartsGroup = null);

    /// <summary>Shared replacement slots. Keep their original values for legacy image openers.</summary>
    public static class EditorToolSlots
    {
        public const string Magnifier = "MouseMagnifierManager";
        public const string CieDiagram = "CIE1931";
        public const string Circle = "CircleManager";
        public const string Rectangle = "RectangleManager";
        public const string ReferenceLine = "ToolReferenceLine";
    }

    /// <summary>
    /// 可切换编辑器工具接口 - 支持选中/未选中状态
    /// </summary>
    public interface IEditorToggleTool : IEditorTool
    {
        /// <summary>
        /// 可绑定的切换状态。如果状态可以通过编程方式改变，实现应使用 INotifyPropertyChanged
        /// </summary>
        bool IsChecked { get; set; }
    }
    public interface IEditorTextTool : IEditorTool
    {
        public Binding Binding { get; set; }
    }

    public interface IEditorCustomControlTool : IEditorTool
    {
        FrameworkElement CreateToolControl();
    }

    /// <summary>
    /// 可切换编辑器工具基类 - 提供默认实现
    /// </summary>
    public abstract class IEditorToggleToolBase : ViewModelBase, IEditorToggleTool
    {
        public virtual ToolBarLocal ToolBarLocal { get; set; } = ToolBarLocal.Draw;
        public virtual string? GuidId => GetType().Name;
        public virtual int Order { get; set; } = 1;
        public virtual object Icon { get; set; }
        public virtual ICommand? Command { get; set; }
        private bool _isChecked;
        public virtual bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }
        public virtual EmptyViewBehavior EmptyViewBehavior => this.DefaultEmptyViewBehavior();
    }

    /// <summary>
    /// 编辑器工具上下文菜单接口
    /// </summary>
    public interface IIEditorToolContextMenu
    {
        List<MenuItemMetadata> GetContextMenuItems();

        /// <summary>Tools that can run without a displayed image may contribute to the empty view.</summary>
        List<MenuItemMetadata> GetContextMenuItems(bool hasImage) => hasImage ? GetContextMenuItems() : [];
    }

    /// <summary>Marks a specialized compatibility menu as executable only when its runtime owns the matching descriptor/provider.</summary>
    public interface IAlgorithmCatalogBoundMenu
    {
        AlgorithmId AlgorithmId { get; }

        AlgorithmHostCapabilities RequiredCapabilities
            => AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local;

        int PlannedInputCount => 1;

        bool RequiresRoi => false;
    }

    /// <summary>
    /// 工具栏位置扩展方法
    /// </summary>
    public static class ToolBarLocalExtensions
    {
        // Preserve the behavior of existing plugins and the drawing/ruler tools that manage their own state.
        internal static EmptyViewBehavior DefaultEmptyViewBehavior(this IEditorTool tool) =>
            !tool.SupportsEmptyView && tool.ToolBarLocal is ToolBarLocal.Top or ToolBarLocal.Left or ToolBarLocal.LeftTop or ToolBarLocal.Right or ToolBarLocal.RightBottom
                ? EmptyViewBehavior.Disabled : EmptyViewBehavior.Enabled;

        /// <summary>
        /// 根据位置获取对应的工具栏控件
        /// </summary>
        public static ToolBar? GetRegionToolBar(this ImageView imageView, ToolBarLocal loc)
        {
            return loc switch
            {
                ToolBarLocal.Top => imageView.ToolBarTop.ToolBars.Count > 0 ? imageView.ToolBarTop.ToolBars[0] : null,
                ToolBarLocal.Left => imageView.ToolBarLeft.ToolBars.Count > 0 ? imageView.ToolBarLeft.ToolBars[0] : null,
                ToolBarLocal.Right => imageView.ToolBarRight.ToolBars.Count > 0 ? imageView.ToolBarRight.ToolBars[0] : null,
                ToolBarLocal.RightBottom => imageView.ToolBarRight.ToolBars.Count > 0 ? imageView.ToolBarRight.ToolBars[0] : null,
                ToolBarLocal.LeftTop => imageView.ToolBarLeft.ToolBars.Count > 0 ? imageView.ToolBarLeft.ToolBars[0] : null,
                ToolBarLocal.Draw => imageView.ToolBarDraw.ToolBars.Count > 0 ? imageView.ToolBarDraw.ToolBars[0] : null,
                _ => null
            };
        }
    }
}
