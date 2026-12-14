using ColorVision.UI.HotKey;
using System.Globalization;
using System.Resources;

namespace ColorVision.UI.Search;

// Keep the UI independent of the Engine, workspace and desktop assemblies that contribute these menus.
internal static class SearchMenuId
{
    internal const string Flow = "menu:MainWindow:MenuTemplateFlow";
    internal const string DevicePanel = "menu:MainWindow:DockPanel_AcquirePanel";
    internal const string DeviceSettings = "menu:MainWindow:ExportWindowService";
    internal const string Poi = "menu:MainWindow:MenuItemPoiParam";
    internal const string OpenFile = "menu:MainWindow:MenuFileOpen";
    internal const string OpenWorkspace = "menu:Global:MenuOpenSolution";
    internal const string Log = "menu:Global:MenuLogWindow";
    internal const string LogPanel = "menu:MainWindow:DockPanel_LogPanel";
    internal const string Settings = "menu:Global:MenuOptions";
    internal const string OpenFolder = "menu:Global:MenuOpenFolder";
    internal const string Plugins = "menu:Global:MenuPluginManager";
    internal const string Save = "menu:Global:MenuSave";
    internal const string SaveAs = "menu:Global:MenuSaveAs";
    internal const string Close = "menu:Global:MenuClose";
}

/// <summary>Palette wording for the built-in actions whose short menu labels need context.</summary>
internal static class SearchMenuPresentation
{
    private static readonly ResourceManager Text = new("ColorVision.UI.Search.SearchMenuResources", typeof(SearchMenuPresentation).Assembly);

    internal static (string Title, string? Description, string[] Aliases) For(string id, string label, HotkeyPresentationInfo info)
    {
        string? description = info.Description == HotkeyPresentation.GetText("DescriptionUnavailable") ? null : info.Description;
        return id switch
        {
            SearchMenuId.Flow => Localized("Flow", ["工作流程", "流程管理", "流程模板", "workflow", "flow template"]),
            SearchMenuId.DeviceSettings => Localized("Devices", ["设备管理", "设备设置", "设备服务", "device settings", "device configuration"]),
            SearchMenuId.Poi => Localized("Poi", ["POI模板", "关注点", "关注点模板", "point of interest"]),
            SearchMenuId.Settings => Localized("Settings", ["选项", "设置", "首选项", "settings", "options", "preferences"]),
            SearchMenuId.Log => Localized("Log", ["日志", "日志窗口", "应用日志", "logs", "log viewer"]),
            SearchMenuId.LogPanel => Localized("LogPanel", ["日志面板", "log panel"]),
            SearchMenuId.DevicePanel => Localized("DevicePanel", ["设备控制", "设备面板", "device control"]),
            SearchMenuId.Plugins => Localized("Plugins", ["商店", "插件管理", "plugins", "marketplace"]),
            SearchMenuId.OpenWorkspace => Localized("Workspace", ["打开项目", "打开解决方案", "工作区", "open project", "open solution", "workspace"]),
            SearchMenuId.OpenFile => (info.Name, description, ["打开文件", "open file"]),
            SearchMenuId.OpenFolder => (info.Name, description, ["打开文件夹", "open folder"]),
            SearchMenuId.Save or SearchMenuId.SaveAs or SearchMenuId.Close => (info.Name, description, []),
            _ => (label, description, []),
        };
    }

    private static (string, string?, string[]) Localized(string key, string[] aliases)
        => (Text.GetString(key, CultureInfo.CurrentUICulture) ?? key, Text.GetString(key + "Description", CultureInfo.CurrentUICulture), aliases);
}
