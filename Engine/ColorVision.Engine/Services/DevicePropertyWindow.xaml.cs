using ColorVision.Themes;
using ColorVision.UI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.Engine.Services
{
    public partial class DevicePropertyWindow : Window
    {
        internal DevicePropertyWindow(string? name, string? code, UserControl content, ICommand deleteCommand)
        {
            InitializeComponent();
            DeviceTitle.Text = string.IsNullOrWhiteSpace(name) ? Properties.Resources.Property : name;
            DeviceCode.Text = code ?? string.Empty;
            DeviceCode.Visibility = string.IsNullOrWhiteSpace(code) ? Visibility.Collapsed : Visibility.Visible;
            DeleteButton.Command = deleteCommand;
            PropertyEditorHelper.ConfigureCommandPanel(DeviceContent, nameof(ServiceObjectBase.DeleteCommand), dense: true);
            DeviceContent.Content = content;
            this.ApplyCaption();
        }
    }
}
