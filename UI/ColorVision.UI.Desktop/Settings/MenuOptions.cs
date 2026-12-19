using ColorVision.UI.Properties;
using ColorVision.UI.HotKey;
using ColorVision.UI.Menus;
using System.Windows.Input;

namespace ColorVision.UI.Desktop.Settings
{
    public class MenuOptions : GlobalMenuBase, IHotKey
    {
        public override string OwnerGuid => MenuItemConstants.Tool;
        public override string Header => Resources.MenuOptions;
        public override int Order => 100000;

        public HotKeys HotKeys => new(Resources.MenuOptions, new Hotkey(Key.OemComma, ModifierKeys.Control), Execute) { Description = BuiltInHotkeyDescriptions.OpenSettings };
        public override void Execute()
        {
            SettingNavigation.Show(null);
        }
    }
}
