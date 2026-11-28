using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Properties;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.ImageEditor.EditorTools.AppCommand;

internal sealed class ImageSettingsEditorTool(EditorContext context) : IEditorCustomControlTool
{
    public ToolBarLocal ToolBarLocal => ToolBarLocal.Left;
    public string GuidId => "ImageViewSettings";
    public int Order => 4;
    public bool SupportsEmptyView => true;
    public object? Icon => null;
    public ICommand Command { get; } = new RelayCommand(_ => context.OpenSettingsWindow(Resources.Settings_GroupDisplay));

    public FrameworkElement CreateToolControl()
    {
        var button = new Button
        {
            Width = 27,
            Height = 27,
            Command = Command,
            ToolTip = Resources.ImageView_ContextSettings
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "CV.Button.SettingsIcon");
        return button;
    }
}
