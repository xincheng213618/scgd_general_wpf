using ColorVision.UI.Menus;
using System.Windows;

namespace WindowsServicePlugin.ServiceManager
{
    public class MenuServiceManager : MenuItemBase
    {
        public override string OwnerGuid => MenuItemConstants.Help;
        public override string GuidId => "ServiceManager";
        public override int Order => 0;
        public override string Header => LocalizedMenuAccessKey.Format(WindowsServicePlugin.Properties.Resources.ServiceManager, 'M');

        public override void Execute()
        {
            new ServiceManagerWindow
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            }.Show();
        }
    }
}
