using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Properties;
using System.Windows.Input;

namespace ColorVision.ImageEditor.EditorTools.AppCommand;

internal sealed class ImageSettingsEditorTool(EditorContext context) : IEditorTool
{
    public ToolBarLocal ToolBarLocal => ToolBarLocal.Left;
    public string GuidId => "ImageViewSettings";
    public int Order => 4;
    public bool SupportsEmptyView => true;
    public object? Icon => null;
    public ICommand Command { get; } = new RelayCommand(_ => context.OpenSettingsWindow(Resources.Settings_GroupDisplay));
}
