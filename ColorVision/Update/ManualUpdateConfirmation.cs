using ColorVision.UI.Plugins;
using System;
using System.IO;
using System.Windows;

namespace ColorVision.Update;

internal static class ManualUpdateConfirmation
{
    internal static bool ConfirmApplication(Version current, Version target, string path, bool incremental, Window? owner) =>
        Ask(ApplicationMessage(current, target, path, incremental), owner);

    internal static string ApplicationMessage(Version current, Version target, string path, bool incremental)
    {
        string question = target < current
            ? DisplayText.Format($"是否将 ColorVision 从 {current} 恢复到 {target}？")
            : DisplayText.Format($"是否在 ColorVision {current} 上安装版本 {target}？");
        string detail = target < current && incremental
            ? DisplayText.Get("增量包仅覆盖包内文件。要同时还原当时的插件和运行组件，请使用程序快照。")
            : string.Empty;
        return FormatMessage(question, target < current ? path : Path.GetFileName(path), detail);
    }

    internal static string PluginMessage(Version current, string path, PluginManifest? manifest)
    {
        string plugin = manifest == null ? Path.GetFileNameWithoutExtension(path) : $"{manifest.Id} {manifest.Version}".TrimEnd();
        return FormatMessage(DisplayText.Format($"是否在 ColorVision {current} 上安装插件“{plugin}”？"), Path.GetFileName(path), string.Empty);
    }

    private static string FormatMessage(string question, string path, string detail) =>
        question + Environment.NewLine + Environment.NewLine
        + DisplayText.Format($"安装目录：{AppContext.BaseDirectory}") + Environment.NewLine
        + DisplayText.Format($"安装包：{path}") + Environment.NewLine + Environment.NewLine
        + (detail.Length == 0 ? string.Empty : detail + Environment.NewLine)
        + DisplayText.Get("确认后将退出并重启 ColorVision。");

    internal static bool Ask(string message, Window? owner)
    {
        MessageBoxResult choice = owner is { IsLoaded: true }
            ? MessageBox.Show(owner, message, "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(message, "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        return choice == MessageBoxResult.Yes;
    }
}
