using ColorVision.UI.Properties;
using System.Windows.Input;

namespace ColorVision.UI.Menus.Base.File
{
    public class MenuNewItem : MenuItemFileBase
    {
        public static RoutedUICommand NewProjectCommand { get; } = new(
            "New project", nameof(NewProjectCommand), typeof(MenuNewItem));

        public override string GuidId => nameof(MenuNewItem);

        public override int Order => 0;

        public override string Header => Resources.MenuNew;

        public override ICommand Command => NewProjectCommand;
    }

}
