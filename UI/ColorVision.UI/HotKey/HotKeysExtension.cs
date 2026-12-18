using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.HotKey
{
    public static partial class HotKeysExtension
    {
        public static void LoadHotKeyFromAssembly(this Window This) => HotkeyService.GetInstance().LoadFromAssemblies(This);

        public static bool AddHotKeys(this Window This, HotKeys hotKeys) => HotkeyService.GetInstance().AddHotKeys(This, hotKeys);

        public static bool AddHotKeys(this Control This, HotKeys hotKeys) => HotkeyService.GetInstance().AddHotKeys(This, hotKeys);

        public static bool AddHotKeys(this Window This, Hotkey hotKey, HotKeyCallBackHanlder hotKeyHandler, HotKeyKinds hotKeyKinds = HotKeyKinds.Windows) => HotkeyService.GetInstance().RegisterHotkey(This, hotKey, hotKeyHandler, hotKeyKinds);
        public static bool AddHotKeysGlobal(this Window This, Hotkey hotKey, HotKeyCallBackHanlder hotKeyHandler) => AddHotKeys(This, hotKey, hotKeyHandler, HotKeyKinds.Global);
    }
}
