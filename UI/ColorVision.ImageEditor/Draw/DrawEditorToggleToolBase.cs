namespace ColorVision.ImageEditor.Draw
{
    public interface IDrawEditorToggleTool
    {
        bool IsChecked { get; set; }
    }

    /// <summary>A host can request consecutive shapes without knowing the tool's configuration type.</summary>
    public interface IContinuousDrawingTool : IEditorTool
    {
        bool IsContinuous { get; set; }
    }

    public abstract class DrawEditorToggleToolBase : IEditorToggleToolBase, IDrawEditorToggleTool
    {
    }
}
