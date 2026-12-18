using ColorVision.Themes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace WindowsServicePlugin.ServiceManager
{
    public partial class ServiceManagerWindow : Window
    {
        public ServiceManagerWindow()
        {
            InitializeComponent();
            this.ApplyCaption();
            DataContext = ServiceManagerViewModel.Instance;
        }

        private void OpenActionsMenu(object sender, RoutedEventArgs e)
        {
            if (sender is Button { ContextMenu: { } menu } button)
            {
                menu.PlacementTarget = button;
                menu.Placement = PlacementMode.Bottom;
                menu.IsOpen = true;
            }
        }
    }
}
